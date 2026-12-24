using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Instructions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Hooks;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Harness.Integration;

public sealed class ProjectLifecycleTests
{
    [Fact]
    public async Task MinimalMetadataRepositorySupportsInitializationAndMemoryWithoutGitCommands()
    {
        using var fixture = new ProjectFixture();
        var root = Path.Combine(fixture.Root, "metadata-only");
        Directory.CreateDirectory(Path.Combine(root, ".git/refs/heads"));
        Directory.CreateDirectory(Path.Combine(root, ".git/objects"));
        await File.WriteAllTextAsync(
            Path.Combine(root, ".git/HEAD"),
            "ref: refs/heads/main\n",
            TestContext.Current.CancellationToken
        );
        var initialized = await fixture.Lifecycle.InitAsync(
            root,
            cancellationToken: TestContext.Current.CancellationToken
        );
        initialized.Head.Unborn.Should().BeTrue();
        await using var session = new HarnessStateSession(
            initialized.Location,
            fixture.Lifecycle.Registry,
            new("test", "", "test", "test"),
            fixture.GlobalConfig
        );
        var saved = await session.PutMemoryAsync(
            new() { Type = "decision", Content = "Use metadata without external tools" },
            TestContext.Current.CancellationToken
        );
        saved.Status.Should().Be("created");
        var context = await session.ReadContextProjectAsync(TestContext.Current.CancellationToken);
        context.Sources.Branch.Should().Be("main");
    }

    [Fact]
    public async Task ProviderFacadeReadsStalenessAcrossSyncHeadMovementAndBranchSwitch()
    {
        using var fixture = new ProjectFixture();
        var token = TestContext.Current.CancellationToken;
        var root = await fixture.CreateRepositoryAsync("facade-staleness");
        await fixture.GitAsync(
            root,
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "commit",
            "--allow-empty",
            "-m",
            "initial"
        );
        var initialized = await fixture.Lifecycle.InitAsync(root, cancellationToken: token);
        await using var session = new HarnessStateSession(
            initialized.Location,
            fixture.Lifecycle.Registry,
            new("test", "", "test", "test")
        );
        var first = await session.ReadProviderProjectAsync(token);
        first.Stale.Should().Contain("never been synced");
        first.ProjectId.Should().NotBeEmpty();
        using (var database = HarnessDatabase.Open(initialized.Location.DatabasePath, cancellationToken: token))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "INSERT INTO sync_state(worktree_id,branch,head_commit,detached,dirty,dirty_paths,synced_at) SELECT id,$branch,$commit,0,0,0,'2026-10-21T00:00:00Z' FROM worktrees WHERE path=$path";
            command.Parameters.AddWithValue("$branch", first.Branch);
            command.Parameters.AddWithValue("$commit", first.Commit);
            command.Parameters.AddWithValue("$path", initialized.Location.Root);
            await command.ExecuteNonQueryAsync(token);
        }
        (await session.ReadProviderProjectAsync(token)).Stale.Should().BeEmpty();
        await fixture.GitAsync(
            root,
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "commit",
            "--allow-empty",
            "-m",
            "moved"
        );
        var moved = await session.ReadProviderProjectAsync(token);
        moved.Stale.Should().Contain("HEAD moved");
        moved.CrossBranch.Should().BeFalse();
        await fixture.GitAsync(root, "switch", "-c", "other");
        var switched = await session.ReadProviderProjectAsync(token);
        switched.Stale.Should().Contain("branch changed");
        switched.CrossBranch.Should().BeTrue();
    }

    [Fact]
    public async Task DryRunAndInspectionNeverInitializeOrModifyState()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("spaces žluťoučký 🧪");
        var plan = await fixture.Lifecycle.InitAsync(root, dryRun: true, TestContext.Current.CancellationToken);
        plan.Registration.Should().BeNull();
        plan.Actions.Should()
            .Contain(action => action.Verb == "create" && action.Path.EndsWith("harness.db", StringComparison.Ordinal));
        var inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspection.Head!.Unborn.Should().BeTrue();
        inspection.Project.Should().BeNull();
        Directory.Exists(Path.Combine(root, ".harness")).Should().BeFalse();
        Directory.Exists(fixture.GlobalDirectory).Should().BeFalse();

        var initialized = await fixture.Lifecycle.InitAsync(
            root,
            cancellationToken: TestContext.Current.CancellationToken
        );
        initialized.Registration!.Project.Id.Should().MatchRegex("^prj_[a-f0-9]{32}$");
        var before = fixture.Snapshot();
        inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        _ = inspection.Checks("test");
        inspection.Project!.Id.Should().Be(initialized.Registration.Project.Id);
        inspection.SchemaVersion.Should().Be(30);
        fixture.Snapshot().Should().Equal(before);

        var config = Path.Combine(root, ".harness", "config.toml");
        await File.AppendAllTextAsync(config, "\n# keep this comment\n", TestContext.Current.CancellationToken);
        var content = await File.ReadAllBytesAsync(config, TestContext.Current.CancellationToken);
        var again = await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken);
        again.Registration!.Project.Id.Should().Be(initialized.Registration.Project.Id);
        again.Registration.Worktree.Id.Should().Be(initialized.Registration.Worktree.Id);
        again.Registration.Created.Should().BeFalse();
        (await File.ReadAllBytesAsync(config, TestContext.Current.CancellationToken)).Should().Equal(content);
    }

    [Fact]
    public async Task LinkedWorktreesShareStateKeepIdsOnMoveAndHandleDetachedAndDeletedTrees()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("main");
        await fixture.GitAsync(
            root,
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "commit",
            "--allow-empty",
            "-m",
            "initial"
        );
        var main = await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken);
        var linked = Path.Combine(fixture.Root, "linked Ω space");
        await fixture.GitAsync(root, "worktree", "add", "-b", "feature", linked);
        Directory.CreateDirectory(Path.Combine(linked, ".harness"));
        await File.WriteAllTextAsync(
            ConfigurationPaths.ProjectPath(linked),
            "[log]\nlevel = 'debug'\n",
            TestContext.Current.CancellationToken
        );
        var child = await fixture.Lifecycle.InitAsync(linked, cancellationToken: TestContext.Current.CancellationToken);
        child.Location.StateRoot.Should().Be(main.Location.Root);
        child.Location.Configuration.Value.Log.Level.Should().Be("debug");
        child.Registration!.Project.Id.Should().Be(main.Registration!.Project.Id);
        child.Registration.Worktree.Id.Should().NotBe(main.Registration.Worktree.Id);
        child.Location.DatabasePath.Should().Be(main.Location.DatabasePath);
        File.Exists(Path.Combine(linked, ".harness", "harness.db")).Should().BeFalse();

        var moved = Path.Combine(fixture.Root, "moved linked");
        await fixture.GitAsync(root, "worktree", "move", linked, moved);
        await fixture.GitAsync(moved, "checkout", "--detach");
        var detached = await fixture.Lifecycle.InitAsync(
            moved,
            cancellationToken: TestContext.Current.CancellationToken
        );
        detached.Head.Detached.Should().BeTrue();
        detached.Head.Branch.Should().BeEmpty();
        detached.Registration!.Worktree.Id.Should().Be(child.Registration.Worktree.Id);

        await fixture.GitAsync(root, "worktree", "remove", "--force", moved);
        var before = fixture.Snapshot();
        var inspected = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspected.Worktrees.Count.Should().Be(2); // inspection never prunes persisted state
        fixture.Snapshot().Should().Equal(before);
        var gone = await fixture.Lifecycle.InspectAsync(moved, TestContext.Current.CancellationToken);
        gone.GitError.Should().NotBeNull();
    }

    [Fact]
    public async Task EverySpellingOfARepositoryPathIsOneRepositoryAndOneWorktreeOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows paths ignore case");
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ProjectFixture();
        var created = await fixture.CreateRepositoryAsync("Mixed Case");

        // VS Code opens c:\..., a terminal C:\... (TASK-0117): both are the on-disk spelling.
        var exact = await GitRepository.DiscoverAsync(created, token);
        char.IsAsciiLetterUpper(exact.Root[0]).Should().BeTrue();
        Path.GetFileName(exact.Root).Should().Be("Mixed Case");
        exact.Root.Should().NotContain("~", "short names are expanded");
        (await GitRepository.DiscoverAsync(Lower(created), token)).Should().Be(exact);
        (await GitRepository.DiscoverAsync(created.ToUpperInvariant(), token)).Should().Be(exact);
        // GitHub's runners have TEMP under C:\Users\RUNNER~1: an 8.3 name is one more spelling.
        if (ShortPath(created) is { } shortName && shortName.Contains('~', StringComparison.Ordinal))
        {
            (await GitRepository.DiscoverAsync(Lower(shortName), token)).Should().Be(exact);
        }

        var first = await fixture.Lifecycle.InitAsync(Lower(created), cancellationToken: token);
        var second = await fixture.Lifecycle.InitAsync(created.ToUpperInvariant(), cancellationToken: token);
        second.Registration!.Worktree.Id.Should().Be(first.Registration!.Worktree.Id);
        second.Registration.Moved.Should().BeFalse();
        second.Registration.Copied.Should().BeFalse();

        // A database an earlier harness split: an older row under the lower-case spelling, with synced files.
        using (var database = HarnessDatabase.Open(second.Location.DatabasePath, cancellationToken: token))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO worktrees(id, project_id, git_dir, path, linked, branch, head_commit, detached, first_seen_at, last_seen_at)
                SELECT 'wt_older', project_id, lower(git_dir), lower(path), linked, branch, head_commit, detached, '2000-01-01T00:00:00Z', '2000-01-01T00:00:00Z' FROM worktrees;
                INSERT INTO files(worktree_id, path, hash, size, mtime_ns, updated_at) SELECT id, 'a.txt', 'h', 1, 1, '2000-01-01T00:00:00Z' FROM worktrees;
                """;
            await command.ExecuteNonQueryAsync(token);
            ProjectStore.Worktrees(database).Should().HaveCount(2);
        }

        var healed = await fixture.Lifecycle.InitAsync(created, cancellationToken: token);
        healed.Registration!.Worktree.Id.Should().Be("wt_older", "the oldest row is kept");
        using (var database = HarnessDatabase.Open(healed.Location.DatabasePath, cancellationToken: token))
        {
            var worktree = ProjectStore.Worktrees(database).Should().ContainSingle().Which;
            worktree.Id.Should().Be("wt_older");
            worktree.GitDir.Should().Be(exact.GitDir, "the kept row takes the on-disk spelling");
            worktree.Path.Should().Be(exact.Root);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(worktree_id) FROM files";
            (await command.ExecuteScalarAsync(token)).Should().Be("wt_older");
        }

        (await fixture.Lifecycle.InspectAsync(Lower(created), token)).Worktrees.Should().ContainSingle();
    }

    /// <summary>The path in lower case, as VS Code spells the drive (c:\).</summary>
    private static string Lower(string path) => string.Concat(path.Select(char.ToLowerInvariant));

    /// <summary>The 8.3 spelling of an existing path, or null where the volume keeps no short names.</summary>
    private static string? ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return length is 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }

    [SuppressMessage(
        "Interoperability",
        "SYSLIB1054:Use LibraryImportAttribute instead of DllImportAttribute to generate P/Invoke marshalling code at compile time",
        Justification = "Test-only Windows call; the repository disallows unsafe code."
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(string longPath, [Out] char[] shortPath, uint size);

    [Fact]
    public async Task InvalidConfigurationBlocksInitBeforeWritesAndInspectionReportsIt()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("invalid");
        Directory.CreateDirectory(fixture.GlobalDirectory);
        await File.WriteAllTextAsync(
            fixture.GlobalConfig,
            "[storage]\nmisspelled = 1",
            TestContext.Current.CancellationToken
        );
        await FluentActions
            .Awaiting(() => fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken))
            .Should()
            .ThrowExactlyAsync<InvalidDataException>();
        Directory.Exists(Path.Combine(root, ".harness")).Should().BeFalse();
        var inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspection.ConfigurationError.Should().NotBeNull();
        inspection.Checks("test").Should().Contain(check => check.Name == "config" && check.Level == "fail");
    }

    [Fact]
    public async Task ARemovedPackStillInUseFailsOnlyItsOwnCheckAndInitStillRuns()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("removed");
        Directory.CreateDirectory(fixture.GlobalDirectory);
        await File.WriteAllTextAsync(
            fixture.GlobalConfig,
            "[providers.graphify-csharp]\ncommand = \"harness-graphify\"\n",
            TestContext.Current.CancellationToken
        );
        await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken);
        var inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspection.ConfigurationError.Should().BeNull();
        var checks = inspection.Checks("test");
        checks.Should().Contain(check => check.Name == "config" && check.Level == "ok");
        var removed = checks.Should().ContainSingle(check => check.Name == "graphify-csharp").Subject;
        removed.Level.Should().Be("fail");
        removed.Detail.Should().Be("the graphify-csharp pack was removed");
        removed.Fix.Should().Contain("roslyn-backed-mcp");
    }

    [Fact]
    public async Task InspectionDoesNotMigrateAnOldDatabaseOrWriteRegistry()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("old");
        var path = Path.Combine(root, ".harness", "harness.db");
        using (
            var database = HarnessDatabase.Open(
                path,
                new StorageOptions(),
                MigrationCatalog.All.Take(1).ToArray(),
                TestContext.Current.CancellationToken
            )
        )
        {
            database.SchemaVersion().Should().Be(1);
        }

        var before = fixture.Snapshot();
        var inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspection.SchemaVersion.Should().Be(1);
        inspection.Project.Should().BeNull();
        inspection.Checks("test").Should().Contain(check => check.Name == "database" && check.Level == "warn");
        fixture.Snapshot().Should().Equal(before);
        Directory.Exists(fixture.GlobalDirectory).Should().BeFalse();
    }

    [Fact]
    public async Task NonGitLocationWorksForReadersButInitRefusesIt()
    {
        using var fixture = new ProjectFixture();
        await FluentActions
            .Awaiting(() =>
                fixture.Lifecycle.InitAsync(fixture.Root, cancellationToken: TestContext.Current.CancellationToken)
            )
            .Should()
            .ThrowExactlyAsync<NotRepositoryException>();
        var location = await fixture.Lifecycle.LocateAsync(
            fixture.Root,
            allowNonGit: true,
            TestContext.Current.CancellationToken
        );
        location.Repository.Should().BeNull();
        var inspection = await fixture.Lifecycle.InspectAsync(fixture.Root, TestContext.Current.CancellationToken);
        inspection.GitError.Should().NotBeNull();
        inspection.Checks("test").Should().Contain(check => check.Name == "git" && check.Level == "fail");
        Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task MovingKeepsProjectIdAndCopyingForksItWithoutLosingKnowledge()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("original");
        var initialized = await fixture.Lifecycle.InitAsync(
            root,
            cancellationToken: TestContext.Current.CancellationToken
        );
        using (
            var database = HarnessDatabase.Open(
                initialized.Location.DatabasePath,
                cancellationToken: TestContext.Current.CancellationToken
            )
        )
        {
            database.PutDiagnostic("keep", "knowledge");
        }

        var moved = Path.Combine(fixture.Root, "moved");
        Directory.Move(root, moved);
        var relocated = await fixture.Lifecycle.InitAsync(
            moved,
            cancellationToken: TestContext.Current.CancellationToken
        );
        relocated.Registration!.Moved.Should().BeTrue();
        relocated.Registration.Project.Id.Should().Be(initialized.Registration!.Project.Id);
        var copy = Path.Combine(fixture.Root, "copy");
        CopyDirectory(moved, copy);
        var forked = await fixture.Lifecycle.InitAsync(copy, cancellationToken: TestContext.Current.CancellationToken);
        forked.Registration!.Copied.Should().BeTrue();
        forked.Registration.Project.Id.Should().NotBe(relocated.Registration.Project.Id);
        forked.Registration.Project.CopiedFrom.Should().Be(relocated.Registration.Project.Id);
        using var copiedDatabase = HarnessDatabase.OpenReadOnly(forked.Location.DatabasePath);
        copiedDatabase.GetDiagnostic("keep").Should().Be("knowledge");
        ProjectStore.Worktrees(copiedDatabase).Should().ContainSingle();
    }

    [Fact]
    public async Task ConcurrentCliInitializationsDoNotLoseRegistryEntriesAndDoctorAllHandlesMissingRoots()
    {
        using var fixture = new ProjectFixture();
        var roots = new List<string>();
        for (var index = 0; index < 5; index++)
        {
            roots.Add(await fixture.CreateRepositoryAsync("concurrent-" + index));
        }

        var runs = await Task.WhenAll(roots.Select(root => fixture.CliAsync("init", "--project", root)));
        runs.Should().AllSatisfy(run => run.Code.Should().Be(0));
        fixture.Lifecycle.Registry.Load()["projects"]!.AsArray().Count.Should().Be(5);
        var data = await File.ReadAllTextAsync(
            Path.Combine(fixture.GlobalDirectory, "projects.json"),
            TestContext.Current.CancellationToken
        );
        data.Should().Contain("last_init");
        Directory.Move(roots[0], roots[0] + "-gone");
        var before = fixture.Snapshot();
        var doctor = await fixture.CliAsync("doctor", "--all", "--json");
        doctor.Code.Should().Be(1);
        using var json = JsonDocument.Parse(doctor.Output);
        json.RootElement.GetProperty("projects").GetArrayLength().Should().Be(5);
        json.RootElement.GetProperty("projects")
            .EnumerateArray()
            .Count(item => !item.GetProperty("healthy").GetBoolean())
            .Should()
            .Be(1);
        fixture.Snapshot().Should().Equal(before);
    }

    [Fact]
    public async Task CliStatusDoctorAndInitUseIsolatedConfigurationOverride()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("cli Ω");
        var dry = await fixture.CliAsync("init", "-project", root, "-dry-run");
        dry.Code.Should().Be(0);
        dry.Output.Should().Contain("Dry run: nothing was changed.");
        Directory.Exists(fixture.GlobalDirectory).Should().BeFalse();
        var status = await fixture.CliAsync("status", "--project", root, "--json");
        status.Code.Should().Be(0);
        using var json = JsonDocument.Parse(status.Output);
        json.RootElement.GetProperty("project").ValueKind.Should().Be(JsonValueKind.Null);
        json.RootElement.GetProperty("worktrees").ValueKind.Should().Be(JsonValueKind.Null);
        json.RootElement.GetProperty("database").GetProperty("exists").GetBoolean().Should().BeFalse();
        (await fixture.CliAsync("doctor", "--project", root, "--json")).Code.Should().Be(0);
        Directory.Exists(Path.Combine(root, ".harness")).Should().BeFalse();
        (await fixture.CliAsync("init", "--project", root)).Code.Should().Be(0);
        var before = fixture.Snapshot();
        (await fixture.CliAsync("doctor", "--project", root, "--json")).Code.Should().Be(0);
        (await fixture.CliAsync("status", "--project", root, "--json")).Code.Should().Be(0);
        fixture.Snapshot().Should().Equal(before);
    }

    [Fact]
    public async Task InitDropsTheRetiredNuGetPacksTableAndMigrateReportsOneWithSettingsOfTheUsers()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("nuget");
        Directory.CreateDirectory(fixture.GlobalDirectory);
        // the global config's table turns package_api off: the user's choice, kept and reported
        const string Global = """
            [providers.nuget]
            enabled = false
            command = "dnx"
            args = ["DimonSmart.NugetMcpServer@1.1.10", "--yes", "--source", "https://api.nuget.org/v3/index.json"]
            """;
        await File.WriteAllTextAsync(fixture.GlobalConfig, Global, token);
        // the project's only set up the pack (as 'harness doctor --fix nuget-config' wrote it): init deletes it
        var config = ConfigurationPaths.ProjectPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.WriteAllTextAsync(
            config,
            "# ours\n[log]\nlevel = \"debug\"  # for now\n\n[providers.nuget]\ncommand = \"dnx\"\n"
                + "args = [\"DimonSmart.NugetMcpServer@1.1.10\", \"--yes\", \"--source\", "
                + "\"https://api.nuget.org/v3/index.json\"]\ndir = \"project\"\ntimeout_ms = 90000\n",
            token
        );
        ConfigurationLoader
            .LoadFiles(fixture.GlobalConfig, config)
            .Value.Providers["nuget"]
            .Should()
            .Match<Harness.Core.Providers.ProviderConfiguration>(p => p.Type == "builtin" && p.Command.Length == 0);

        var init = await fixture.CliAsync("init", "--project", root);
        init.Code.Should().Be(0, init.Output + init.Error);
        var written = await File.ReadAllTextAsync(config, token);
        written.Should().StartWith("# ours\n[log]\nlevel = \"debug\"  # for now\n").And.NotContain("DimonSmart");
        written.Should().NotContain("\ndir = \"project\"").And.NotContain("timeout_ms = 90000");

        var doctor = await fixture.CliAsync("doctor", "--project", root, "--json");
        doctor.Code.Should().Be(0, doctor.Output + doctor.Error);
        doctor.Output.Should().NotContain("nuget-config");
        (await fixture.CliAsync("doctor", "--fix", "nuget-config", "--project", root)).Code.Should().Be(2);

        var migrate = await fixture.CliAsync("migrate", "--providers", "--dry-run", "--json");
        migrate.Code.Should().Be(0, migrate.Output + migrate.Error);
        using (var json = JsonDocument.Parse(migrate.Output))
        {
            var kept = json
                .RootElement.GetProperty("machine")
                .GetProperty("items")
                .EnumerateArray()
                .Single(item => item.GetProperty("state").GetString() == "kept");
            kept.GetProperty("detail")
                .GetString()
                .Should()
                .Contain("[providers.nuget] sets command, args")
                .And.Contain("removed nuget pack");
        }

        (await File.ReadAllTextAsync(fixture.GlobalConfig, token))
            .ReplaceLineEndings("\n")
            .Should()
            .Contain(
                "[providers.nuget]\nenabled = false\ncommand = \"dnx\"\nargs = [\"DimonSmart.NugetMcpServer@1.1.10\"",
                "a table with the user's settings is reported, not deleted"
            );
    }

    [Fact]
    public async Task DoctorChecksTheRoslynSettingsAndItsFixWritesTheProposedValuesOnce()
    {
        using var fixture = new ProjectFixture();
        var token = TestContext.Current.CancellationToken;
        var root = await fixture.CreateRepositoryAsync("roslyn");
        Directory.CreateDirectory(fixture.GlobalDirectory);
        await File.WriteAllTextAsync(fixture.GlobalConfig, "[providers.roslyn-backed-mcp]\n", token);
        var config = ConfigurationPaths.ProjectPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        const string Before =
            "# ours\n[providers.roslyn-backed-mcp]  # the project's own\nenv = { ROSLYNMCP_MAX_WORKSPACES = \"0\" }\n";
        await File.WriteAllTextAsync(config, Before, token);
        // The configuration was written well before the failure: a file system's timestamp can run ahead of the
        // clock the failure is recorded by (macOS), and a failure from before the last change does not count.
        foreach (var written in new[] { fixture.GlobalConfig, config })
        {
            File.SetLastWriteTimeUtc(written, DateTime.UtcNow.AddMinutes(-1));
        }

        // a load the server cut off at its request timeout, as the provider recorded it: under the root harness
        // locates through Git, which resolves links (macOS's /var is /private/var)
        var located = (await fixture.Lifecycle.LocateAsync(root, cancellationToken: token)).Root;
        new Harness.Core.Providers.ProviderObservations(
            Harness.Core.Providers.ProviderObservations.DirectoryFor(fixture.GlobalConfig)
        ).Record(
            "roslyn-backed-mcp",
            located,
            new(
                DateTimeOffset.UtcNow,
                "workspace_load",
                300_100,
                false,
                false,
                "The Request timer expired after 300,1s. Increase ROSLYNMCP_REQUEST_TIMEOUT_SECONDS if this operation needs more time."
            )
        );

        var doctor = await fixture.CliAsync("doctor", "--project", root, "--json");
        doctor.Code.Should().Be(0, doctor.Output + doctor.Error);
        using (var json = JsonDocument.Parse(doctor.Output))
        {
            var check = json
                .RootElement.GetProperty("checks")
                .EnumerateArray()
                .Single(c => c.GetProperty("name").GetString() == "roslyn-config");
            check.GetProperty("level").GetString().Should().Be("warn");
            check
                .GetProperty("detail")
                .GetString()
                .Should()
                .Contain("ROSLYNMCP_MAX_WORKSPACES is 0")
                .And.Contain("1 call(s) failed at ROSLYNMCP_REQUEST_TIMEOUT_SECONDS (300 s)");
            check.GetProperty("fix").GetString().Should().StartWith("harness doctor --fix roslyn-config");
        }

        var dry = await fixture.CliAsync("doctor", "--fix", "roslyn-config", "--project", root, "--dry-run");
        dry.Code.Should().Be(0, dry.Output + dry.Error);
        dry.Output.Should()
            .Contain($"Would set in [providers.roslyn-backed-mcp] of {ConfigurationPaths.ProjectPath(located)}:")
            .And.Contain("ROSLYNMCP_MAX_WORKSPACES: 0 to 16")
            .And.Contain("ROSLYNMCP_REQUEST_TIMEOUT_SECONDS: 300 to 600")
            .And.Contain("timeout_ms: 300000 to 600000")
            .And.Contain("Dry run: nothing was changed.");
        (await File.ReadAllTextAsync(config, token)).Should().Be(Before);

        // the project's table is the one the provider came from; the global one is left alone
        var fix = await fixture.CliAsync("doctor", "--fix", "roslyn-config", "--project", root, "--json");
        fix.Code.Should().Be(0, fix.Output + fix.Error);
        using (var json = JsonDocument.Parse(fix.Output))
        {
            json.RootElement.GetProperty("changes")
                .EnumerateArray()
                .Select(c =>
                    (
                        c.GetProperty("key").GetString(),
                        c.GetProperty("from").GetString(),
                        c.GetProperty("to").GetString()
                    )
                )
                .Should()
                .Equal(
                    ("ROSLYNMCP_MAX_WORKSPACES", "0", "16"),
                    ("ROSLYNMCP_REQUEST_TIMEOUT_SECONDS", "300", "600"),
                    ("timeout_ms", "300000", "600000")
                );
        }

        (await File.ReadAllTextAsync(config, token))
            .Should()
            .Be(
                "# ours\n[providers.roslyn-backed-mcp]  # the project's own\n"
                    + "env = { ROSLYNMCP_MAX_WORKSPACES = \"16\", ROSLYNMCP_REQUEST_TIMEOUT_SECONDS = \"600\" }\n"
                    + "timeout_ms = 600000\n"
            );
        (await File.ReadAllTextAsync(fixture.GlobalConfig, token)).Should().Be("[providers.roslyn-backed-mcp]\n");
        var env = ConfigurationLoader.LoadFiles(fixture.GlobalConfig, config).Value.Providers["roslyn-backed-mcp"].Env;
        env.Should()
            .Contain("ROSLYNMCP_SANCTIONED_ROOTS", "{root}")
            .And.Contain("ROSLYNMCP_REQUEST_TIMEOUT_SECONDS", "600");

        // the recorded failure is past the new limit's reach now; nothing is left to propose
        var again = await fixture.CliAsync("doctor", "--fix", "roslyn-config", "--project", root);
        again.Code.Should().Be(0, again.Output + again.Error);
        again.Output.Should().Contain("roslyn-config: nothing to fix");
    }

    [Fact]
    public async Task DoctorWarnsWhileCodebaseMemoryAutoIndexIsOffAndItsFixTurnsItOnOnce()
    {
        using var fixture = new ProjectFixture();
        var token = TestContext.Current.CancellationToken;
        var root = await fixture.CreateRepositoryAsync("auto-index");
        Directory.CreateDirectory(fixture.GlobalDirectory);
        var fake = new FakeCodebaseMemory(Path.Combine(fixture.Root, "fake"), "false");
        await File.WriteAllTextAsync(fixture.GlobalConfig, fake.Table, token);

        async Task<JsonElement?> CheckAsync()
        {
            var doctor = await fixture.CliAsync("doctor", "--project", root, "--json");
            doctor.Code.Should().Be(0, doctor.Output + doctor.Error);
            using var json = JsonDocument.Parse(doctor.Output);
            return json
                .RootElement.GetProperty("checks")
                .EnumerateArray()
                .Where(c => c.GetProperty("name").GetString() == "codebase-memory-index")
                .Select(c => (JsonElement?)c.Clone())
                .SingleOrDefault();
        }

        var off = await CheckAsync();
        off!.Value.GetProperty("level").GetString().Should().Be("warn");
        await DoctorAgreesWithTheRuntimeCheckAsync(fixture, root, fake.Command);
        off.Value.GetProperty("detail").GetString().Should().Contain("auto_index is false");
        off.Value.GetProperty("fix").GetString().Should().StartWith("harness doctor --fix codebase-memory-index");

        var dry = await fixture.CliAsync("doctor", "--fix", "codebase-memory-index", "--project", root, "--dry-run");
        dry.Code.Should().Be(0, dry.Output + dry.Error);
        dry.Output.Should().Contain("Would run:").And.Contain("config set auto_index true").And.Contain("Dry run");
        fake.Sets.Should().Be(0);

        var fix = await fixture.CliAsync("doctor", "--fix", "codebase-memory-index", "--project", root);
        fix.Code.Should().Be(0, fix.Output + fix.Error);
        fix.Output.Should().Contain("Ran:");
        fake.AutoIndex.Should().Be("true");
        fake.Sets.Should().Be(1);

        var on = await CheckAsync();
        on!.Value.GetProperty("level").GetString().Should().Be("ok");

        var again = await fixture.CliAsync("doctor", "--fix", "codebase-memory-index", "--project", root);
        again.Code.Should().Be(0, again.Output + again.Error);
        again.Output.Should().Contain("nothing to fix");
        fake.Sets.Should().Be(1, "a setting that is on is not set again");
    }

    /// <summary>
    /// Doctor's codebase-memory-runtime check (TASK-0282) is the one this machine's groups, ACLs and environment give:
    /// a warning with the explanation and the steps next to Codex's sandbox without CBM_RUNTIME_DIR, absent elsewhere.
    /// </summary>
    private static async Task DoctorAgreesWithTheRuntimeCheckAsync(ProjectFixture fixture, string root, string command)
    {
        var expected = CodebaseMemoryRuntimeCheck.Check(
            new Dictionary<string, Harness.Core.Providers.ProviderConfiguration>(StringComparer.Ordinal)
            {
                ["codebase-memory"] = new() { Type = "mcp", Command = command },
            },
            RuntimeSecurity.Current,
            root
        );
        var doctor = await fixture.CliAsync("doctor", "--project", root, "--json");
        using var json = JsonDocument.Parse(doctor.Output);
        var check = json
            .RootElement.GetProperty("checks")
            .EnumerateArray()
            .Where(c => c.GetProperty("name").GetString() == CodebaseMemoryRuntime.Name)
            .Select(c => (JsonElement?)c.Clone())
            .SingleOrDefault();
        if (expected is null)
        {
            check.Should().BeNull("off Windows or without Codex's sandbox the check is skipped");
            return;
        }

        check!.Value.GetProperty("level").GetString().Should().Be(expected.Level);
        check.Value.GetProperty("detail").GetString().Should().Be(expected.Detail);
        if (expected.Level is "warn")
        {
            check.Value.GetProperty("fix").GetString().Should().Be(CodebaseMemoryRuntime.Steps);
        }
    }

    [Fact]
    public async Task DoctorSkipsTheCodebaseMemoryAutoIndexCheckWithoutTheProviderOrItsExecutable()
    {
        using var fixture = new ProjectFixture();
        var token = TestContext.Current.CancellationToken;
        var root = await fixture.CreateRepositoryAsync("auto-index-skipped");
        Directory.CreateDirectory(fixture.GlobalDirectory);

        async Task<bool> HasCheckAsync()
        {
            var doctor = await fixture.CliAsync("doctor", "--project", root, "--json");
            doctor.Code.Should().Be(0, doctor.Output + doctor.Error);
            using var json = JsonDocument.Parse(doctor.Output);
            return json
                .RootElement.GetProperty("checks")
                .EnumerateArray()
                .Any(c => c.GetProperty("name").GetString() == "codebase-memory-index");
        }

        (await HasCheckAsync()).Should().BeFalse("no codebase-memory provider is configured");
        var missing = Path.Combine(fixture.Root, "missing", "codebase-memory-mcp");
        await File.WriteAllTextAsync(
            fixture.GlobalConfig,
            $"[providers.codebase-memory]\ncommand = '{missing}'\n",
            token
        );
        (await HasCheckAsync()).Should().BeFalse("its executable is missing: skipped, not failed");
        var fix = await fixture.CliAsync("doctor", "--fix", "codebase-memory-index", "--project", root);
        fix.Code.Should().Be(1, "the setting cannot be read");
        fix.Output.Should().Contain("cannot read auto_index");
    }

    [Fact]
    public async Task InspectionReadsCommittedLiveWalAndDoesNotChangeDatabaseRows()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("live-wal");
        var initialized = await fixture.Lifecycle.InitAsync(
            root,
            cancellationToken: TestContext.Current.CancellationToken
        );
        using var writer = HarnessDatabase.Open(
            initialized.Location.DatabasePath,
            cancellationToken: TestContext.Current.CancellationToken
        );
        using var heldConnection = writer.OpenConnection();
        writer.PutDiagnostic("live", "visible");
        var wal = new FileInfo(initialized.Location.DatabasePath + "-wal");
        var before = (wal.Length, wal.LastWriteTimeUtc);
        var inspection = await fixture.Lifecycle.InspectAsync(root, TestContext.Current.CancellationToken);
        inspection.Project!.Id.Should().Be(initialized.Registration!.Project.Id);
        inspection.SchemaVersion.Should().Be(30);
        wal.Refresh();
        ((wal.Length, wal.LastWriteTimeUtc)).Should().Be(before);
        using var readOnly = HarnessDatabase.OpenReadOnly(initialized.Location.DatabasePath);
        readOnly.GetDiagnostic("live").Should().Be("visible");
        writer.GetDiagnostic("live").Should().Be("visible");
    }

    [Fact]
    public async Task RegistryPreservesUserMetadataRejectsCorruptionAndReleasesLock()
    {
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("registry");
        var initialized = await fixture.Lifecycle.InitAsync(
            root,
            cancellationToken: TestContext.Current.CancellationToken
        );
        var path = Path.Combine(fixture.GlobalDirectory, "projects.json");
        var registry = fixture.Lifecycle.Registry.Load();
        registry["future"] = "keep";
        registry["projects"]![0]!["name"] = "chosen-name";
        registry["projects"]![0]!["last_sync"] = "2026-01-01T00:00:00Z";
        await File.WriteAllTextAsync(path, registry.ToJsonString(), TestContext.Current.CancellationToken);
        await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken);
        registry = fixture.Lifecycle.Registry.Load();
        registry["future"]!.GetValue<string>().Should().Be("keep");
        registry["projects"]![0]!["name"]!.GetValue<string>().Should().Be("chosen-name");
        registry["projects"]![0]!["last_sync"]!.GetValue<string>().Should().Be("2026-01-01T00:00:00Z");
        await File.WriteAllTextAsync(path, "malformed", TestContext.Current.CancellationToken);
        await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken); // registry is best effort
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).Should().Be("malformed");
        await File.WriteAllTextAsync(
            path,
            """{"version":1,"projects":["wrong shape"]}""",
            TestContext.Current.CancellationToken
        );
        FluentActions.Invoking(() => fixture.Lifecycle.Registry.Load()).Should().ThrowExactly<InvalidDataException>();
        await fixture.Lifecycle.InitAsync(root, cancellationToken: TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).Should().Contain("wrong shape");
        using var lease = new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await FluentActions
            .Awaiting(() =>
                fixture.Lifecycle.Registry.NoteInitAsync(
                    initialized.Registration!.Project,
                    [],
                    "test",
                    cancellation.Token
                )
            )
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    [Fact]
    public async Task MigrateBringsEveryProjectUpToDateRefreshesOnlyWhatIsInstalledAndSyncsInParallel()
    {
        using var fixture = new ProjectFixture { IsolatedHome = true };
        var token = TestContext.Current.CancellationToken;
        var installed = await OldProjectAsync(fixture, "installed");
        var bare = await OldProjectAsync(fixture, "bare");
        var broken = await OldProjectAsync(fixture, "broken");
        var gone = await OldProjectAsync(fixture, "gone");
        Directory.Move(gone, gone + "-moved");
        // an outdated guidance block and an outdated Git hook in one project, nothing in the other
        await File.WriteAllTextAsync(
            Path.Combine(installed, "AGENTS.md"),
            "# Notes\n\n" + AgentGuidance.BeginMarker + "\nold guidance\n" + AgentGuidance.EndMarker + "\n",
            token
        );
        var hook = Path.Combine(installed, ".git", "hooks", "post-commit");
        await File.WriteAllTextAsync(
            hook,
            "#!/bin/sh\n" + GitHooks.Section.Begin + "\nold\n" + GitHooks.Section.End + "\n",
            token
        );
        // a project whose config cannot be read fails on its own
        await File.WriteAllTextAsync(Path.Combine(broken, ".harness", "config.toml"), "[[[ not toml", token);
        // the user's knowledge database, and a user-scope MCP entry whose executable is gone
        var knowledge = Path.Combine(fixture.GlobalDirectory, "knowledge", "user.db");
        HarnessDatabase.Open(knowledge, new StorageOptions(), MigrationCatalog.All.Take(23).ToArray(), token).Dispose();
        Directory.CreateDirectory(fixture.ClaudeDirectory);
        var claude = Path.Combine(fixture.ClaudeDirectory, ".claude.json");
        await File.WriteAllTextAsync(
            claude,
            """{"mcpServers":{"harness":{"type":"stdio","command":"/gone/harness","args":["mcp"]}}}""",
            token
        );

        var run = await fixture.CliAsync("migrate", "--json", "--jobs", "2");
        run.Code.Should().Be(1, run.Error);
        using var json = JsonDocument.Parse(run.Output);
        var result = json.RootElement;
        result.GetProperty("peak_jobs").GetInt32().Should().BeInRange(1, 2);
        var projects = result
            .GetProperty("projects")
            .EnumerateArray()
            .ToDictionary(p => p.GetProperty("root").GetString()!, p => p, GitRepository.PathComparer);
        projects[installed].GetProperty("status").GetString().Should().Be("ok");
        projects[bare].GetProperty("status").GetString().Should().Be("ok");
        projects[broken].GetProperty("status").GetString().Should().Be("failed");
        projects[gone].GetProperty("status").GetString().Should().Be("skipped");
        projects[installed].GetProperty("schema_from").GetInt32().Should().Be(23);
        projects[installed].GetProperty("schema_to").GetInt32().Should().Be(HarnessDatabase.LatestSchemaVersion);
        States(projects[installed])
            .Should()
            .Contain(["database:migrated", "guidance:refreshed", "hook:refreshed", "sync:synced"]);
        States(projects[bare])
            .Should()
            .Contain(["database:migrated", "sync:synced"])
            .And.NotContain(state =>
                state.StartsWith("guidance", StringComparison.Ordinal)
                || state.StartsWith("hook", StringComparison.Ordinal)
                || state.StartsWith("mcp", StringComparison.Ordinal)
            );
        States(result.GetProperty("machine")).Should().Contain(["knowledge:migrated", "mcp:refreshed"]);

        foreach (var root in new[] { installed, bare })
        {
            var database = Path.Combine(root, ".harness", "harness.db");
            using (var opened = HarnessDatabase.OpenReadOnly(database))
            {
                opened.SchemaVersion().Should().Be(HarnessDatabase.LatestSchemaVersion);
            }

            DatabaseBackups.List(database).Should().ContainSingle();
        }

        using (var opened = HarnessDatabase.OpenReadOnly(knowledge))
        {
            opened.SchemaVersion().Should().Be(HarnessDatabase.LatestSchemaVersion);
        }

        (await File.ReadAllTextAsync(Path.Combine(installed, "AGENTS.md"), token))
            .Should()
            .StartWith("# Notes")
            .And.NotContain("old guidance")
            .And.Contain("## Harness")
            .And.Contain("still `ready` or in the `backlog` with `task_edit`");
        (await File.ReadAllTextAsync(hook, token)).Should().Contain(" sync >/dev/null");
        File.Exists(Path.Combine(bare, "AGENTS.md")).Should().BeFalse();
        File.Exists(Path.Combine(bare, ".git", "hooks", "post-commit")).Should().BeFalse();
        File.Exists(Path.Combine(bare, ".mcp.json")).Should().BeFalse();
        File.Exists(Path.Combine(fixture.ClaudeDirectory, "settings.json")).Should().BeFalse();
        (await File.ReadAllTextAsync(claude, token)).Should().NotContain("/gone/harness");
        // the missing project stays registered
        fixture.Lifecycle.Registry.Load()["projects"]!
            .AsArray()
            .Count.Should()
            .Be(4);

        // again: nothing left to change apart from the syncs it runs (the databases, the registry's sync note)
        var before = fixture.Snapshot().Where(Unsynced).ToArray();
        var again = await fixture.CliAsync("migrate", "--json");
        again.Code.Should().Be(1, again.Error);
        using var second = JsonDocument.Parse(again.Output);
        foreach (var project in second.RootElement.GetProperty("projects").EnumerateArray())
        {
            var root = project.GetProperty("root").GetString()!;
            if (GitRepository.PathEquals(root, installed) || GitRepository.PathEquals(root, bare))
            {
                States(project)
                    .Should()
                    .OnlyContain(state =>
                        state.EndsWith(":up_to_date", StringComparison.Ordinal) || state == "sync:synced"
                    );
            }
        }

        States(second.RootElement.GetProperty("machine"))
            .Should()
            .OnlyContain(state => state.EndsWith(":up_to_date", StringComparison.Ordinal));
        fixture.Snapshot().Where(Unsynced).Should().Equal(before);
        var text = await fixture.CliAsync("migrate");
        text.Output.Should().Contain("skipped").And.Contain("harness projects forget");

        static bool Unsynced(string entry) =>
            !entry.Contains(".db|", StringComparison.Ordinal)
            && !entry.Contains("projects.json|", StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrateDryRunWritesNothingAndRefusesNoJobs()
    {
        using var fixture = new ProjectFixture { IsolatedHome = true };
        var root = await OldProjectAsync(fixture, "dry");
        var before = fixture.Snapshot();
        var run = await fixture.CliAsync("migrate", "--dry-run");
        run.Code.Should().Be(0, run.Output + run.Error);
        run.Output.Should()
            .Contain("would migrate")
            .And.Contain("schema 23 to ")
            .And.Contain("would sync")
            .And.Contain("Dry run: nothing was changed.");
        fixture.Snapshot().Should().Equal(before);
        DatabaseBackups.List(Path.Combine(root, ".harness", "harness.db")).Should().BeEmpty();
        (await fixture.CliAsync("migrate", "--jobs", "-1")).Code.Should().Be(2);
        (await fixture.CliAsync("--help")).Output.Should().Contain("migrate");
        (await fixture.CliAsync("__complete", "bash", "mi")).Output.Should().Contain("migrate");
    }

    [Fact]
    public async Task MigrateMovesTheProviderVersionsHarnessPinnedAndKeepsTheOnesTheUserChose()
    {
        using var fixture = new ProjectFixture { IsolatedHome = true };
        var token = TestContext.Current.CancellationToken;
        var root = await OldProjectAsync(fixture, "pins");
        var global = fixture.Lifecycle.GlobalConfigurationPath;
        Directory.CreateDirectory(Path.GetDirectoryName(global)!);
        var globalText =
            (File.Exists(global) ? await File.ReadAllTextAsync(global, token) : "")
            + "\n[providers.roslyn-backed-mcp]\ncommand = \"dnx\"\nargs = [\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\"]\n";
        await File.WriteAllTextAsync(global, globalText, token);
        var project = Path.Combine(root, ".harness", "config.toml");
        var projectText =
            (File.Exists(project) ? await File.ReadAllTextAsync(project, token) : "")
            + "\n[providers.roslyn-backed-mcp]\ncommand = \"dnx\"\nargs = [\"Darylmcd.RoslynMcp@5.2.0\", \"--yes\"]\n";
        await File.WriteAllTextAsync(project, projectText, token);
        var current = ProviderPins.DefaultOf("Darylmcd.RoslynMcp");

        // a dry run says what would move and writes nothing
        var before = fixture.Snapshot();
        var dry = await fixture.CliAsync("migrate", "--providers", "--dry-run", "--json");
        dry.Code.Should().Be(0, dry.Output + dry.Error);
        using (var planned = JsonDocument.Parse(dry.Output))
        {
            States(planned.RootElement.GetProperty("machine")).Should().Equal("provider:would_update");
            States(planned.RootElement.GetProperty("projects")[0]).Should().Equal("provider:kept");
        }
        fixture.Snapshot().Should().Equal(before);

        // the pin harness wrote moves; the one the user chose stays and is named; nothing else is migrated
        var run = await fixture.CliAsync("migrate", "--providers");
        run.Code.Should().Be(0, run.Output + run.Error);
        run.Output.Should()
            .Contain($"[providers.roslyn-backed-mcp] Darylmcd.RoslynMcp 5.3.0 to {current}")
            .And.Contain("pins Darylmcd.RoslynMcp 5.2.0, chosen by you");
        (await File.ReadAllTextAsync(global, token))
            .Should()
            .Be(
                globalText.Replace(
                    "Darylmcd.RoslynMcp@5.3.0",
                    "Darylmcd.RoslynMcp@" + current,
                    StringComparison.Ordinal
                )
            );
        (await File.ReadAllTextAsync(project, token)).Should().Be(projectText);
        using (var opened = HarnessDatabase.OpenReadOnly(Path.Combine(root, ".harness", "harness.db")))
        {
            opened.SchemaVersion().Should().Be(23, "--providers changes nothing but provider versions");
        }
    }

    private static IEnumerable<string> States(JsonElement group) =>
        group
            .GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("kind").GetString() + ":" + item.GetProperty("state").GetString());

    [Fact]
    public async Task StatusNamesTheScmAndProjectTheRemotesPointToInWorktreesAndWithAnOverride()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new ProjectFixture();
        var root = await fixture.CreateRepositoryAsync("scm-repo");
        await fixture.GitAsync(root, "remote", "add", "upstream", "https://git.example.org/owner/repo.git");
        await fixture.GitAsync(root, "remote", "add", "origin", "git@gitlab.example.com:group/sub/repo.git");
        await fixture.GitAsync(
            root,
            "-c",
            "user.name=t",
            "-c",
            "user.email=t@example.com",
            "commit",
            "--allow-empty",
            "-m",
            "init"
        );
        var worktree = Path.Combine(fixture.Root, "scm-worktree");
        await fixture.GitAsync(root, "worktree", "add", "-b", "feature", worktree);

        var none = await fixture.CliAsync("status", "--json", "--project", root);
        JsonElement.Parse(none.Output).GetProperty("scm").GetProperty("status").GetString().Should().Be("no_scm");
        (await fixture.CliAsync("status", "--project", root)).Output.Should().NotContain("SCM ");

        var store = new Harness.Infrastructure.Scm.ScmConfigurationFile(
            Path.Combine(fixture.GlobalDirectory, "scm.toml")
        );
        await store.AddAsync(
            new("work", "gitlab", "https://gitlab.example.com", "glpat-integration-0123456789", null),
            token
        );
        await store.AddAsync(new("forge", "forgejo", "https://git.example.org", null, "FORGE_TOKEN"), token);

        foreach (var directory in new[] { root, worktree })
        {
            var status = await fixture.CliAsync("status", "--json", "--project", directory);
            status.Code.Should().Be(0, status.Error);
            status.Output.Should().NotContain("glpat-integration");
            var scm = JsonElement.Parse(status.Output).GetProperty("scm");
            scm.GetProperty("status").GetString().Should().Be("matched");
            scm.GetProperty("name").GetString().Should().Be("work");
            scm.GetProperty("type").GetString().Should().Be("gitlab");
            scm.GetProperty("project").GetString().Should().Be("group/sub/repo");
            scm.GetProperty("remote").GetString().Should().Be("origin");
        }

        (await fixture.CliAsync("status", "--project", root))
            .Output.Should()
            .Contain("SCM         work (gitlab) group/sub/repo from remote origin");

        Directory.CreateDirectory(Path.Combine(root, ".harness"));
        await File.WriteAllTextAsync(ConfigurationPaths.ProjectPath(root), "[scm]\nremote = \"upstream\"\n", token);
        var chosen = JsonElement
            .Parse((await fixture.CliAsync("status", "--json", "--project", root)).Output)
            .GetProperty("scm");
        chosen.GetProperty("name").GetString().Should().Be("forge");
        chosen.GetProperty("project").GetString().Should().Be("owner/repo");
        chosen.GetProperty("overridden").GetBoolean().Should().BeTrue();

        await File.WriteAllTextAsync(
            ConfigurationPaths.ProjectPath(root),
            "[scm]\nname = \"missing\"\nproject = \"a/b\"\n",
            token
        );
        var invalid = JsonElement
            .Parse((await fixture.CliAsync("status", "--json", "--project", root)).Output)
            .GetProperty("scm");
        invalid.GetProperty("status").GetString().Should().Be("invalid");
        invalid.GetProperty("reason").GetString().Should().Contain("'missing'");
    }

    /// <summary>A registered project whose database an older harness (schema 23) wrote, without init's files.</summary>
    [Fact]
    public async Task MigrateDropsTheCallsOfRemovedProviderPacksAndKeepsTheOthers()
    {
        using var fixture = new ProjectFixture { IsolatedHome = true };
        var token = TestContext.Current.CancellationToken;
        var root = await OldProjectAsync(fixture, "removed-pack");
        var repository = await GitRepository.DiscoverAsync(root, token);
        var path = Path.Combine(repository.StateRoot, ".harness", "harness.db");
        using (var database = HarnessDatabase.OpenExisting(path))
        {
            // written as schema 23 wrote them, before provider_calls had a result
            using var connection = database.OpenConnection();
            foreach (var provider in new[] { "graphify-csharp", "graphify-csharp", "roslyn-backed-mcp" })
            {
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    "INSERT INTO provider_calls(at,provider,capability,query,items,response_bytes,duration_ms) VALUES($at,$provider,'code.callers','Run',1,10,50)";
                insert.Parameters.AddWithValue("$at", HarnessDatabase.FormatTime(DateTimeOffset.UtcNow));
                insert.Parameters.AddWithValue("$provider", provider);
                await insert.ExecuteNonQueryAsync(token);
            }
        }

        var dry = await fixture.CliAsync("migrate", "--json", "--dry-run");
        using (var json = JsonDocument.Parse(dry.Output))
        {
            States(json.RootElement.GetProperty("projects")[0]).Should().Contain("telemetry:would_update");
        }

        Calls(path).Should().Equal(("graphify-csharp", 2), ("roslyn-backed-mcp", 1));

        var run = await fixture.CliAsync("migrate", "--json");
        using (var json = JsonDocument.Parse(run.Output))
        {
            var project = json.RootElement.GetProperty("projects")[0];
            States(project).Should().Contain("telemetry:updated");
            project
                .GetProperty("items")
                .EnumerateArray()
                .Single(item => item.GetProperty("kind").GetString() == "telemetry")
                .GetProperty("detail")
                .GetString()
                .Should()
                .Contain("2 call(s)")
                .And.Contain("graphify-csharp");
        }

        Calls(path).Should().Equal(("roslyn-backed-mcp", 1));
        var again = await fixture.CliAsync("migrate", "--json");
        using (var json = JsonDocument.Parse(again.Output))
        {
            States(json.RootElement.GetProperty("projects")[0])
                .Should()
                .NotContain(s => s.StartsWith("telemetry", StringComparison.Ordinal));
        }
    }

    private static List<(string, int)> Calls(string path)
    {
        using var database = HarnessDatabase.OpenReadOnly(path);
        return database.ReadTransaction(
            (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "SELECT provider, COUNT(*) FROM provider_calls GROUP BY provider ORDER BY provider";
                using var reader = command.ExecuteReader();
                List<(string, int)> rows = [];
                while (reader.Read())
                {
                    rows.Add((reader.GetString(0), reader.GetInt32(1)));
                }

                return rows;
            }
        );
    }

    private static async Task<string> OldProjectAsync(ProjectFixture fixture, string name)
    {
        var token = TestContext.Current.CancellationToken;
        var root = await fixture.CreateRepositoryAsync(name);
        var repository = await GitRepository.DiscoverAsync(root, token);
        // where harness looks for it: under Git's resolved path (macOS's temp folder is behind the /var symlink,
        // and a database registered under the other spelling would be taken for a copy)
        using var database = HarnessDatabase.Open(
            Path.Combine(repository.StateRoot, ".harness", "harness.db"),
            new StorageOptions(),
            MigrationCatalog.All.Take(23).ToArray(),
            token
        );
        var registration = ProjectStore.Register(database, repository, await repository.ReadHeadAsync(token), token);
        await fixture.Lifecycle.Registry.NoteInitAsync(
            registration.Project,
            ProjectStore.Worktrees(database),
            "test",
            token
        );
        return repository.Root;
    }

    private sealed class ProjectFixture : IDisposable
    {
        internal string Root { get; } =
            Path.Combine(Path.GetTempPath(), "harness-project-" + Guid.NewGuid().ToString("N"));
        internal string GlobalDirectory => Path.Combine(Root, "global");
        internal string GlobalConfig => Path.Combine(GlobalDirectory, "config.toml");
        internal ProjectLifecycle Lifecycle => new(GlobalConfig, "test");

        /// <summary>Client configuration (Claude Code, Codex) is read from a home inside the fixture.</summary>
        internal bool IsolatedHome { get; init; }
        internal string Home => Path.Combine(Root, "home");
        internal string ClaudeDirectory => Path.Combine(Home, ".claude");

        internal ProjectFixture() => Directory.CreateDirectory(Root);

        internal async Task<string> CreateRepositoryAsync(string name)
        {
            var root = Path.Combine(Root, name);
            Directory.CreateDirectory(root);
            await GitAsync(root, "init", "-b", "main");
            return root;
        }

        internal async Task GitAsync(string root, params string[] args)
        {
            var result = await RunAsync("git", ["-C", root, .. args]);
            (result.Code == 0).Should().BeTrue(result.Error);
        }

        internal Task<(int Code, string Output, string Error)> CliAsync(params string[] args)
        {
            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Harness.slnx")))
            {
                repository = repository.Parent;
            }

            repository.Should().NotBeNull();
#if DEBUG
            const string Configuration = "Debug";
#else
            const string Configuration = "Release";
#endif
            var binary = Path.Combine(
                repository.FullName,
                "src",
                "Harness.Cli",
                "bin",
                Configuration,
                TestDirectory.TargetFramework,
                "harness.dll"
            );
            return RunAsync("dotnet", [binary, .. args]);
        }

        [SuppressMessage(
            "Security",
            "S4036:Searching OS commands in PATH is security-sensitive",
            Justification = "Integration test deliberately exercises the installed Git and .NET CLI, matching the existing process test."
        )]
        private async Task<(int Code, string Output, string Error)> RunAsync(string executable, string[] args)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Root,
            };
            start.Environment["HARNESS_CONFIG_DIR"] = GlobalDirectory;
            if (IsolatedHome)
            {
                start.Environment[OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"] = Home;
                start.Environment["CLAUDE_CONFIG_DIR"] = ClaudeDirectory;
                start.Environment["CODEX_HOME"] = Path.Combine(Home, ".codex");
            }
            if (executable == "dotnet")
            {
                start.Environment["GIT_DIR"] = Path.Combine(Root, "unrelated-git-dir");
                start.Environment["GIT_WORK_TREE"] = Path.Combine(Root, "unrelated-work-tree");
            }
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "absent.gitconfig");
            foreach (var argument in args)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new IOException("Cannot start test process.");
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
                var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
                await process
                    .WaitForExitAsync(TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken);
                return (process.ExitCode, await output, await error);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }

        internal string[] Snapshot() =>
            Directory
                .GetFiles(Root, "*", SearchOption.AllDirectories)
                .Where(file =>
                    !file.Contains(
                        Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal
                    )
                )
                .Where(file =>
                    !file.EndsWith(".db-wal", StringComparison.Ordinal)
                    && !file.EndsWith(".db-shm", StringComparison.Ordinal)
                )
                .Order(StringComparer.Ordinal)
                .Select(file =>
                    $"{file}|{File.GetLastWriteTimeUtc(file).Ticks}|{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}"
                )
                .ToArray();

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
    }
}
