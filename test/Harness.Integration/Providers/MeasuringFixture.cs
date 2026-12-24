using System.Diagnostics;
using System.Globalization;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Metrics;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Integration.Sync;
using Harness.Integration.Web;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// Projects of C# files and a shared fake server that measures them (TASK-0301), in a configuration directory of their
/// own. Disposing ends the background measurer and every server started there.
/// </summary>
internal sealed class MeasuringFixture : IDisposable
{
    private MeasuringFixture(SyncFixture sync) => Sync = sync;

    public SyncFixture Sync { get; }
    public ProviderFixture Server { get; } = new();
    public string Global => Sync.Global;
    public SharedServerFiles Servers => new(Path.Combine(Global, "shared-servers"));
    public BackgroundServerFiles Measurer => new(Path.Combine(Global, "measuring"), "measure");

    /// <summary>The id of every fake server process started, in order.</summary>
    public string[] Starts => Lines("starts.log");

    /// <summary>The name of every tool called, refused calls included.</summary>
    public string[] Calls => Lines("calls.log");

    public string[] Refused => Lines("refused.log");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <param name="files">C# files, each with one type to ask about.</param>
    /// <param name="limit">The limit the server's configuration states, in calls per window.</param>
    /// <param name="windowSeconds">Its window.</param>
    public static async Task<MeasuringFixture> CreateAsync(int files, int limit = 1_000_000, int windowSeconds = 60)
    {
        var fixture = new MeasuringFixture(await SyncFixture.CreateAsync());
        try
        {
            await AddFilesAsync(fixture.Sync, files);
            fixture.Server.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
            fixture.Server.Write("refs.json", """{"items":[{"name":"Handle","path":"src/Handler.cs","line":12}]}""");
            fixture.Server.Write("readiness.json", """{"verdict":"ready"}""");
            fixture.Server.Write("metrics.json", """{"metrics":[]}""");
            fixture.Server.Write(
                "mutations.json",
                """{"type":{"fullyQualifiedName":"App.Any"},"mutatingMembers":[{"name":"Save","kind":"Method","line":3,"scopes":["IO"],"callers":1}]}"""
            );
            await File.AppendAllTextAsync(
                Path.Combine(fixture.Global, "config.toml"),
                fixture.Configuration(limit, windowSeconds),
                Token
            );
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    /// <summary>The harness executable, as a Git hook runs it.</summary>
    public static string Harness =>
        Path.ChangeExtension(UiFixture.CliPath, OperatingSystem.IsWindows() ? ".exe" : null);

    /// <summary>Another project of the same machine; the caller disposes it before this fixture.</summary>
    public async Task<SyncFixture> AddProjectAsync(int files)
    {
        var project = await SyncFixture.CreateAsync();
        try
        {
            await AddFilesAsync(project, files);
            // known to this fixture's machine, not to its own
            await new ProjectLifecycle(Path.Combine(Global, "config.toml"), "test").InitAsync(
                project.Root,
                cancellationToken: Token
            );
            return project;
        }
        catch
        {
            project.Dispose();
            throw;
        }
    }

    public Task<(int Code, string Output, string Error)> CliAsync(params string[] args) =>
        RunAsync("dotnet", [UiFixture.CliPath, .. args]);

    /// <summary>
    /// Runs a program in the project, reading its output to the end, with the fixture's configuration directory and a
    /// home of its own: nothing it writes reaches the user's.
    /// </summary>
    public async Task<(int Code, string Output, string Error)> RunAsync(string executable, string[] args)
    {
        using var process = new Process
        {
            StartInfo = new(executable, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Sync.Root,
            },
        };
        var environment = process.StartInfo.Environment;
        environment["HARNESS_CONFIG_DIR"] = Global;
        environment["HOME"] = environment["USERPROFILE"] = Sync.DirectoryRoot;
        environment["CLAUDE_CONFIG_DIR"] = Path.Combine(Sync.DirectoryRoot, "claude");
        environment["CODEX_HOME"] = Path.Combine(Sync.DirectoryRoot, "codex");
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Sync.DirectoryRoot, "absent.gitconfig");
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var error = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        return (process.ExitCode, await output, await error);
    }

    private static async Task AddFilesAsync(SyncFixture sync, int files)
    {
        sync.Write("App/App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        for (var index = 0; index < files; index++)
        {
            var name = "Type" + index.ToString("000", CultureInfo.InvariantCulture);
            sync.Write(
                $"App/{name}.cs",
                $"namespace App;\npublic sealed class {name}\n{{\n    public void Save() {{ }}\n}}\n"
            );
        }

        await sync.CommitAsync("types");
    }

    public string ProjectId(SyncFixture? project = null)
    {
        using var database = (project ?? Sync).Database();
        return ProjectStore.Load(database)!.Id;
    }

    public MutationMeasurement? Mutations(SyncFixture? project = null) =>
        MutationStore.For(Path.Combine(Global, "config.toml"), ProjectId(project)).Load();

    public ComplexityMeasurement? Complexity(SyncFixture? project = null) =>
        ComplexityStore.For(Path.Combine(Global, "config.toml"), ProjectId(project)).Load();

    /// <summary>How many side effect findings the project has now.</summary>
    public int SideEffectFindings()
    {
        using var database = Sync.Database();
        return new FindingStore(database)
            .Current(Token)
            .Findings.Count(finding => finding.Kind == SideEffectsReader.Kind);
    }

    /// <summary>Whether every file is asked and measured.</summary>
    public bool Complete(SyncFixture? project = null) =>
        Mutations(project) is { Total: > 0 } mutations
        && mutations.Files.Count == mutations.Total
        && Complexity(project) is { Total: > 0 } complexity
        && complexity.Files.Count == complexity.Total;

    public async Task UntilMeasuredAsync(SyncFixture? project = null)
    {
        await EventuallyAsync(() => Complete(project));
        await IdleAsync();
    }

    /// <summary>Waits until no measurer and no server it started runs.</summary>
    public Task IdleAsync() => EventuallyAsync(() => !Measurer.IsRunning() && Servers.Running().Count is 0);

    public static Task EventuallyAsync(Func<bool> condition) =>
        ProviderFixture.EventuallyAsync(condition, TimeSpan.FromSeconds(60));

    /// <summary>What the last measurer logged, for a failure's message.</summary>
    public string Log => string.Join('\n', Measurer.LastLines());

    public void Dispose()
    {
        // first the measurer, so that it starts no further server
        using (var measurer = Measurer.Read()?.Find())
        {
            measurer?.Kill(entireProcessTree: true);
            measurer?.WaitForExit(TimeSpan.FromSeconds(10));
        }

        foreach (var record in Servers.Running())
        {
            End(record.BrokerPid);
        }

        Server.Dispose();
        Sync.Dispose();
    }

    private static void End(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // Gone already.
        }
    }

    private string Configuration(int limit, int window) =>
        $$"""

            [providers.fake]
            type = "mcp"
            command = "dotnet"
            args = ['{{ProviderFixture.Worker}}', "normal", '{{Server.Root}}']
            shared = true
            env = { HARNESS_PROVIDER_STARTS = '{{Path.Combine(
                Server.Root,
                "starts.log"
            )}}', HARNESS_PROVIDER_CALLS = '{{Path.Combine(
                Server.Root,
                "calls.log"
            )}}', ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS = "{{limit.ToString(
                CultureInfo.InvariantCulture
            )}}", ROSLYNMCP_RATE_LIMIT_WINDOW_SECONDS = "{{window.ToString(CultureInfo.InvariantCulture)}}" }

            [providers.fake.load]
            tool = "workspace_load"
            args = { path = "{root}" }
            value = "workspaceId"

            [providers.fake.readiness]
            tool = "readiness"
            args = { ws = "{load}" }
            verdict = "verdict"

            [providers.fake.capabilities."code.references"]
            tool = "refs"
            args = { ws = "{load}", name = "{query}" }
            items = "items"
            fields = { name = "name", path = "path", start_line = "line" }
            evidence = "exact"

            [providers.fake.complexity]
            tool = "metrics"
            args = { ws = "{load}" }
            files = "files"
            batch = 10
            limit = 1000
            items = "metrics"
            path = "path"
            line = "line"
            name = "name"
            value = "value"

            [providers.fake.mutations]
            tool = "mutations"
            args = { ws = "{load}", file = "{file}", line = "{line}" }
            batch = 4
            type = "type.fullyQualifiedName"
            items = "mutatingMembers"
            name = "name"
            kind = "kind"
            path = "path"
            line = "line"
            scopes = "scopes"
            callers = "callers"

            """;

    /// <summary>A log's lines, read while the server may be appending to it.</summary>
    private string[] Lines(string name)
    {
        try
        {
            using var reader = new StreamReader(
                new FileStream(
                    Path.Combine(Server.Root, name),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                )
            );
            return reader
                .ReadToEnd()
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }
}
