using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration;

/// <summary>The commented examples 'harness init' writes to config.toml, and how it brings an older file up to date.</summary>
public sealed class ConfigurationExampleTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<Type, string> Options =>
        new()
        {
            { typeof(StorageConfiguration), "storage" },
            { typeof(LogConfiguration), "log" },
            { typeof(SyncConfiguration), "sync" },
            { typeof(ComplexityConfiguration), "architecture.complexity" },
            { typeof(ComplexityLevels), "architecture.complexity.typescript" },
            { typeof(MetricsConfiguration), "architecture.complexity.metrics" },
            { typeof(MutationsConfiguration), "architecture.mutations" },
            { typeof(ProviderConfiguration), "providers.<name>" },
            { typeof(CapabilityMapping), "providers.<name>.capabilities.\"code.symbol_search\"" },
            { typeof(RefreshMapping), "providers.<name>.refresh" },
            { typeof(ResolveMapping), "providers.<name>.resolve" },
            { typeof(ResolveCheck), "providers.<name>.resolve.check" },
            { typeof(LoadMapping), "providers.<name>.load" },
            { typeof(ReadinessMapping), "providers.<name>.readiness" },
            { typeof(ComplexityMapping), "providers.<name>.complexity" },
            { typeof(MutationsMapping), "providers.<name>.mutations" },
            { typeof(SymbolsMapping), "providers.<name>.symbols" },
            { typeof(OverloadMapping), "providers.<name>.capabilities.\"code.symbol_search\".overloads" },
        };

    [Theory]
    [MemberData(nameof(Options))]
    public void EveryOptionHasACommentedExample(Type options, string table)
    {
        // options that are tables of their own have their own example
        string[] tables =
        [
            "capabilities",
            "refresh",
            "resolve",
            "check",
            "load",
            "readiness",
            "complexity",
            "mutations",
            "symbols",
            "overloads",
            "csharp",
            "go",
            "typescript",
            "dart",
            "metrics",
        ];
        var names = options
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name))
            .Except(tables);

        ConfigurationExample
            .Tables.Single(example => example.Name == table)
            .Keys.Select(key => key.Name)
            .Should()
            .Contain(names);
    }

    [Fact]
    public void ANewFileShowsEveryOptionCommentedOutAndLoadsAsTheDefaults()
    {
        var text = ConfigurationExample.Text(ConfigurationExample.ProjectHeader);

        text.Split('\n')
            .Where(line => line.Trim().Length > 0)
            .Should()
            .OnlyContain(line => line.StartsWith('#'), "every option is commented out");
        foreach (var example in ConfigurationExample.Tables)
        {
            text.Should().Contain("# [" + example.Name + "]");
            foreach (var key in example.Keys)
            {
                text.Should().Contain("# " + key.Name + " = " + key.Value);
            }
        }

        ConfigurationExample.Update(text).Changed.Should().BeFalse("every example is an option harness accepts");
        using var directory = new Sandbox();
        var path = directory.File("config.toml", text);
        ConfigurationLoader
            .LoadFiles("", path)
            .Value.Should()
            .BeEquivalentTo(new HarnessConfiguration(), "nothing is set");
    }

    [Fact]
    public void AnOlderFileGainsNewOptionsLosesDroppedOnesAndKeepsEverythingElse()
    {
        const string Old = """
            # my own notes stay
            [storage]
            busy_timeout_ms = 10000   # mine, kept
            retired_option = 1
            # old_example = 2

            # [log]
            # level = "info"

            [providers.roslyn-backed-mcp]
            command = "dnx"
            args = [
              "Darylmcd.RoslynMcp@5.5.0",
              "--yes",
              "--source",
              "https://api.nuget.org/v3/index.json",
            ]
            stale = [
              1,
            ]

            [obsolete]
            x = 1
            # y = 2
            """;

        // as if this harness had dropped these options and that table
        var update = ConfigurationExample.Update(
            Old.Replace("\r\n", "\n", StringComparison.Ordinal),
            ["storage.retired_option", "providers.roslyn-backed-mcp.stale", "[obsolete]"]
        );

        update.Problem.Should().BeEmpty();
        update
            .Removed.Should()
            .Equal("storage.retired_option", "storage.old_example", "providers.roslyn-backed-mcp.stale", "[obsolete]");
        update.Added.Should().Contain(["storage.db_path", "[sync]", "[architecture.complexity]", "[providers.<name>]"]);
        update.Added.Should().NotContain("[log]", "a commented table counts as present");
        var text = update.Text;
        text.Should().StartWith("# my own notes stay\n[storage]\nbusy_timeout_ms = 10000   # mine, kept\n");
        text.Should().Contain("busy_timeout_ms = 10000   # mine, kept\n# db_path = \".harness/harness.db\"");
        text.Should()
            .Contain(
                "args = [\n  \"Darylmcd.RoslynMcp@5.5.0\",\n  \"--yes\",\n  \"--source\",\n  \"https://api.nuget.org/v3/index.json\",\n]\n"
            );
        text.Should().NotContain("retired_option").And.NotContain("old_example").And.NotContain("stale");
        text.Should().NotContain("obsolete").And.NotContain("x = 1").And.NotContain("# y = 2");
        ConfigurationExample.Update(text).Changed.Should().BeFalse("an updated file is up to date");
        using var directory = new Sandbox();
        var loaded = ConfigurationLoader.LoadFiles("", directory.File("config.toml", text)).Value;
        loaded.Storage.BusyTimeoutMs.Should().Be(10000);
        loaded.Providers["roslyn-backed-mcp"].Command.Should().Be("dnx");
    }

    [Fact]
    public void ASettingHarnessNeverHadStaysForLoadingToNameIt()
    {
        var update = ConfigurationExample.Update("[storage]\nmisspelled = 1\n");

        update.Removed.Should().BeEmpty("a typo is not an option harness dropped");
        update.Text.Should().StartWith("[storage]\nmisspelled = 1\n");
    }

    [Fact]
    public void TheRetiredNuGetPacksTableIsDroppedWhenItOnlySetUpThePackAndKeptOtherwise()
    {
        // as harness init and 'harness doctor --fix nuget-config' wrote it: the pack and nothing of the user's
        const string PackOnly = """
            [log]
            level = "debug"

            [providers.nuget]   # package_api for C# packages
            command = "dnx"
            args = ["DimonSmart.NugetMcpServer@1.1.10", "--yes", "--source", "https://api.nuget.org/v3/index.json"]
            dir = "project"
            """;
        var update = ConfigurationExample.Update(PackOnly.ReplaceLineEndings("\n"));

        update.Removed.Should().Contain("[providers.nuget]");
        update.Text.Should().NotContain("DimonSmart").And.NotContain("\ncommand = \"dnx\"");
        update
            .Text.Should()
            .Contain("# [providers.nuget]")
            .And.Contain("# enabled = true", "the built-in provider's example");
        ConfigurationExample.Update(update.Text).Changed.Should().BeFalse();

        // an old example, commented out: its pack keys go, the built-in provider's are added
        var commented = ConfigurationExample.Update(
            "# [providers.nuget]\n# command = \"dnx\"\n# args = [\"DimonSmart.NugetMcpServer@1.1.10\", \"--yes\"]\n"
        );
        commented.Text.Should().NotContain("DimonSmart").And.Contain("# [providers.nuget]");

        // the user turned package_api off: the table stays as written, and loads as the built-in provider's
        const string Users = """
            [providers.nuget]
            enabled = false
            command = "dnx"
            args = ["DimonSmart.NugetMcpServer@1.1.10", "--yes"]
            """;
        var kept = ConfigurationExample.Update(Users.ReplaceLineEndings("\n"));
        kept.Removed.Should().BeEmpty();
        kept.Text.Should().StartWith(Users.ReplaceLineEndings("\n"));
        RetiredNuGetPack.PackOnly(Users).Should().BeFalse();
        RetiredNuGetPack.Report(Users).Should().Contain("sets command, args for the removed nuget pack");
        RetiredNuGetPack.Report(PackOnly).Should().BeNull("init deletes that one");
        RetiredNuGetPack
            .Report("[providers.nuget]\nenabled = false\n")
            .Should()
            .BeNull("nothing of the pack's is left");
        using var directory = new Sandbox();
        var loaded = ConfigurationLoader.LoadFiles("", directory.File("config.toml", Users)).Value.Providers["nuget"];
        (loaded.Type, loaded.Enabled, loaded.Command, loaded.Args.Length).Should().Be(("builtin", false, "", 0));
        var other = () =>
            ConfigurationLoader.LoadFiles("", directory.File("other.toml", "[providers.packages]\npack = \"nuget\"\n"));
        other.Should().Throw<InvalidDataException>().WithMessage("*the nuget pack was removed*");
    }

    [Fact]
    public void WindowsLineEndingsStayAndAFileThatIsNotTomlIsLeftAlone()
    {
        var update = ConfigurationExample.Update("[storage]\r\nbusy_timeout_ms = 1\r\n");
        update.Text.Should().Contain("busy_timeout_ms = 1\r\n# db_path").And.NotContain("\r\r");
        update.Text.Replace("\r\n", "", StringComparison.Ordinal).Should().NotContain("\n");

        var broken = ConfigurationExample.Update("[storage\nbusy_timeout_ms = 1\n");
        broken.Changed.Should().BeFalse();
        broken.Text.Should().Be("[storage\nbusy_timeout_ms = 1\n");
        broken.Problem.Should().StartWith("not valid TOML");
    }

    [Fact]
    public async Task InitWritesBothConfigsAndBringsThemUpToDateLater()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, ".harness", "config.toml");
        var global = Path.Combine(fixture.Global, "config.toml");
        (await File.ReadAllTextAsync(project, Token))
            .Should()
            .Be(ConfigurationExample.Text(ConfigurationExample.ProjectHeader));
        (await File.ReadAllTextAsync(global, Token))
            .Should()
            .Be(ConfigurationExample.Text(ConfigurationExample.GlobalHeader));

        var again = await fixture.Lifecycle.InitAsync(fixture.Root, cancellationToken: Token);
        // found by what they are: init names a file by its physical path (macOS /private/var for /var)
        again
            .Actions.Where(action =>
                action.Note.StartsWith("project config", StringComparison.Ordinal)
                || action.Note.StartsWith("global config", StringComparison.Ordinal)
            )
            .Should()
            .HaveCount(2)
            .And.OnlyContain(action => action.Verb == "exists" && action.Note.EndsWith("(up to date)"));

        // as an older harness wrote them: an option since dropped, and one not yet there
        await File.WriteAllTextAsync(project, "[log]\nlevel = \"debug\"\n# format = \"json\"\n", Token);
        await File.WriteAllTextAsync(global, "# [storage]\n# busy_timeout_ms = 5000\n", Token);
        var dry = await fixture.Lifecycle.InitAsync(fixture.Root, dryRun: true, Token);
        dry.Actions.Single(action => action.Note.StartsWith("project config", StringComparison.Ordinal))
            .Verb.Should()
            .Be("update");
        (await File.ReadAllTextAsync(project, Token)).Should().Contain("format", "a dry run changes nothing");

        var updated = await fixture.Lifecycle.InitAsync(fixture.Root, cancellationToken: Token);

        updated
            .Actions.Single(action => action.Note.StartsWith("project config", StringComparison.Ordinal))
            .Note.Should()
            .Contain("removed log.format");
        var text = await File.ReadAllTextAsync(project, Token);
        text.Should().StartWith("[log]\nlevel = \"debug\"\n").And.NotContain("format");
        text.Should().Contain("# [architecture.complexity.metrics]");
        (await File.ReadAllTextAsync(global, Token))
            .Should()
            .StartWith(
                "# [storage]\n# busy_timeout_ms = 5000             # how long a write waits for another one\n# db_path"
            );
        updated.Location.Configuration.Value.Log.Level.Should().Be("debug");
    }

    // as earlier harness versions wrote them, beside lines of the user's
    private const string Older = """
        # my own notes stay
        # [log]
        # level = "info"

        # [architecture.complexity]         # cyclomatic complexity of functions
        # languages = ["csharp", "go", "typescript"] # list only "csharp", "go" to leave TypeScript/JavaScript out
        # languages = ["csharp", "go", "typescript"] # mine: what we had
        # languages = ["go"]                # list only "csharp", "go" to leave TypeScript/JavaScript out
        # warn = 30                         # ... as a warning

        # [architecture.complexity.metrics]     # exact .NET values (Windows, .NET SDK)
          # enabled = false                       # true: sync starts a background run per HEAD
        # timeout_ms = 600000                   # a longer run fails and keeps the counted values

        [architecture.packages]   # newer stable versions and known vulnerabilities of NuGet packages
        enabled = false # false: no package source is read

        # [providers.<name>]                # any provider: every key
        # type = "mcp"                      # mcp, or harness for a built-in one
        """;

    [Fact]
    public void ExamplesAnEarlierVersionWroteAreRefreshedAndTheUsersLinesStay()
    {
        var old = Older.ReplaceLineEndings("\n");

        var update = ConfigurationExample.Update(old);

        update
            .Refreshed.Should()
            .Equal(
                "log.level",
                "architecture.complexity.languages",
                "[architecture.complexity.metrics]",
                "architecture.complexity.metrics.enabled",
                "architecture.complexity.metrics.timeout_ms",
                "providers.<name>.type"
            );
        var current = ConfigurationExample.Text("").Split('\n');
        // the one line of a new file with this note
        string Current(string note) => current.Single(line => line.EndsWith("# " + note, StringComparison.Ordinal));
        var lines = update.Text.Split('\n');
        var languages = Current("list only some to leave the others out");
        lines
            .Should()
            .Contain(languages)
            .And.Contain(Current("exact C# values from roslyn-backed-mcp's workspace"))
            .And.Contain("  " + Current("false: C# is only counted from source"))
            .And.Contain(Current("only for a sync that cannot measure in the background"))
            .And.Contain(Current("debug | info | warn | error"))
            .And.Contain(Current("mcp, or harness for a harness-protocol one"));
        // the user's own comment and edited value, an active header and setting
        lines
            .Should()
            .Contain("# my own notes stay")
            .And.Contain("# languages = [\"csharp\", \"go\", \"typescript\"] # mine: what we had")
            .And.Contain(
                old.Split('\n').Single(line => line.StartsWith("# languages = [\"go\"]", StringComparison.Ordinal))
            )
            .And.Contain("# warn = 30                         # ... as a warning")
            .And.Contain(
                "[architecture.packages]   # newer stable versions and known vulnerabilities of NuGet packages"
            )
            .And.Contain("enabled = false # false: no package source is read");
        Array
            .IndexOf(lines, languages)
            .Should()
            .Be(
                Array.IndexOf(lines, "# languages = [\"csharp\", \"go\", \"typescript\"] # mine: what we had") - 1,
                "a refreshed line stays where it was"
            );

        var again = ConfigurationExample.Update(update.Text);
        again.Changed.Should().BeFalse("a refreshed file is up to date");
        again.Text.Should().Be(update.Text);
        // the options a table ending the file lacked went under it, not after the tables appended
        update.Text.Should().Contain("harness-protocol one\n# pack = \"ripwire\"");
        ConfigurationExample
            .Update(old.ReplaceLineEndings("\r\n"))
            .Text.Should()
            .Be(update.Text.ReplaceLineEndings("\r\n"));
    }

    [Fact]
    public void EveryFormerTextIsOfAnExampleStillThereAndIsRefreshedToIt()
    {
        ConfigurationExample.Former.Should().OnlyHaveUniqueItems();
        foreach (var (table, former) in ConfigurationExample.Former)
        {
            var example = ConfigurationExample.Tables.Single(candidate => candidate.Name == table);
            var header = former.Name.Length is 0;
            var current = header
                ? new ExampleKey("", "", example.Note)
                : example.Keys.Single(key => key.Name == former.Name);
            former.Should().NotBe(current, "a former text differs from the current one");
            var text = header ? "[" + table + "]" : former.Name + " = " + former.Value;
            var line = "# " + text + (former.Note.Length is 0 ? "" : "  # " + former.Note);

            var update = ConfigurationExample.Update(header ? line + "\n" : "# [" + table + "]\n" + line + "\n");

            update.Refreshed.Should().Equal(header ? "[" + table + "]" : table + "." + former.Name);
        }
    }

    [Fact]
    public async Task InitRefreshesOldExamplesListsThemAndADryRunOnlyReports()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var project = Path.Combine(fixture.Root, ".harness", "config.toml");
        var old = Older.ReplaceLineEndings("\n");
        await File.WriteAllTextAsync(project, old, Token);

        var dry = await fixture.Lifecycle.InitAsync(fixture.Root, dryRun: true, Token);

        dry.Actions.Single(action => action.Note.StartsWith("project config", StringComparison.Ordinal))
            .Note.Should()
            .Contain("refreshed log.level, architecture.complexity.languages");
        (await File.ReadAllTextAsync(project, Token)).Should().Be(old, "a dry run changes nothing");

        var updated = await fixture.Lifecycle.InitAsync(fixture.Root, cancellationToken: Token);

        updated
            .Actions.Single(action => action.Note.StartsWith("project config", StringComparison.Ordinal))
            .Note.Should()
            .Contain("refreshed log.level, architecture.complexity.languages");
        var text = await File.ReadAllTextAsync(project, Token);
        text.Should().Contain("\"typescript\", \"dart\"]");
        var again = await fixture.Lifecycle.InitAsync(fixture.Root, cancellationToken: Token);
        again
            .Actions.Single(action => action.Note.StartsWith("project config", StringComparison.Ordinal))
            .Note.Should()
            .EndWith("(up to date)");
        (await File.ReadAllTextAsync(project, Token)).Should().Be(text);
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("harness-config-").FullName;

        public string File(string name, string text)
        {
            var path = Path.Combine(_root, name);
            System.IO.File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
