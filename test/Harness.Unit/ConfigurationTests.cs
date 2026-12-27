using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Storage;
using Xunit;

namespace Harness.Unit;

public sealed class ConfigurationTests
{
    [Fact]
    public void MissingLayersUseDefaultsAndDoNotCreateDirectories()
    {
        var path = Path.Combine(Path.GetTempPath(), "harness-config-" + Guid.NewGuid().ToString("N"));
        var loaded = ConfigurationLoader.LoadFiles(Path.Combine(path, "global"), Path.Combine(path, "project"));
        loaded.Value.Storage.DbPath.Should().Be(Path.Combine(".harness", "harness.db"));
        loaded.Value.Storage.BusyTimeoutMs.Should().Be(5000);
        loaded.Value.Log.Level.Should().Be("info");
        loaded
            .Value.Architecture.Complexity.Thresholds()
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, ComplexityThresholds>
                {
                    ["csharp"] = new(11, 21, 51),
                    ["go"] = new(11, 21, 51),
                    ["typescript"] = new(11, 21, 51),
                    ["dart"] = new(11, 21, 51),
                }
            );
        new ComplexityConfiguration().Languages.Should().Equal("csharp", "go", "typescript", "dart");
        loaded.Sources.Global.Should().BeEmpty();
        Directory.Exists(path).Should().BeFalse();
    }

    [Theory]
    [InlineData("windows", "APPDATA", "harness")]
    [InlineData("linux", "XDG_CONFIG_HOME", "harness")]
    [InlineData("darwin", "HOME", "Library/Application Support/harness")]
    public void GlobalPathUsesOperatingSystemConventions(string platform, string variable, string suffix)
    {
        var folder = Path.Combine(Path.GetTempPath(), "config-home");
        ConfigurationPaths
            .GlobalPath(platform, key => key == variable ? folder : null)
            .Should()
            .Be(Path.Combine(folder, suffix.Replace('/', Path.DirectorySeparatorChar), "config.toml"));
        ConfigurationPaths
            .GlobalPath(platform, key => key == "HARNESS_CONFIG_DIR" ? folder : null)
            .Should()
            .Be(Path.Combine(folder, "config.toml"));
        FluentActions
            .Invoking(() => ConfigurationPaths.GlobalPath(platform, _ => null))
            .Should()
            .ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void ProjectReplacesProviderTableAndPacksOverlayPerCapability()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(
            directory.Global,
            """
            [storage]
            busy_timeout_ms = 123
            [providers.rg-fd]
            command = "global"
            timeout_ms = 999
            only = ["code.text_search"]
            [providers.other]
            type = "harness"
            command = "kept"
            """
        );
        File.WriteAllText(
            directory.Project,
            """
            [storage]
            db_path = "data/state.db"
            [log]
            level = "debug"
            [providers.rg-fd]
            command = "project"
            args = []
            context = false
            [providers.rg-fd.capabilities."code.text_search"]
            tool = "custom"
            """
        );
        var loaded = ConfigurationLoader.LoadFiles(directory.Global, directory.Project);
        loaded.Value.Storage.BusyTimeoutMs.Should().Be(123);
        loaded.Value.Storage.DbPath.Should().Be("data/state.db");
        loaded.Value.Log.Level.Should().Be("debug");
        var provider = loaded.Value.Providers["rg-fd"];
        provider.Command.Should().Be("project");
        provider.TimeoutMs.Should().Be(0);
        provider.Only.Should().BeEmpty();
        provider.Args.Should().BeEmpty();
        provider.InContext().Should().BeFalse();
        provider.Capabilities["code.text_search"].Tool.Should().Be("custom");
        provider.Capabilities.ContainsKey("code.file_search").Should().BeTrue();
        loaded.Value.Providers["other"].Command.Should().Be("kept");
    }

    [Fact]
    public void McpResponseBytesDefaultsToTwentyThousandAndTheProjectFileSetsIt()
    {
        using var directory = new ConfigurationDirectory();
        ConfigurationLoader.LoadFiles(directory.Global, directory.Project).Value.Mcp.ResponseBytes.Should().Be(20_000);
        File.WriteAllText(directory.Project, "[mcp]\nresponse_bytes = 8000\n");
        ConfigurationLoader.LoadFiles(directory.Global, directory.Project).Value.Mcp.ResponseBytes.Should().Be(8000);
    }

    [Theory]
    [InlineData("typo = 1")]
    [InlineData("[storage]\nbusy_timeout_ms = -1")]
    [InlineData("[storage]\nbusy_timeout_ms = '500'")]
    [InlineData("[storage]\ndb_path = ''")]
    [InlineData("[log]\nlevel = 'verbose'")]
    [InlineData("[mcp]\nresponse_bytes = 1999")]
    [InlineData("[mcp]\nresponse_limit = 5000")]
    [InlineData("[providers.x]\ntype = 'harness'\ncommand = 'x'\ntypo = true")]
    [InlineData("[providers.x]\ntype = 'harness'\ncommand = 'x'\nis_enabled = true")]
    [InlineData("[providers.x]\npack = '../unknown'")]
    [InlineData("[providers.x]\ntype = 'mcp'\ncommand = 'x'")]
    [InlineData("[providers.x]\ntype = 'harness'\ncommand = 'x'\nonly = ['bad']")]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.text_search']\ntool = 'x'\nargs = {nested = {x=1}}"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.text_search']\ntool = 'x'\nmiss = '['"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.text_search']\ntool = 'x'\nunknown = true"
    )]
    [InlineData("[providers.x]\ntype = 'harness'\ncommand = 'x'\nenv = { A = '1' }")]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\nenv = { 'A=B' = '1' }\n[providers.x.capabilities.'code.callers']\ntool = 'x'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.load]\ntool = 'load'\n[providers.x.capabilities.'code.callers']\ntool = 'x'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.impact']\nwalk = 'code.callers'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\n[providers.x.capabilities.'code.impact']\nwalk = 'code.callers'\ntool = 'y'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\n[providers.x.capabilities.'code.impact']\nwalk = 'code.callers'\ndepth = 9"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\ndepth = 2"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\n[providers.x.capabilities.'code.callers'.overloads]\ntool = 'list'\nitems = 'candidates'\nvalue = 'handle'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\n[providers.x.symbols]\ntool = 'search'\nitems = 'symbols'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\n[providers.x.capabilities.'code.callers']\ntool = 'x'\n[providers.x.symbols]\ntool = 'search'\nitems = 'symbols'\nqualified = 'name'\nvalue = 'handle'\nmore = 'hasMore'"
    )]
    [InlineData("[providers.x]\ntype = 'harness'\ncommand = 'x'\nshared = true")]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\nidle_minutes = 5\n[providers.x.capabilities.'code.callers']\ntool = 'x'"
    )]
    [InlineData(
        "[providers.x]\ntype = 'mcp'\ncommand = 'x'\nshared = true\nidle_minutes = 10081\n[providers.x.capabilities.'code.callers']\ntool = 'x'"
    )]
    [InlineData("[storage")]
    [InlineData("[architecture.complexity]\nnote = 0")]
    [InlineData("[architecture.complexity]\nnote = 30\nwarn = 21")]
    [InlineData("[architecture.complexity]\nlimit = 10")]
    [InlineData("[architecture.complexity]\nlanguages = ['csharp', 'python']")]
    [InlineData("[architecture.complexity.typescript]\nwarn = 5")]
    [InlineData("[architecture.complexity.metrics]\ntimeout_ms = 0")]
    [InlineData("[architecture.complexity.metrics]\nenabled = 'yes'")]
    [InlineData("[architecture.mutations]\ntimeout_ms = 0")]
    [InlineData("[architecture.mutations]\nio = 'error'")]
    [InlineData("[architecture.mutations]\nscopes = 'io'")]
    public void InvalidLayerIdentifiesItsFileAndCannotBeMasked(string content)
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Global, content);
        File.WriteAllText(directory.Project, "[log]\nlevel = 'info'");
        var error = FluentActions
            .Invoking(() => ConfigurationLoader.LoadFiles(directory.Global, directory.Project))
            .Should()
            .ThrowExactly<InvalidDataException>()
            .Which;
        error.Message.Should().Contain(directory.Global);
    }

    [Fact]
    public void ProviderLanguagesAcceptDart()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Global, "[providers.search]\nlanguages = ['dart']");
        ConfigurationLoader
            .LoadFiles(directory.Global, directory.Project)
            .Value.Providers["search"]
            .Languages.Should()
            .Equal("dart");
    }

    [Fact]
    public void ProjectChoosesComplexityThresholds()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Global, "[architecture.complexity]\nnote = 8");
        File.WriteAllText(directory.Project, "[architecture.complexity]\nwarn = 15\nproblem = 30");
        // A project table replaces the global one, as provider tables do.
        ConfigurationLoader
            .LoadFiles(directory.Global, directory.Project)
            .Value.Architecture.Complexity.For("csharp")
            .Should()
            .Be(new ComplexityThresholds(11, 15, 30));

        File.WriteAllText(
            directory.Project,
            "[architecture.complexity]\nlanguages = ['csharp', 'go', 'typescript']\nwarn = 15\n"
                + "[architecture.complexity.typescript]\nnote = 16\nwarn = 31\n"
        );
        ConfigurationLoader
            .LoadFiles("", directory.Project)
            .Value.Architecture.Complexity.Thresholds()
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, ComplexityThresholds>
                {
                    ["csharp"] = new(11, 15, 51),
                    ["go"] = new(11, 15, 51),
                    ["typescript"] = new(16, 31, 51),
                }
            );

        File.WriteAllText(directory.Project, "[architecture.complexity.dart]\nnote = 15\nwarn = 30\n");
        var dart = ConfigurationLoader.LoadFiles("", directory.Project).Value.Architecture.Complexity.Thresholds();
        dart["dart"].Should().Be(new ComplexityThresholds(15, 30, 51));
        dart["typescript"].Should().Be(new ComplexityThresholds(11, 21, 51));

        // Listing only csharp and go turns TypeScript/JavaScript off.
        File.WriteAllText(directory.Project, "[architecture.complexity]\nlanguages = ['csharp', 'go']\n");
        ConfigurationLoader
            .LoadFiles("", directory.Project)
            .Value.Architecture.Complexity.Thresholds()
            .Keys.Should()
            .BeEquivalentTo("csharp", "go");
    }

    [Fact]
    public void TheRoslynPackStartsThroughDnxAndAnInstalledToolTakesNoneOfItsArguments()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Project, "[providers.roslyn-backed-mcp]\n");
        var pack = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers["roslyn-backed-mcp"];
        (pack.Command, pack.Args).Should().BeEquivalentTo(("dnx", new[] { "Darylmcd.RoslynMcp@5.6.0", "--yes" }));

        File.WriteAllText(directory.Project, "[providers.roslyn-backed-mcp]\ncommand = \"roslynmcp\"\n");
        var installed = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers["roslyn-backed-mcp"];
        installed.Command.Should().Be("roslynmcp");
        installed.Args.Should().BeEmpty("the pack's dnx arguments name the package, not options of the tool");

        File.WriteAllText(
            directory.Project,
            "[providers.roslyn-backed-mcp]\ncommand = \"dnx\"\nargs = [\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\", \"--source\", \"https://api.nuget.org/v3/index.json\"]\n"
        );
        ConfigurationLoader
            .LoadFiles("", directory.Project)
            .Value.Providers["roslyn-backed-mcp"]
            .Args.Should()
            .HaveCount(4);

        File.WriteAllText(directory.Project, "[providers.ripwire]\ncommand = \"/opt/ripwire\"\n");
        ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers["ripwire"].Args.Should().Equal("--mcp");
    }

    [Fact]
    public void APackLoadStepEnvironmentAndWalkLoadAndAProjectSetsOneVariableWithoutLosingTheOthers()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(
            directory.Project,
            """
            [providers.roslyn-backed-mcp]
            env = { EXTRA = "1" }
            [providers.roslyn-backed-mcp.load]
            tool = "workspace_load"
            args = { path = "src/App.slnx" }
            value = "workspaceId"
            """
        );
        var provider = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers["roslyn-backed-mcp"];
        provider
            .Env.Should()
            .Equal(
                new Dictionary<string, string>
                {
                    ["ROSLYNMCP_SANCTIONED_ROOTS"] = "{root}",
                    ["ROSLYNMCP_REQUEST_TIMEOUT_SECONDS"] = "300",
                    ["ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS"] = "400",
                    ["EXTRA"] = "1",
                }
            );
        provider.Load!.Tool.Should().Be("workspace_load");
        provider.Load.Args["path"].GetString().Should().Be("src/App.slnx");
        provider.Load.Value.Should().Be("workspaceId");
        provider.Capabilities["code.impact"].Walk.Should().Be("code.callers");
        provider.Capabilities["code.impact"].Depth.Should().Be(4);
        provider.Capabilities["code.callers"].Args["metadataName"].GetString().Should().Be("{query}");
        provider.Capabilities["code.callers"].Overloads!.Arg.Should().Be("symbolHandle");
        provider.Capabilities["code.references"].Overloads!.Items.Should().Be("candidates");
        provider.Shared.Should().BeTrue();
        provider.MemoryMb.Should().Be(3072);
    }

    [Fact]
    public void EveryEmbeddedPackLoadsAndMalformedUtf8IsRejected()
    {
        using var directory = new ConfigurationDirectory();
        ConfigurationLoader.Packs.Count.Should().Be(4);
        foreach (var pack in ConfigurationLoader.Packs)
        {
            File.WriteAllText(directory.Project, $"[providers.\"{pack}\"]\n");
            var provider = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers[pack];
            provider.Pack.Should().Be(pack);
            provider.Command.Should().NotBeEmpty();
        }

        File.WriteAllBytes(directory.Project, [0xff, 0xfe, 0x01]);
        FluentActions
            .Invoking(() => ConfigurationLoader.LoadFiles("", directory.Project))
            .Should()
            .ThrowExactly<InvalidDataException>();
    }

    [Theory]
    [InlineData("[providers.graphify-csharp]\n", "graphify-csharp")]
    [InlineData("[providers.csharp]\npack = \"graphify-csharp\"\n", "csharp")]
    public void TheRemovedGraphifyPackFailsOnlyItsOwnProvider(string toml, string name)
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Project, toml + "[providers.roslyn-backed-mcp]\n");
        var providers = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers;

        providers[name].Type.Should().Be(RemovedPacks.ProviderType);
        providers[name].Pack.Should().Be("graphify-csharp");
        providers["roslyn-backed-mcp"].Type.Should().Be("mcp", "the other providers still load");
        RemovedPacks
            .Message(name, "graphify-csharp")
            .Should()
            .Match("*the graphify-csharp pack was removed*roslyn-backed-mcp*enabled = false*");
    }

    [Fact]
    public void TheRemovedGraphifyPackTurnedOffIsKeptOff()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Project, "[providers.graphify-csharp]\nenabled = false\n");
        var providers = ConfigurationLoader.LoadFiles("", directory.Project).Value.Providers;

        // kept, so harness ui can list it and switch it back on; nothing reports a provider turned off
        providers["graphify-csharp"].Type.Should().Be(RemovedPacks.ProviderType);
        providers["graphify-csharp"].IsEnabled().Should().BeFalse();
    }

    [Fact]
    public void TheRemovedGraphifyPackTurnedOffInTheProjectSilencesTheGlobalOne()
    {
        using var directory = new ConfigurationDirectory();
        File.WriteAllText(directory.Global, "[providers.graphify-csharp]\ncommand = \"harness-graphify\"\n");
        File.WriteAllText(directory.Project, "[providers.graphify-csharp]\nenabled = false\n");
        var providers = ConfigurationLoader.LoadFiles(directory.Global, directory.Project).Value.Providers;

        providers["graphify-csharp"].IsEnabled().Should().BeFalse();
    }

    /// <summary>
    /// Windows refuses to open a file at the moment it is replaced: of several harness processes started together one
    /// failed because another was just writing the global configuration.
    /// </summary>
    [Fact]
    public async Task TheConfigurationIsReadWhileAnotherHarnessReplacesIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new ConfigurationDirectory();
        await File.WriteAllTextAsync(directory.Global, "[log]\nlevel = \"debug\"\n", token);
        // one read against one replacement at a time: whoever comes second finds the file free again
        for (var round = 0; round < 200; round++)
        {
            await File.WriteAllTextAsync(directory.Global + ".tmp", "[log]\nlevel = \"debug\"\n", token);
            var replacing = Task.Run(() => StorageFiles.Replace(directory.Global + ".tmp", directory.Global), token);
            ConfigurationLoader.LoadFiles(directory.Global, "").Value.Log.Level.Should().Be("debug");
            await replacing;
        }
    }

    private sealed class ConfigurationDirectory : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "harness-config-" + Guid.NewGuid().ToString("N")
        );

        internal ConfigurationDirectory() => Directory.CreateDirectory(_root);

        internal string Global => Path.Combine(_root, "global.toml");
        internal string Project => Path.Combine(_root, "project.toml");

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
