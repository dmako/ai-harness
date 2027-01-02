using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Findings;
using Harness.Core.Memory;
using Harness.Core.Tasks;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Tasks;
using Harness.Integration.Providers;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// The Avalonia UI's headless tests answer from fixture files (test/Harness.Ui.Tests/Fixtures, one per endpoint at
/// its route's path, e.g. api/projects/{id}/board.json). They must keep the server's shapes: every property a fixture
/// has must exist in a real harness ui's answer. With HARNESS_CAPTURE_UI_FIXTURES set to a folder, the server's
/// answers are also written there (the project id replaced by prj_fixture) to start or refresh fixtures from.
/// </summary>
public sealed class UiFixtureShapeTests
{
    public const string CaptureVariable = "HARNESS_CAPTURE_UI_FIXTURES";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string FixtureFolder =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Harness.Ui.Tests/Fixtures"));

    [Fact]
    public async Task CommittedUiFixturesMatchTheServersShapes()
    {
        using var fixture = await SyncFixture.CreateAsync();
        Seed(fixture);
        await CodeAsync(fixture);
        SharedServer(fixture);
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await UiTests.ProjectsAsync(server.Client);
        var id = (string)projects["projects"]![0]!["id"]!;
        await TitleAsync(server, id, "Fixture project");
        SideEffects(fixture, id);
        await PostAsync(
            server,
            "/api/workspaces",
            new JsonObject
            {
                ["name"] = "main",
                ["title"] = "Main workspace",
                ["project_ids"] = new JsonArray(id),
            }
        );
        await KnowledgeAsync(server);
        await MachineAsync(server);
        var capture = Environment.GetEnvironmentVariable(CaptureVariable);

        var files = Directory.EnumerateFiles(FixtureFolder, "*.json", SearchOption.AllDirectories).ToArray();
        files.Should().NotBeEmpty();
        var problems = new List<string>();
        foreach (var file in files)
        {
            var route = "/" + Path.GetRelativePath(FixtureFolder, file).Replace('\\', '/')[..^".json".Length];
            // {id} is the project, {task} a task of it; a route that needs a query gets one
            var path =
                route
                    .Replace("{id}", id, StringComparison.Ordinal)
                    .Replace("{task}", "TASK-0001", StringComparison.Ordinal)
                    .Replace("{slug}", "guide", StringComparison.Ordinal) + Queries.GetValueOrDefault(route, "");
            var answer = await server.Client.GetStringAsync(path, Token);
            var served = Paths(JsonNode.Parse(answer));
            problems.AddRange(
                Paths(JsonNode.Parse(await File.ReadAllTextAsync(file, Token)))
                    .Where(path => !served.Contains(path))
                    .Select(path => $"{route}: {path} is not in the server's answer")
            );
            if (capture is { Length: > 0 })
            {
                var target = Path.Combine(capture, route.TrimStart('/') + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(
                    target,
                    JsonNode
                        .Parse(answer.Replace(id, "prj_fixture", StringComparison.Ordinal))!
                        .ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                    Token
                );
            }
        }
        problems.Should().BeEmpty();
    }

    /// <summary>
    /// A small .NET solution in the repository, committed twice: two projects (App references Core), a test project, a
    /// branchy function, so Architecture's structure, layers, complexity and change coupling have something to show.
    /// </summary>
    internal static async Task CodeAsync(SyncFixture fixture)
    {
        fixture.Write(
            "Fixture.slnx",
            "<Solution>\n  <Project Path=\"src/Fixture.Core/Fixture.Core.csproj\" />\n  <Project Path=\"src/Fixture.App/Fixture.App.csproj\" />\n  <Project Path=\"test/Fixture.Tests/Fixture.Tests.csproj\" />\n</Solution>\n"
        );
        fixture.Write(
            "src/Fixture.Core/Fixture.Core.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n  <ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.1\" /></ItemGroup>\n</Project>\n"
        );
        fixture.Write(
            "src/Fixture.App/Fixture.App.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n  <ItemGroup><ProjectReference Include=\"../Fixture.Core/Fixture.Core.csproj\" /></ItemGroup>\n</Project>\n"
        );
        fixture.Write(
            "test/Fixture.Tests/Fixture.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n  <ItemGroup><ProjectReference Include=\"../../src/Fixture.App/Fixture.App.csproj\" /></ItemGroup>\n</Project>\n"
        );
        fixture.Write("src/Fixture.Core/Rules.cs", Rules(4));
        fixture.Write(
            "src/Fixture.App/Program.cs",
            "namespace Fixture.App;\n\npublic static class Program\n{\n    public static int Main(string[] args) => Fixture.Core.Rules.Grade(args.Length);\n}\n"
        );
        await fixture.CommitAsync("a small solution");
        fixture.Write("src/Fixture.Core/Rules.cs", Rules(14));
        fixture.Write(
            "src/Fixture.App/Program.cs",
            "namespace Fixture.App;\n\npublic static class Program\n{\n    public static int Main(string[] args) => Fixture.Core.Rules.Grade(args.Length + 1);\n}\n"
        );
        await fixture.CommitAsync("more rules");
    }

    private static string Rules(int branches)
    {
        var body = string.Concat(
            Enumerable.Range(1, branches).Select(i => $"        if (score == {i}) {{ return {i * 10}; }}\n")
        );
        return $"namespace Fixture.Core;\n\npublic static class Rules\n{{\n    public static int Grade(int score)\n    {{\n{body}        return 0;\n    }}\n}}\n";
    }

    /// <summary>
    /// A shared provider server's record for the project, its broker this test process (alive while it runs), so
    /// /api/shared-servers lists one.
    /// </summary>
    internal static void SharedServer(SyncFixture fixture)
    {
        var files = new SharedServerFiles(
            Path.Combine(Path.GetDirectoryName(fixture.Lifecycle.GlobalConfigurationPath)!, "shared-servers")
        );
        Directory.CreateDirectory(files.Directory);
        var record = new SharedServerRecord
        {
            Key = "0123456789abcdef0123456789abcdef",
            Provider = "roslyn-backed-mcp",
            Root = fixture.Root,
            Command = "dnx",
            State = "ready",
            BrokerPid = Environment.ProcessId,
            ServerPid = Environment.ProcessId,
            StartedAt = DateTimeOffset.UtcNow,
            Clients = 2,
            MemoryBytes = 1288490189,
        };
        File.WriteAllText(files.Record(record.Key), record.ToJson().ToJsonString());
    }

    /// <summary>The query a fixture's route is read with when the endpoint needs one.</summary>
    private static readonly Dictionary<string, string> Queries = new(StringComparer.Ordinal)
    {
        ["/api/knowledge"] = "?level=user",
        ["/api/search"] = "?q=fixture",
        ["/api/scm/new-token"] = "?type=gitlab&url=https%3A%2F%2Fgitlab.example.com",
        ["/api/projects/{id}/applies"] = "?scope=project",
        ["/api/projects/{id}/memories"] =
            "?type=goal,constraint,decision,convention,warning,fact,open_question&limit=500&levels=1&inactive=1",
    };

    /// <summary>Knowledge at the wider levels: one for all the user's projects and one for the workspace.</summary>
    internal static async Task KnowledgeAsync(UiFixture server)
    {
        await PostAsync(
            server,
            "/api/knowledge/memories",
            new JsonObject
            {
                ["level"] = "user",
                ["type"] = "convention",
                ["content"] = "Write commit messages as one line",
                ["source_ref"] = "review",
            }
        );
        await PostAsync(
            server,
            "/api/knowledge/memories",
            new JsonObject
            {
                ["level"] = "workspace:main",
                ["type"] = "decision",
                ["content"] = "The workspace ships together",
            }
        );
    }

    /// <summary>An SCM connection on the machine, so Machine's list has one (its token is never answered back).</summary>
    internal static Task MachineAsync(UiFixture server) =>
        PostAsync(
            server,
            "/api/scm",
            new JsonObject
            {
                ["name"] = "work",
                ["type"] = "gitlab",
                ["url"] = "https://gitlab.example.com",
                ["token"] = "glpat-fixture-token",
                ["aliases"] = new JsonArray("ssh-gitlab"),
            }
        );

    /// <summary>Gives the project a display title through harness ui's own write, so title appears in its answers.</summary>
    internal static Task TitleAsync(UiFixture server, string id, string title) =>
        PostAsync(server, $"/api/projects/{id}/rename", new JsonObject { ["title"] = title });

    /// <summary>A write through harness ui, as its page sends it.</summary>
    internal static async Task PostAsync(UiFixture server, string path, JsonObject body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Harness-UI", "1");
        request.Headers.Add("Origin", "http://" + server.Client.BaseAddress!.Authority);
        using var response = await server.Client.SendAsync(request, Token);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(Token));
    }

    /// <summary>
    /// What syncs stored of the project's potential side effects (TASK-0283), as Roslyn-Backed-MCP's find_type_mutations
    /// answered on a sample: a member writing a file, a settable property, one of three files asked.
    /// </summary>
    internal static void SideEffects(SyncFixture fixture, string projectId) =>
        MutationStore
            .For(fixture.Lifecycle.GlobalConfigurationPath, projectId)
            .Save(
                new()
                {
                    Source = "roslyn-backed-mcp find_type_mutations 5.5.0",
                    Commit = "0123456789abcdef",
                    MeasuredAt = "2026-12-22T10:00:00.0000000+00:00",
                    Total = 3,
                    Waiting = "no running roslyn-backed-mcp server holds the workspace",
                    Files = new Dictionary<string, Harness.Core.Architecture.MutationFile>
                    {
                        ["src/Fixture.Core/Store.cs"] = new()
                        {
                            Hash = "00",
                            Types = 1,
                            Members =
                            [
                                new(
                                    "src/Fixture.Core/Store.cs",
                                    9,
                                    "Fixture.Core.Store",
                                    "Save",
                                    "Method",
                                    ["IO"],
                                    1,
                                    1
                                ),
                                new(
                                    "src/Fixture.Core/Store.cs",
                                    5,
                                    "Fixture.Core.Store",
                                    "Name",
                                    "Property",
                                    ["FieldWrite"],
                                    1,
                                    0
                                ),
                            ],
                        },
                    },
                }
            );

    /// <summary>
    /// A project with blueprints (coloured), a task in several statuses and one claimed, so lists and the activity feed
    /// have items to compare.
    /// </summary>
    internal static void Seed(SyncFixture fixture)
    {
        using var database = fixture.Database();
        var tasks = new TaskStore(database);
        tasks.ImportBlueprints(
            [
                new(
                    "BP-009",
                    "V13 Features and bugfixes",
                    "Ship v13",
                    ["Released", "Documented"],
                    "- one\n- two",
                    Color: "yellow"
                ),
                new("BP-008", "V12", Color: "lime"),
            ],
            "test",
            cancellationToken: Token
        );
        tasks.Import(
            [
                new TaskDefinition
                {
                    Id = "TASK-0001",
                    Title = "Ready one",
                    Blueprint = "BP-009",
                    Priority = "high",
                    Type = "spike",
                    Status = "ready",
                    Goal = "Try it out",
                    Acceptance = ["It runs"],
                    Scope = ["src"],
                    Validation = ["dotnet test"],
                    Notes = "A note",
                },
                new TaskDefinition
                {
                    Id = "TASK-0002",
                    Title = "Done one",
                    Blueprint = "BP-008",
                    Status = "done",
                },
                new TaskDefinition
                {
                    Id = "TASK-0003",
                    Title = "Claimed one",
                    Blueprint = "BP-009",
                    Status = "ready",
                },
            ],
            "test",
            cancellationToken: Token
        );
        // a claim, so the activity feed has a line
        tasks.Claim("TASK-0003", new("claude-code"), cancellationToken: Token);
        // a task waiting on another, and a proposal of each kind for the Inbox
        tasks.Import(
            [
                new TaskDefinition
                {
                    Id = "TASK-0004",
                    Title = "Waits",
                    Blueprint = "BP-009",
                    DependsOn = ["TASK-0001"],
                },
            ],
            "test",
            cancellationToken: Token
        );
        tasks.Propose(
            new TaskDefinition
            {
                Title = "Proposed task",
                Goal = "Its goal",
                Blueprint = "BP-009",
                Acceptance = ["Checked"],
                DependsOn = ["TASK-0001"],
                Scope = ["src"],
            },
            "seen while working",
            "agent:test",
            Token
        );
        tasks.ProposeBlueprint(
            "",
            new("", "Proposed blueprint", "Its goal", ["Done when shipped"], "a note"),
            "why",
            "agent:test",
            Token
        );
        // knowledge: one stated by the author, one an agent recorded for a path, one corrected, and a proposal
        // resembling the first
        var memories = new MemoryStore(database);
        memories.Put(
            new()
            {
                Type = "decision",
                Content = "Live updates use Server-Sent Events: the page only needs to know what changed.",
                Source = new("user", "design review", "human:dev"),
            },
            Token
        );
        memories.Put(
            new()
            {
                Type = "convention",
                Content = "Views use compiled bindings.",
                Scope = MemoryScope.Parse("path:src/Harness.Ui"),
                Confidence = 0.9,
            },
            Token
        );
        var old = memories.Put(new() { Type = "warning", Content = "The old warning" }, Token).Memory!;
        memories.Supersede(
            old.Id,
            new()
            {
                Type = "warning",
                Content = "The corrected warning",
                SupersedeReason = "clearer",
            },
            Token
        );
        memories.Propose(
            new(
                "decision",
                "Live updates use Server-Sent Events, not WebSocket",
                Source: new("agent", "src/LiveUpdates.cs", "agent:test"),
                Rationale: "seen in the code"
            ),
            Token
        );
        new FindingStore(database).Propose(
            new FindingProposal
            {
                Kind = "task",
                Scope = "project",
                Basis = "observation",
                Title = "Split the service",
                Body = "It does two things",
                Evidence = ["src/Service.cs:12"],
                ProposedBy = "agent:test",
            },
            Token
        );
    }

    /// <summary>Every property path of <paramref name="node"/>; array items share their array's path ("columns[].tasks[].id").</summary>
    private static HashSet<string> Paths(JsonNode? node)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? current, string at)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (name, value) in obj)
                    {
                        var path = at.Length is 0 ? name : at + "." + name;
                        paths.Add(path);
                        Walk(value, path);
                    }
                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item, at + "[]");
                    }
                    break;
                default:
                    break;
            }
        }
        Walk(node, "");
        return paths;
    }
}
