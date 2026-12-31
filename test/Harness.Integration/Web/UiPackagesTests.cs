using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Findings;
using Harness.Integration.Registries;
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
        fixture.Write("nuget.config", NuGetConfig(Feed));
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
        (marks.CheckedAt, marks.CanCheck).Should().Be((at, true));

        // Check now while offline: the source is not asked, which the note says, and the answer stays as old as it is
        var check = await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1"], Token, refresh: true);
        check.Should().BeEquivalentTo(marks);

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
        var off = await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1"], Token);
        off.Notes.Should().ContainSingle(n => n.Contains("enabled = false", StringComparison.Ordinal));
        (off.CheckedAt, off.CanCheck).Should().Be((null, false));
    }

    /// <summary>
    /// Check now against a real harness ui (TASK-0327): the npm registry is asked again although its answers are
    /// fresh, while a NuGet source that refuses keeps its cached marks and their time, with the reason.
    /// </summary>
    [Fact]
    public async Task CheckNowAsksTheSourcesAgainAndKeepsWhatAFailingOneSaidBefore()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        using var authority = new TestAuthority();
        await using var feed = new TlsPackageServer();
        await using var registry = new TlsPackageServer(authority: authority);
        var source = feed.Url + "index.json";
        fixture.Write("nuget.config", NuGetConfig(source));
        fixture.Write("ClientApp/ca.pem", authority.Pem);
        fixture.Write("ClientApp/.npmrc", $"registry={registry.Url}\n//127.0.0.1:{registry.Port}/:cafile=ca.pem\n");
        fixture.Write("ClientApp/package.json", """{ "name": "client", "dependencies": { "left-pad": "1.0.0" } }""");
        fixture.Write(
            "ClientApp/package-lock.json",
            """
            { "name": "client", "lockfileVersion": 3, "requires": true,
              "packages": {
                "": { "name": "client", "dependencies": { "left-pad": "1.0.0" } },
                "node_modules/left-pad": { "version": "1.0.0" }
              } }
            """
        );
        await fixture.CommitAsync("a client app");
        var cache = PackageMetadataCache.For(Path.Combine(fixture.Global, "config.toml"));
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        cache.SaveService(source, new(at, feed.Url + "flat/", ""));
        cache.SaveVersions(source, "Newtonsoft.Json", new(at, true, ["13.0.1", "13.0.3"]));
        var absent = Path.Combine(fixture.DirectoryRoot, "absent.npmrc");
        await using var server = await UiFixture.StartAsync(
            fixture,
            environment: new Dictionary<string, string>
            {
                ["HARNESS_NUGET_OFFLINE"] = "0",
                ["HARNESS_NPM_OFFLINE"] = "0",
                ["npm_config_userconfig"] = absent,
                ["npm_config_globalconfig"] = absent,
                ["NO_PROXY"] = "127.0.0.1",
            }
        );
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var opened = await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0"], Token);
        opened.CheckedAt.Should().BeAfter(at).And.BeBefore(DateTimeOffset.UtcNow.AddSeconds(1));
        var asked = registry.Requests;
        asked.Should().BeGreaterThan(0);
        (await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0"], Token)).CheckedAt.Should().Be(opened.CheckedAt);
        registry.Requests.Should().Be(asked, "a reload uses the answers of the last 24 h");

        var check = await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0"], Token, refresh: true);
        registry.Requests.Should().Be(asked * 2, "all that the marks rest on is asked again");
        check.CheckedAt.Should().BeAfter(opened.CheckedAt.Value);
        check.Packages.Should().BeEquivalentTo(opened.Packages);

        string[] both = ["Newtonsoft.Json@13.0.1", "npm:left-pad@1.0.0"];
        check = await api.PackageMarksAsync(id, both, Token, refresh: true);
        registry.Requests.Should().Be(asked * 3);
        check.Packages["newtonsoft.json@13.0.1"].Latest.Should().Be("13.0.3", "what the source said before stays");
        check.CheckedAt.Should().Be(at);
        check.Problems.Should().ContainSingle().Which.Kind.Should().Be("tls");
        cache.Versions(source, "Newtonsoft.Json")!.Fetched.Should().Be(at);
    }

    private const string NpmRegistry = "https://npm.test/";
    private const string Secret = "npm-secret-token-0288";

    /// <summary>
    /// A ClientApp beside the .NET projects (TASK-0288): left-pad 1.0.0 (deprecated, outdated and with a high
    /// advisory) and lodash 4.17.21 (current) from its lock file and a private registry whose token its .npmrc holds,
    /// and a tools folder without a lock file; the registry's answers are in the npm cache, as a lookup left them.
    /// </summary>
    internal static void WriteClientApp(SyncFixture fixture)
    {
        fixture.Write("ClientApp/.npmrc", $"registry={NpmRegistry}\n//npm.test/:_authToken={Secret}\n");
        fixture.Write(
            "ClientApp/package.json",
            """
            { "name": "client", "private": true,
              "dependencies": { "left-pad": "^1.0.0", "lodash": "^4.17.0" } }
            """
        );
        fixture.Write(
            "ClientApp/package-lock.json",
            """
            { "name": "client", "lockfileVersion": 3, "requires": true,
              "packages": {
                "": { "name": "client", "dependencies": { "left-pad": "^1.0.0", "lodash": "^4.17.0" } },
                "node_modules/left-pad": { "version": "1.0.0" },
                "node_modules/lodash": { "version": "4.17.21" }
              } }
            """
        );
        fixture.Write(
            "tools/package.json",
            """
            { "name": "tools", "private": true, "devDependencies": { "typescript": "^5.4.0" } }
            """
        );
        var cache = NpmMetadataCache.For(Path.Combine(fixture.Global, "config.toml"));
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        cache.SavePackument(
            NpmRegistry,
            new(
                at,
                true,
                new(
                    "left-pad",
                    ["1.0.0", "1.1.0", "1.3.0", "2.0.0-beta.1"],
                    new Dictionary<string, string> { ["latest"] = "1.3.0" },
                    new Dictionary<string, string> { ["1.0.0"] = "use String.prototype.padStart()" }
                )
            )
        );
        cache.SavePackument(
            NpmRegistry,
            new(
                at,
                true,
                new(
                    "lodash",
                    ["4.17.20", "4.17.21"],
                    new Dictionary<string, string> { ["latest"] = "4.17.21" },
                    new Dictionary<string, string>()
                )
            )
        );
        cache.SaveAdvisories(
            NpmRegistry,
            "left-pad",
            new(at, ["1.0.0"], [new("high", "https://github.com/advisories/GHSA-test-lpad", "padding", "<1.1.0")])
        );
        cache.SaveAdvisories(NpmRegistry, "lodash", new(at, ["4.17.21"], []));
    }

    [Fact]
    public async Task NpmPackagesOfAMixedRepositoryShowTheirMarksAndMakeTheirOwnLinkedUpdateTask()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        WriteClientApp(fixture);
        await fixture.CommitAsync("a client app");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        // the inventory: the .csproj NuGet packages and each package.json's npm ones, with the lock file's versions
        var structure = await api.StructureAsync(id, Token);
        var manifests = structure.Inventory!.Manifests.Where(m => m.Packages.Count > 0).ToArray();
        manifests
            .Select(m => (m.Path, m.Ecosystem, m.Lock))
            .Should()
            .Equal(
                ("ClientApp/package.json", "npm", "ClientApp/package-lock.json"),
                ("src/Fixture.Core/Fixture.Core.csproj", "nuget", null),
                ("tools/package.json", "npm", null)
            );
        manifests[0]
            .Packages.Select(p => (p.Name, p.Declared, p.Version))
            .Should()
            .Equal(("left-pad", "^1.0.0", "1.0.0"), ("lodash", "^4.17.0", "4.17.21"));
        manifests[2].Packages.Single().Version.Should().BeNull("no lock file names the version installed");

        // the marks, keyed per ecosystem: npm's from the cache (HARNESS_NPM_OFFLINE), deprecation included
        var marks = await api.PackageMarksAsync(
            id,
            ["Newtonsoft.Json@13.0.1", "npm:left-pad@1.0.0", "npm:lodash@4.17.21"],
            Token
        );
        marks
            .Packages.Keys.Should()
            .Contain(["npm:left-pad@1.0.0", "npm:lodash@4.17.21"], string.Join(" / ", marks.Notes));
        var pad = marks.Packages["npm:left-pad@1.0.0"];
        (pad.Version, pad.Latest, pad.Deprecated).Should().Be(("1.0.0", "1.3.0", "use String.prototype.padStart()"));
        pad.Vulnerabilities.Should()
            .ContainSingle(v =>
                v.Severity == "high"
                && v.Advisory == "https://github.com/advisories/GHSA-test-lpad"
                && v.Fixed == "1.1.0"
            );
        marks.Packages["npm:lodash@4.17.21"].Latest.Should().BeNull();
        marks.Notes.Should().Contain(n => n.Contains("HARNESS_NPM_OFFLINE", StringComparison.Ordinal));

        // Create task on left-pad: its manifest, versions, advisory and deprecation, linked by its npm id alone
        var made = await api.PackageTaskAsync(id, ["npm:left-pad"], Token);
        made.Packages.Should().Equal("npm:left-pad");
        var task = (await api.TasksAsync(id, Token)).Tasks.Single(t => t.Id == made.Task);
        (task.Title, task.Priority).Should().Be(("Update left-pad to 1.3.0", "high"));
        task.Goal.Should()
            .StartWith("Update the npm package left-pad")
            .And.Contain("**left-pad** 1.0.0 → 1.3.0")
            .And.Contain("high https://github.com/advisories/GHSA-test-lpad (affects <1.1.0, fixed in 1.1.0)")
            .And.Contain("deprecated: use String.prototype.padStart()");
        task.Notes.Should().Contain("left-pad: ClientApp/package.json");
        task.Scope.Should().Equal("ClientApp/package.json");
        var linked = (await api.StructureAsync(id, Token)).PackageTasks;
        linked.Keys.Should().Equal("npm:left-pad");
        linked["npm:left-pad"].TaskId.Should().Be(made.Task);
        using (var database = fixture.Database())
        {
            var findings = new FindingStore(database);
            findings.MarkOf("vulnerable-package:ClientApp/package.json|left-pad", Token)!.TaskId.Should().Be(made.Task);
            findings.MarkOf($"vulnerable-package:{Core}|Newtonsoft.Json", Token).Should().BeNull();
        }

        // a package without a version in use is never looked up, so it cannot be updated by a task
        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, ["npm:typescript"], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("nothing to update");

        // the .npmrc token never leaves the machine's configuration
        var raw =
            await server.Client.GetStringAsync($"/api/projects/{id}/structure", Token)
            + await server.Client.GetStringAsync(
                $"/api/projects/{id}/packages?packages=npm:left-pad@1.0.0,npm:lodash@4.17.21",
                Token
            )
            + task.Goal
            + task.Notes;
        raw.Should().NotContain(Secret);
    }

    /// <summary>
    /// The same ClientApp locked by pnpm (TASK-0331): the marks and the update task are for the versions
    /// pnpm-lock.yaml names, not the declared ranges, and a package it takes from git is never looked up.
    /// </summary>
    [Fact]
    public async Task PnpmLockedPackagesAreMarkedAtTheVersionInUse()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        WriteClientApp(fixture);
        File.Delete(Path.Combine(fixture.Root, "ClientApp", "package-lock.json"));
        fixture.Write(
            "ClientApp/package.json",
            """
            { "name": "client", "private": true,
              "dependencies": { "left-pad": "^1.0.0", "lodash": "catalog:", "forked": "^1.0.0" } }
            """
        );
        fixture.Write(
            "ClientApp/pnpm-lock.yaml",
            """
            lockfileVersion: '9.0'

            importers:

              .:
                dependencies:
                  forked:
                    specifier: ^1.0.0
                    version: https://codeload.github.com/acme/forked/tar.gz/1d7e288222b53a0cab90a331f1865220ec29560c
                  left-pad:
                    specifier: ^1.0.0
                    version: 1.0.0
                  lodash:
                    specifier: 'catalog:'
                    version: 4.17.21

            packages:

              left-pad@1.0.0:
                resolution: {integrity: sha512-AAAA}

            snapshots:

              left-pad@1.0.0: {}
            """
        );
        await fixture.CommitAsync("a client app");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var structure = await api.StructureAsync(id, Token);
        var client = structure.Inventory!.Manifests.Single(m => m.Path == "ClientApp/package.json");
        client.Lock.Should().Be("ClientApp/pnpm-lock.yaml");
        client
            .Packages.Select(p => (p.Name, p.Declared, p.Version, p.Source))
            .Should()
            .Equal(
                ("left-pad", "^1.0.0", "1.0.0", "registry"),
                ("lodash", "catalog:", "4.17.21", "registry"),
                ("forked", "^1.0.0", null, "git")
            );

        var marks = await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0", "npm:lodash@4.17.21"], Token);
        var pad = marks.Packages["npm:left-pad@1.0.0"];
        (pad.Version, pad.Latest).Should().Be(("1.0.0", "1.3.0"));
        pad.Vulnerabilities.Should().ContainSingle(v => v.Severity == "high" && v.Fixed == "1.1.0");

        var made = await api.PackageTaskAsync(id, ["npm:left-pad"], Token);
        var task = (await api.TasksAsync(id, Token)).Tasks.Single(t => t.Id == made.Task);
        task.Title.Should().Be("Update left-pad to 1.3.0");
        task.Goal.Should().Contain("**left-pad** 1.0.0 → 1.3.0").And.Contain("affects <1.1.0, fixed in 1.1.0");

        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, ["npm:forked"], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("nothing to update");
    }

    /// <summary>
    /// The same ClientApp locked by Yarn 4 (TASK-0332): the marks and the update task are for the versions yarn.lock
    /// names, also through a resolution and a catalog, and a package it takes from git is never looked up.
    /// </summary>
    [Fact]
    public async Task YarnLockedPackagesAreMarkedAtTheVersionInUse()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        WriteClientApp(fixture);
        File.Delete(Path.Combine(fixture.Root, "ClientApp", "package-lock.json"));
        fixture.Write(
            "ClientApp/package.json",
            """
            { "name": "client", "private": true,
              "resolutions": { "left-pad": "1.0.0" },
              "dependencies": { "left-pad": "^1.0.0", "lodash": "catalog:", "forked": "acme/forked" } }
            """
        );
        fixture.Write("ClientApp/.yarnrc.yml", "catalog:\n  lodash: ^4.17.0\n");
        fixture.Write(
            "ClientApp/yarn.lock",
            """
            __metadata:
              version: 8
              cacheKey: 10c0

            "client@workspace:.":
              version: 0.0.0-use.local
              resolution: "client@workspace:."
              languageName: unknown
              linkType: soft

            "forked@acme/forked":
              version: 9.9.9
              resolution: "forked@https://github.com/acme/forked.git#commit=1d7e288222b53a0cab90a331f1865220ec29560c"
              languageName: node
              linkType: hard

            "left-pad@npm:1.0.0":
              version: 1.0.0
              resolution: "left-pad@npm:1.0.0"
              languageName: node
              linkType: hard

            "lodash@npm:^4.17.0":
              version: 4.17.21
              resolution: "lodash@npm:4.17.21"
              languageName: node
              linkType: hard
            """
        );
        await fixture.CommitAsync("a client app");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var structure = await api.StructureAsync(id, Token);
        var client = structure.Inventory!.Manifests.Single(m => m.Path == "ClientApp/package.json");
        client.Lock.Should().Be("ClientApp/yarn.lock");
        client.Notes.Should().BeNull();
        client
            .Packages.Select(p => (p.Name, p.Declared, p.Version, p.Source))
            .Should()
            .Equal(
                ("left-pad", "^1.0.0", "1.0.0", "registry"),
                ("lodash", "catalog:", "4.17.21", "registry"),
                ("forked", "acme/forked", null, "git")
            );

        var marks = await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0", "npm:lodash@4.17.21"], Token);
        var pad = marks.Packages["npm:left-pad@1.0.0"];
        (pad.Version, pad.Latest).Should().Be(("1.0.0", "1.3.0"));
        pad.Vulnerabilities.Should().ContainSingle(v => v.Severity == "high" && v.Fixed == "1.1.0");

        var made = await api.PackageTaskAsync(id, ["npm:left-pad"], Token);
        var task = (await api.TasksAsync(id, Token)).Tasks.Single(t => t.Id == made.Task);
        task.Title.Should().Be("Update left-pad to 1.3.0");
        task.Goal.Should().Contain("**left-pad** 1.0.0 → 1.3.0").And.Contain("affects <1.1.0, fixed in 1.1.0");

        (
            await FluentActions
                .Awaiting(() => api.PackageTaskAsync(id, ["npm:forked"], Token))
                .Should()
                .ThrowAsync<HarnessApiException>()
        )
            .Which.Message.Should()
            .Contain("nothing to update");
    }

    [Fact]
    public async Task PubPackagesShowTheirMarksFromTheCacheAndMakeTheirOwnLinkedUpdateTask()
    {
        using var fixture = await Registries.PubDevTests.AppAsync();
        await Registries.PubDevTests.SeedAsync(Path.Combine(fixture.Global, "config.toml"));
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var marks = await api.PackageMarksAsync(id, ["pub:kit@1.0.0", "pub:acme_hosted@1.0.0"], Token);
        marks.Packages.Keys.Should().Equal("pub:kit@1.0.0");
        var kit = marks.Packages["pub:kit@1.0.0"];
        (kit.Latest, kit.Retracted, kit.Deprecated)
            .Should()
            .Be(("1.1.0", true, "discontinued, replaced by better_kit"));
        kit.Vulnerabilities.Should().ContainSingle(v => v.Severity == "high" && v.Fixed == "1.1.0");
        marks.Notes.Should().Contain(n => n.Contains("HARNESS_PUB_OFFLINE", StringComparison.Ordinal));

        var made = await api.PackageTaskAsync(id, ["pub:kit"], Token);
        made.Packages.Should().Equal("pub:kit");
        var task = (await api.TasksAsync(id, Token)).Tasks.Single(t => t.Id == made.Task);
        task.Title.Should().Be("Update kit to 1.1.0");
        task.Goal.Should()
            .StartWith("Update the pub package kit")
            .And.Contain("**kit** 1.0.0 → 1.1.0")
            .And.Contain("GHSA-kit (affects <1.1.0, fixed in 1.1.0)")
            .And.Contain("deprecated: discontinued, replaced by better_kit")
            .And.Contain("retracted by its publisher: 1.0.0");
        task.Scope.Should().BeEquivalentTo("pubspec.yaml", "packages/core/pubspec.yaml");
        (await api.StructureAsync(id, Token)).PackageTasks["pub:kit"].TaskId.Should().Be(made.Task);
    }

    /// <summary>
    /// A NuGet source and an npm registry whose certificate comes from an unknown CA (TASK-0292): the packages answer
    /// names each with its URL, the reason and the fix, word for word as harness doctor's checks do.
    /// </summary>
    [Fact]
    public async Task SourcesThatCannotBeReadSayWhyAndHowToFixItInDoctorsWords()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        await using var feed = new TlsPackageServer();
        await using var registry = new TlsPackageServer();
        fixture.Write("nuget.config", NuGetConfig(feed.Url + "index.json"));
        fixture.Write("ClientApp/.npmrc", $"registry={registry.Url}\n");
        fixture.Write(
            "ClientApp/package.json",
            """
            { "name": "client", "private": true, "dependencies": { "left-pad": "1.0.0" } }
            """
        );
        fixture.Write(
            "ClientApp/package-lock.json",
            """
            { "name": "client", "lockfileVersion": 3, "requires": true,
              "packages": {
                "": { "name": "client", "dependencies": { "left-pad": "1.0.0" } },
                "node_modules/left-pad": { "version": "1.0.0" }
              } }
            """
        );
        await fixture.CommitAsync("a client app");
        var absent = Path.Combine(fixture.DirectoryRoot, "absent.npmrc");
        await using var server = await UiFixture.StartAsync(
            fixture,
            environment: new Dictionary<string, string>
            {
                // both sources are on the loopback address
                ["HARNESS_NUGET_OFFLINE"] = "0",
                ["HARNESS_NPM_OFFLINE"] = "0",
                ["npm_config_userconfig"] = absent,
                ["npm_config_globalconfig"] = absent,
                ["NO_PROXY"] = "127.0.0.1",
            }
        );
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var marks = await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1", "npm:left-pad@1.0.0"], Token);

        marks.Packages.Should().BeEmpty();
        marks.Notes.Should().BeEmpty();
        marks
            .Problems.Select(p => (p.Source, p.Kind))
            .Should()
            .Equal(($"feed ({feed.Url}index.json)", "tls"), ($"{registry.Url} (registry)", "tls"));
        marks
            .Problems.Should()
            .OnlyContain(p =>
                p.Reason.Contains("the certificate's issuer is not trusted", StringComparison.Ordinal)
                && p.Fix.Contains("trust store", StringComparison.Ordinal)
            );

        // harness doctor's checks of the same repository, reading the same sources
        var global = Path.Combine(fixture.DirectoryRoot, "doctor", "config.toml");
        var nuget = await PackageSourcesCheck.CheckAsync(fixture.Root, global, "", null, Token);
        var npm = await NpmRegistriesCheck.CheckAsync(
            fixture.Root,
            global,
            "",
            "",
            null,
            Token,
            new Dictionary<string, string>()
        );
        foreach (var (check, problem) in new[] { (nuget!, marks.Problems[0]), (npm!, marks.Problems[1]) })
        {
            check.Detail.Should().Contain(problem.Source + ": " + problem.Reason);
            check.Fix.Should().Be(problem.Fix);
        }

        (feed.Requests, registry.Requests).Should().Be((0, 0));
    }

    /// <summary>
    /// A registry with a private CA (TASK-0293) in a real harness ui: its package is marked through the cafile named
    /// for it, while the general cafile, which does not exist, is a note with its file and origin, as in doctor.
    /// </summary>
    [Fact]
    public async Task ARegistryWithACafileIsReadWhileABrokenOneIsReportedAsDoctorDoes()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        using var authority = new TestAuthority();
        await using var registry = new TlsPackageServer(authority: authority);
        fixture.Write(
            "ClientApp/.npmrc",
            $"registry={registry.Url}\ncafile=absent.pem\n//127.0.0.1:{registry.Port}/:cafile=ca.pem\n"
        );
        fixture.Write("ClientApp/ca.pem", authority.Pem);
        fixture.Write(
            "ClientApp/package.json",
            """
            { "name": "client", "private": true, "dependencies": { "left-pad": "1.0.0" } }
            """
        );
        fixture.Write(
            "ClientApp/package-lock.json",
            """
            { "name": "client", "lockfileVersion": 3, "requires": true,
              "packages": {
                "": { "name": "client", "dependencies": { "left-pad": "1.0.0" } },
                "node_modules/left-pad": { "version": "1.0.0" }
              } }
            """
        );
        await fixture.CommitAsync("a client app");
        var absent = Path.Combine(fixture.DirectoryRoot, "absent.npmrc");
        await using var server = await UiFixture.StartAsync(
            fixture,
            environment: new Dictionary<string, string>
            {
                ["HARNESS_NPM_OFFLINE"] = "0",
                ["npm_config_userconfig"] = absent,
                ["npm_config_globalconfig"] = absent,
                ["NO_PROXY"] = "127.0.0.1",
            }
        );
        var id = (string)
            JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var marks = await api.PackageMarksAsync(id, ["npm:left-pad@1.0.0"], Token);

        marks.Problems.Should().BeEmpty();
        var mark = marks.Packages.Should().ContainKey("npm:left-pad@1.0.0").WhoseValue;
        mark.Latest.Should().Be("1.3.0");
        mark.Vulnerabilities.Should().ContainSingle(v => v.Severity == "high");
        var note = marks.Notes.Should().ContainSingle().Subject;
        note.Should().StartWith("npm configuration: cafile in ").And.Contain("does not exist");
        note.Should().Contain(Path.Combine("ClientApp", ".npmrc")).And.Contain(Path.Combine("ClientApp", "absent.pem"));

        var doctor = await NpmRegistriesCheck.CheckAsync(
            fixture.Root,
            Path.Combine(fixture.DirectoryRoot, "doctor", "config.toml"),
            "",
            "",
            null,
            Token,
            new Dictionary<string, string>()
        );
        doctor!.Level.Should().Be("warn");
        doctor.Detail.Should().StartWith("npm versions and advisories are read from").And.Contain("absent.pem");
        doctor.Fix.Should().Contain("point cafile at a PEM file");
    }

    /// <summary>
    /// The statistics of the built-in package providers without any table (TASK-0321): agents' package_api calls and
    /// the lookups the Packages page makes, a successful npm one and a failed NuGet one, each once and by ecosystem.
    /// </summary>
    [Fact]
    public async Task TheBuiltInPackageProvidersShowAgentsCallsAndHarnesssOwnRegistryLookupsTogether()
    {
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await UiFixtureShapeTests.CodeAsync(fixture);
        using var authority = new TestAuthority();
        await using var feed = new TlsPackageServer();
        await using var registry = new TlsPackageServer(authority: authority);
        fixture.Write("nuget.config", NuGetConfig(feed.Url + "index.json"));
        fixture.Write("ClientApp/ca.pem", authority.Pem);
        fixture.Write("ClientApp/tsconfig.json", "{}");
        fixture.Write("ClientApp/index.ts", "export const one = 1;\n");
        fixture.Write(
            "ClientApp/.npmrc",
            $"registry={registry.Url}\n//127.0.0.1:{registry.Port}/:cafile=ca.pem\n//127.0.0.1:{registry.Port}/:_authToken={Secret}\n"
        );
        fixture.Write("ClientApp/package.json", """{ "name": "client", "dependencies": { "left-pad": "1.0.0" } }""");
        fixture.Write(
            "ClientApp/package-lock.json",
            """
            { "name": "client", "lockfileVersion": 3, "requires": true,
              "packages": {
                "": { "name": "client", "dependencies": { "left-pad": "1.0.0" } },
                "node_modules/left-pad": { "version": "1.0.0" }
              } }
            """
        );
        await fixture.CommitAsync("a client app");
        using (var database = fixture.Database())
        {
            var store = new Harness.Infrastructure.Telemetry.TelemetryStore(database);
            var asked = DateTimeOffset.UtcNow.AddHours(-1);
            store.RecordProvider(new(asked, "nuget", "package.info", "Serilog", 0, 900, 80, false, Text: true), Token);
            store.RecordProvider(new(asked, "npm", "package.info", "left-pad", 0, 400, 30, false, Text: true), Token);
        }

        var absent = Path.Combine(fixture.DirectoryRoot, "absent.npmrc");
        await using var server = await UiFixture.StartAsync(
            fixture,
            environment: new Dictionary<string, string>
            {
                ["HARNESS_NUGET_OFFLINE"] = "0",
                ["HARNESS_NPM_OFFLINE"] = "0",
                ["npm_config_userconfig"] = absent,
                ["npm_config_globalconfig"] = absent,
                ["NO_PROXY"] = "127.0.0.1",
            }
        );
        var root =
            "/api/projects/"
            + (string)
                JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!["projects"]![0]!["id"]!;
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };
        var id = root["/api/projects/".Length..];

        // no table names them: they serve by the repository's languages, and are listed as harness's own
        var listed = (await api.ProvidersAsync(id, 30, Token)).Providers!;
        listed
            .Where(p => p.Ecosystem is not null)
            .Select(p => (p.Name, p.Type, p.Ecosystem, p.Only.Count))
            .Should()
            .Equal(("npm", "builtin", "npm", 0), ("nuget", "builtin", "NuGet", 0));

        // npm is answered twice, once from the cache; NuGet's source is refused each time
        for (var i = 0; i < 2; i++)
        {
            var marks = await api.PackageMarksAsync(id, ["Newtonsoft.Json@13.0.1", "npm:left-pad@1.0.0"], Token);
            marks.Packages.Keys.Should().Equal("npm:left-pad@1.0.0");
        }

        var stats = await api.ProviderStatsAsync(id, "nuget,npm", 7, Token);
        stats
            .Kinds.Select(k => (k.Provider, k.Kind, k.Internal, k.Calls, string.Join(",", k.Results.Keys)))
            .Should()
            .BeEquivalentTo([
                ("nuget", "package.info", false, 1, "ok"),
                ("npm", "package.info", false, 1, "ok"),
                ("nuget", "harness:registry.source", true, 2, "error"),
                ("npm", "harness:registry.versions", true, 1, "items"),
                ("npm", "harness:registry.vulnerabilities", true, 1, "items"),
            ]);
        stats.Kinds.Select(k => k.Internal).Should().BeInAscendingOrder();
        stats
            .Kinds.Where(k => !k.Internal)
            .Select(k => (k.Provider, k.MedianMs, k.P95Ms))
            .Should()
            .Equal(("nuget", 80, 80), ("npm", 30, 30));
        stats.Series.Sum(s => s.Calls).Should().Be(6);
        stats.Recent.Should().HaveCount(6).And.BeInDescendingOrder(c => c.At);
        var failed = stats.Recent.First(c => c.Kind == "harness:registry.source");
        (failed.Provider, failed.Query, failed.Result).Should().Be(("nuget", "feed", "error"));
        failed.Error.Should().Contain("the certificate's issuer is not trusted");
        stats
            .Recent.Single(c => c.Kind == "harness:registry.versions")
            .Should()
            .BeEquivalentTo(
                new
                {
                    Provider = "npm",
                    Query = "left-pad",
                    Result = "items",
                    Items = 2,
                }
            );
        stats.Recent.Should().NotContain(c => (c.Query + c.Error).Contains(Secret));

        // one alone answers too; one that does not serve here, is turned off or is unknown does not
        (await api.ProviderStatsAsync(id, "nuget", 7, Token)).Kinds.Should().HaveCount(2);
        await NoneAsync("pub");
        await NoneAsync("nuget,pub");
        await NoneAsync("nobody");
        await NoneAsync("");
        await ConfigureAsync("\n[providers.npm]\nenabled = false\n");
        await NoneAsync("npm");
        await NoneAsync("nuget,npm");

        // the user's own provider in nuget's place shows its calls, not harness's lookups
        await ConfigureAsync("\n[providers.nuget]\ntype = 'harness'\ncommand = 'dotnet'\n");
        var own = await api.ProviderStatsAsync(id, "nuget", 7, Token);
        own.Kinds.Should().ContainSingle().Which.Kind.Should().Be("package.info");
        own.Recent.Should().ContainSingle();
        (await api.ProvidersAsync(id, 30, Token))
            .Providers!.Single(p => p.Name == "nuget")
            .Should()
            .Match<ProviderInfo>(p => p.Type == "harness" && p.Ecosystem == null);

        async Task ConfigureAsync(string text)
        {
            var config = Path.Combine(fixture.Root, ".harness", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            await File.AppendAllTextAsync(config, text, Token);
        }

        async Task NoneAsync(string provider)
        {
            using var answer = await server.Client.GetAsync(root + "/provider-stats?provider=" + provider, Token);
            answer.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound, "'" + provider + "' serves nothing");
        }
    }

    /// <summary>
    /// Machine › Tools reads the newest version of a pinned provider package from the sources of the user's folder,
    /// which the test can only point elsewhere where HOME names it.
    /// </summary>
    [Fact]
    public async Task MachineToolsGiveTheSameReasonAndFixForTheirPackageSource()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows takes the user's folder from the account, not from HOME");
        using var fixture = await SyncFixture.CreateAsync();
        await using var feed = new TlsPackageServer();
        var tools = Path.Combine(fixture.DirectoryRoot, "dnx-on-path");
        Directory.CreateDirectory(tools);
        await File.WriteAllTextAsync(Path.Combine(tools, "dnx"), "", Token);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.DirectoryRoot, "nuget.config"),
            NuGetConfig(feed.Url + "index.json"),
            Token
        );
        await using var server = await UiFixture.StartAsync(
            fixture,
            environment: new Dictionary<string, string>
            {
                ["HARNESS_NUGET_OFFLINE"] = "0",
                ["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["NO_PROXY"] = "127.0.0.1",
            }
        );
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };
        await api.SwitchToolAsync("roslyn-backed-mcp", true, Token);

        var versions = await api.ToolVersionsAsync(Token);

        var problem = versions.Problems.Should().ContainSingle().Subject;
        problem.Source.Should().Be($"feed ({feed.Url}index.json)");
        problem.Kind.Should().Be("tls");
        problem.Reason.Should().Contain("the certificate's issuer is not trusted");
        problem.Fix.Should().Contain("trust store");
    }

    private static string NuGetConfig(string location) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="feed" value="{location}" />
          </packageSources>
          <packageSourceMapping>
            <clear />
            <packageSource key="feed"><package pattern="*" /></packageSource>
          </packageSourceMapping>
        </configuration>
        """;
}
