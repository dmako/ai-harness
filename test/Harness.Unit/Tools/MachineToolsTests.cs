using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Tools;
using Xunit;

namespace Harness.Unit.Tools;

public sealed class MachineToolsTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "harness-tools-" + Guid.NewGuid().ToString("N")
    );

    public MachineToolsTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ClientConfiguration Clients =>
        new(
            new ClientPaths(
                _directory,
                Path.Combine(_directory, ".claude.json"),
                Path.Combine(_directory, "codex.toml")
            )
        );

    private string Global => Path.Combine(_directory, "config.toml");

    private static ToolLocator On(params string[] files) =>
        new("/bin:/opt/bin", windows: false, exists: files.Select(f => "/bin/" + f).ToHashSet().Contains);

    private static Dictionary<string, ProviderConfiguration> None => new(StringComparer.Ordinal);

    [Fact]
    public void TheLocatorTakesAConfiguredPathOrTheFirstNameOnPathWithWindowsExtensions()
    {
        var windows = new ToolLocator(
            @"C:\a;C:\b\",
            windows: true,
            exists: new HashSet<string>([@"C:\b\fdfind.cmd", @"D:\rg.exe"]).Contains
        );
        windows.Find("", "fd", "fdfind").Should().Be(@"C:\b\fdfind.cmd");
        windows.Find(@"D:\rg.exe", "rg").Should().Be(@"D:\rg.exe");
        windows.Find("", "rg").Should().BeEmpty();
        On("claude").Find("", "claude").Should().Be("/bin/claude");
        On("claude").Find("/elsewhere/claude", "claude").Should().BeEmpty();
    }

    [Fact]
    public void NothingInstalledIsMissingWithAHintAndNothingToSetUp()
    {
        var tools = MachineTools.Detect(None, Clients, On(), "linux");

        tools.Select(t => t.Name).Should().Equal(MachineTools.Names);
        tools.Should().OnlyContain(t => t.State == MachineTools.Missing && !t.CanSetUp && t.Hint != null);
        tools.Single(t => t.Name == "rg").Hint.Should().Contain("apt install ripgrep");
        tools.Single(t => t.Name == "claude-code").Hint.Should().Be("npm install -g @anthropic-ai/claude-code");
    }

    [Fact]
    public void DetectedButNotSetUpIsAvailableAndConfiguredOnesSayWhere()
    {
        File.WriteAllText(
            Path.Combine(_directory, "codex.toml"),
            """
            [mcp_servers.harness]
            command = "harness"
            args = ["mcp"]
            """
        );
        var providers = new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal)
        {
            ["codebase-memory"] = new() { Type = "mcp", Command = "/bin/codebase-memory-mcp" },
        };

        var tools = MachineTools
            .Detect(providers, Clients, On("claude", "ripwire", "rg", "codebase-memory-mcp"), "linux")
            .ToDictionary(t => t.Name);

        tools["claude-code"].State.Should().Be(MachineTools.Available);
        tools["claude-code"].CanSetUp.Should().BeTrue();
        tools["claude-code"].Path.Should().Be("/bin/claude");
        tools["claude-code"].Hint.Should().BeNull();
        tools["codex"].State.Should().Be(MachineTools.Configured);
        tools["codex"].Detail.Should().Contain("codex.toml");
        tools["ripwire"].State.Should().Be(MachineTools.Available);
        tools["ripwire"].Kind.Should().Be(MachineTools.Provider);
        tools["codebase-memory"].State.Should().Be(MachineTools.Configured);
        tools["codebase-memory"].CanSetUp.Should().BeFalse();
        tools["rg"].State.Should().Be(MachineTools.Configured);
        tools["rg"].Detail.Should().Contain("the built-in search uses it");
        tools["fd"].State.Should().Be(MachineTools.Missing);
    }

    [Fact]
    public void ASwitchedOffProviderOrSearchCanBeSwitchedBackOn()
    {
        var providers = new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal)
        {
            ["code"] = new() { Pack = "ripwire", Enabled = false },
            ["search"] = new() { Type = SearchTools.ProviderType, Enabled = false },
        };

        var tools = MachineTools.Detect(providers, Clients, On("ripwire", "rg"), "linux").ToDictionary(t => t.Name);

        tools["ripwire"].State.Should().Be(MachineTools.Off);
        tools["ripwire"].Detail.Should().Be("[providers.code] enabled = false");
        tools["ripwire"].CanSetUp.Should().BeTrue();
        tools["rg"].State.Should().Be(MachineTools.Off);
        tools["rg"].CanSetUp.Should().BeTrue();
        tools["fd"].CanSetUp.Should().BeFalse();
    }

    [Fact]
    public async Task SettingUpAProviderWritesItsTableToTheGlobalConfig()
    {
        await File.WriteAllTextAsync(Global, "[log]\nlevel = \"info\"\n", Token);
        var ripwire = MachineTools.Detect(None, Clients, On("ripwire"), "linux").Single(t => t.Name == "ripwire");

        var result = await MachineTools.SetUpAsync(ripwire, Global, Clients, new("harness", ["mcp"]), Token);

        result.Changed.Should().BeTrue();
        (await File.ReadAllTextAsync(Global, Token))
            .Should()
            .StartWith("[log]\nlevel = \"info\"\n")
            .And.Contain("[providers.ripwire]\ncommand = \"/bin/ripwire\"");
        var loaded = ConfigurationLoader.LoadFiles(Global, "").Value.Providers;
        loaded["ripwire"].Command.Should().Be("/bin/ripwire");
        loaded["ripwire"].Capabilities.Should().ContainKey("code.symbol_search");
        MachineTools
            .Detect(loaded, Clients, On("ripwire"), "linux")
            .Single(t => t.Name == "ripwire")
            .State.Should()
            .Be(MachineTools.Configured);
    }

    [Fact]
    public async Task SettingUpAClientAddsTheHarnessServerToItsUserConfiguration()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, ".claude.json"), "{}", Token);
        var claude = MachineTools.Detect(None, Clients, On("claude"), "linux").Single(t => t.Name == "claude-code");

        var result = await MachineTools.SetUpAsync(claude, Global, Clients, new("/bin/harness", ["mcp"]), Token);

        result.Changed.Should().BeTrue();
        result.Message.Should().Contain("restart");
        var tool = MachineTools.Detect(None, Clients, On("claude"), "linux").Single(t => t.Name == "claude-code");
        tool.State.Should().Be(MachineTools.Configured);
        File.Exists(Global).Should().BeFalse();
    }

    [Fact]
    public async Task AMissingOrConfiguredToolIsNotSetUp()
    {
        var missing = MachineTools.Detect(None, Clients, On(), "linux").Single(t => t.Name == "ripwire");

        var act = () => MachineTools.SetUpAsync(missing, Global, Clients, new("harness", ["mcp"]), Token);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("ripwire is not installed*");
        File.Exists(Global).Should().BeFalse();
    }

    [Fact]
    public async Task ARemovedPackStillConfiguredIsListedBrokenAndSwitchesOffAndOnLikeAnyProvider()
    {
        await File.WriteAllTextAsync(
            Global,
            "[providers.graphify-csharp]\ncommand = \"/bin/harness-graphify\"\n",
            Token
        );
        var providers = ConfigurationLoader.LoadFiles(Global, "").Value.Providers;

        var tools = MachineTools.Detect(providers, Clients, On(), "linux");

        string[] names = [.. MachineTools.Names, "graphify-csharp"];
        tools.Select(t => t.Name).Should().Equal(names);
        var broken = tools.Single(t => t.Name == "graphify-csharp");
        broken.State.Should().Be(MachineTools.Broken);
        broken.Kind.Should().Be(MachineTools.Provider);
        broken.Detail.Should().Be("[providers.graphify-csharp]: the graphify-csharp pack was removed");
        broken.Hint.Should().Contain("roslyn-backed-mcp");
        broken.CanSetUp.Should().BeTrue();
        broken.On.Should().BeTrue("it is switched on, though it cannot run");

        var result = await MachineTools.SwitchAsync(broken, false, Global, Clients, new("harness", ["mcp"]), Token);

        result.Changed.Should().BeTrue();
        (await File.ReadAllTextAsync(Global, Token)).Should().Contain("enabled = false");
        var off = Detect().Single(t => t.Name == "graphify-csharp");
        off.State.Should().Be(MachineTools.Off, "it is still there, only switched off");
        off.On.Should().BeFalse();

        await MachineTools.SwitchAsync(off, true, Global, Clients, new("harness", ["mcp"]), Token);

        Detect().Single(t => t.Name == "graphify-csharp").State.Should().Be(MachineTools.Broken);
    }

    [Fact]
    public async Task AProviderSwitchesOffAndOnWhateverItsStateAndOnlyDetectedIsSetUp()
    {
        await File.WriteAllTextAsync(
            Global,
            "[providers.code]\npack = \"ripwire\"\ncommand = \"/bin/ripwire\"\n",
            Token
        );
        var ripwire = Detect(On("ripwire", "codebase-memory-mcp")).Single(t => t.Name == "ripwire");
        ripwire.State.Should().Be(MachineTools.Configured);
        ripwire.Table.Should().Be("code");

        await MachineTools.SwitchAsync(ripwire, false, Global, Clients, new("harness", ["mcp"]), Token);

        var off = Detect(On("ripwire", "codebase-memory-mcp")).ToDictionary(t => t.Name);
        off["ripwire"].State.Should().Be(MachineTools.Off);
        (await File.ReadAllTextAsync(Global, Token))
            .Should()
            .Contain("[providers.code]")
            .And.Contain("enabled = false");

        await MachineTools.SwitchAsync(off["ripwire"], true, Global, Clients, new("harness", ["mcp"]), Token);
        await MachineTools.SwitchAsync(off["codebase-memory"], true, Global, Clients, new("harness", ["mcp"]), Token);

        var on = Detect(On("ripwire", "codebase-memory-mcp")).ToDictionary(t => t.Name);
        on["ripwire"].State.Should().Be(MachineTools.Configured);
        on["codebase-memory"].State.Should().Be(MachineTools.Configured, "switching on one only detected sets it up");
        on["codebase-memory"].Table.Should().Be("codebase-memory");
    }

    [Fact]
    public async Task AMissingProviderOrAToolThatIsNotAProviderIsNotSwitched()
    {
        var tools = Detect(On("claude")).ToDictionary(t => t.Name);

        var missing = () =>
            MachineTools.SwitchAsync(tools["ripwire"], true, Global, Clients, new("harness", ["mcp"]), Token);
        var client = () =>
            MachineTools.SwitchAsync(tools["claude-code"], true, Global, Clients, new("harness", ["mcp"]), Token);

        (await missing.Should().ThrowAsync<InvalidOperationException>()).WithMessage("ripwire is not installed*");
        (await client.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not a provider*");
        File.Exists(Global).Should().BeFalse();
    }

    [Fact]
    public async Task RoslynBackedMcpIsOfferedWithDnxAndSwitchingItOnLoadsThePinnedPack()
    {
        var available = Detect(On("dnx")).Single(t => t.Name == MachineTools.Roslyn);
        (available.Title, available.State, available.Path)
            .Should()
            .Be(("Roslyn-Backed-MCP", MachineTools.Available, "/bin/dnx"));
        (available.CanSetUp, available.On, available.Table).Should().Be((true, false, null));

        await MachineTools.SwitchAsync(available, true, Global, Clients, new("harness", ["mcp"]), Token);

        var text = await File.ReadAllTextAsync(Global, Token);
        text.Should().EndWith("[providers.roslyn-backed-mcp]\nenabled = true\n");
        var table = ConfigurationLoader.LoadFiles(Global, "").Value.Providers[MachineTools.Roslyn];
        table.Command.Should().Be("dnx");
        table.Args.Should().Equal("Darylmcd.RoslynMcp@" + ProviderPins.DefaultOf("Darylmcd.RoslynMcp"), "--yes");
        table.Mutations.Should().NotBeNull();
        var on = Detect(On("dnx")).Single(t => t.Name == MachineTools.Roslyn);
        (on.State, on.Table).Should().Be((MachineTools.Configured, MachineTools.Roslyn));
        on.Pin!.Version.Should().Be(ProviderPins.DefaultOf("Darylmcd.RoslynMcp"));
        on.Detail.Should().Contain("through /bin/dnx");
    }

    [Fact]
    public async Task RoslynBackedMcpWithoutDnxIsMissingAndNotSwitched()
    {
        var missing = Detect().Single(t => t.Name == MachineTools.Roslyn);
        (missing.State, missing.CanSetUp).Should().Be((MachineTools.Missing, false));
        missing.Hint.Should().Contain(".NET SDK (10 or later)");
        var on = () => MachineTools.SwitchAsync(missing, true, Global, Clients, new("harness", ["mcp"]), Token);
        (await on.Should().ThrowAsync<InvalidOperationException>()).WithMessage("Roslyn-Backed-MCP is not installed*");

        await File.WriteAllTextAsync(Global, "[providers.roslyn-backed-mcp]\nenabled = false\n", Token);
        var off = Detect().Single(t => t.Name == MachineTools.Roslyn);
        (off.State, off.CanSetUp).Should().Be((MachineTools.Missing, false), "switching it on would start nothing");
    }

    [Fact]
    public async Task ASwitchedOffRoslynTableChangesOnlyItsEnabledKey()
    {
        const string Before =
            "# mine\n[providers.roslyn-backed-mcp] # compiler\nenabled = false # for now\n"
            + "memory_mb = 4096 # big\n\n[log]\nlevel = \"info\"\n";
        await File.WriteAllTextAsync(Global, Before, Token);
        var off = Detect(On("dnx")).Single(t => t.Name == MachineTools.Roslyn);
        off.State.Should().Be(MachineTools.Off);

        await MachineTools.SwitchAsync(off, true, Global, Clients, new("harness", ["mcp"]), Token);

        (await File.ReadAllTextAsync(Global, Token))
            .Should()
            .Be(Before.Replace("enabled = false # for now", "enabled = true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AUsersTableOfTheRoslynPackUnderAnotherNameIsListedOnce()
    {
        await File.WriteAllTextAsync(Global, "[providers.roslyn]\npack = \"roslyn-backed-mcp\"\n", Token);

        var tools = Detect(On("dnx"));

        tools.Select(t => t.Name).Should().Equal(MachineTools.Names);
        var roslyn = tools.Single(t => t.Name == MachineTools.Roslyn);
        (roslyn.State, roslyn.Table).Should().Be((MachineTools.Configured, "roslyn"));

        // a second table of the pack keeps its own row, by its table
        await File.AppendAllTextAsync(Global, "\n[providers.other]\npack = \"roslyn-backed-mcp\"\n", Token);
        Detect(On("dnx")).Select(t => t.Table).Where(t => t is not null).Should().Equal("other", "roslyn");
    }

    private IReadOnlyList<MachineTool> Detect(ToolLocator? locator = null) =>
        MachineTools.Detect(
            File.Exists(Global) ? ConfigurationLoader.LoadFiles(Global, "").Value.Providers : None,
            Clients,
            locator ?? On(),
            "linux"
        );
}
