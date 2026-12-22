using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Findings;
using Harness.Integration.Sync;
using Harness.Ui.Api;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// Architecture › Packages' data against a real harness ui (TASK-0278): the direct packages come with the structure,
/// their marks from the packages endpoint (the package cache alone, offline, with its note), and POST packages/task
/// makes one update task with the versions and advisories in its goal, linked through the packages' finding keys so
/// the structure names it; a linked package or one with nothing to update is refused with the reason.
/// </summary>
[Collection("Provider processes")]
public sealed class UiPackagesTests
{
    private const string Feed = "https://feed.test/v3/index.json";
    private const string Core = "src/Fixture.Core/Fixture.Core.csproj";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PackagesShowTheirMarksAndMakeOneLinkedUpdateTask()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        fixture.Write(
            "nuget.config",
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="feed" value="{Feed}" />
              </packageSources>
              <packageSourceMapping>
                <clear />
                <packageSource key="feed"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """
        );
        var cache = PackageMetadataCache.For(Path.Combine(fixture.Global, "config.toml"));
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        cache.SaveService(
            Feed,
            new(at, "https://feed.test/v3-flatcontainer/", "https://feed.test/v3/vulnerabilities/index.json")
        );
        cache.SaveVersions(Feed, "Newtonsoft.Json", new(at, true, ["13.0.1", "13.0.3"]));
        cache.SaveVulnerabilities(Feed, new(at, [new("base", "https://feed.test/base.json", "1")]));
        cache.SavePage(
            Feed,
            "base",
            """
            {"newtonsoft.json":[{"url":"https://github.com/advisories/GHSA-test-json","severity":2,"versions":"[13.0.0, 13.0.2)"}]}
            """
        );
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        // the table's rows: the direct references the structure read gives, no task linked yet
        var structure = await api.StructureAsync(id, Token);
        structure
            .Architecture!.Projects.SelectMany(p => p.Packages)
            .Select(p => (p.Name, p.Version))
            .Should()
            .Equal(("Newtonsoft.Json", "13.0.1"));
        structure.PackageTasks.Should().BeEmpty();

        // its marks: a newer stable version and a high advisory, from the cache, saying it reads the cache alone
        var marks = await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1"], Token);
        var mark = marks
            .Packages.Should()
            .ContainKey("newtonsoft.json@13.0.1", string.Join(" / ", marks.Notes))
            .WhoseValue;
        mark.Latest.Should().Be("13.0.3");
        mark.Vulnerabilities.Should()
            .ContainSingle(v => v.Severity == "high" && v.Advisory == "https://github.com/advisories/GHSA-test-json");
        marks.Notes.Should().ContainSingle(n => n.Contains("HARNESS_NUGET_OFFLINE", StringComparison.Ordinal));

        // Create task: one task, the versions and advisories in its goal, linked to the package
        var made = await api.PackageTaskAsync(id, ["Newtonsoft.Json"], Token);
        made.Task.Should().StartWith("ARCH-");
        made.Packages.Should().Equal("Newtonsoft.Json");
        var task = (await api.TasksAsync(id, Token)).Tasks.Single(t => t.Id == made.Task);
        (task.Title, task.Priority, task.Type).Should().Be(("Update Newtonsoft.Json to 13.0.3", "high", "chore"));
        task.Goal.Should()
            .Contain("**Newtonsoft.Json** 13.0.1 → 13.0.3")
            .And.Contain(
                "high https://github.com/advisories/GHSA-test-json (affects [13.0.0, 13.0.2), fixed in 13.0.3)"
            );
        task.Scope.Should().Equal(Core);
        var linked = (await api.StructureAsync(id, Token)).PackageTasks;
        linked
            .Should()
            .ContainKey("Newtonsoft.Json")
            .WhoseValue.Should()
            .Match<FindingMark>(m => m.State == "task" && m.TaskId == made.Task && m.TaskProject == id);
        using (var database = fixture.Database())
        {
            // linked as a finding links its task: the vulnerable-package finding a sync reports shows the task
            new FindingStore(database)
                .MarkOf($"vulnerable-package:{Core}|Newtonsoft.Json", Token)!
                .TaskId.Should()
                .Be(made.Task);
        }

        // a linked package, or one the sources know nothing newer or vulnerable of, is refused with the reason
        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, ["Newtonsoft.Json"], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("already a task: " + made.Task);
        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, ["Nothing.Here"], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("nothing to update");
        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, [], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("packages is empty");

        // lookups turned off: a note, not an error, and no task
        var config = Path.Combine(fixture.Root, ".harness", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.AppendAllTextAsync(config, "\n[architecture.packages]\nenabled = false\n", Token);
        (await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1"], Token))
            .Notes.Should()
            .ContainSingle(n => n.Contains("enabled = false", StringComparison.Ordinal));
    }
}
