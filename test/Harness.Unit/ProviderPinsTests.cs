using AwesomeAssertions;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Tools;
using Xunit;

namespace Harness.Unit;

/// <summary>
/// Provider versions pinned through dnx: what harness pins, how migrate moves a pin harness wrote and keeps one the
/// user chose, and how harness ui's Update pins a version.
/// </summary>
public sealed class ProviderPinsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string RoslynDefault => ProviderPins.DefaultOf("Darylmcd.RoslynMcp");

    [Fact]
    public void HarnessPinsThePacksVersionAndTheNugetServerItWrites()
    {
        RoslynDefault.Should().Be("5.5.0");
        ProviderPins.DefaultOf("DimonSmart.NugetMcpServer").Should().Be(ProviderPins.NugetMcpServerVersion);
        ProviderPins.DefaultOf("Some.Other").Should().BeEmpty();
        ProviderPins.IsHarnessDefault("Darylmcd.RoslynMcp", "5.3.0").Should().BeTrue("5.3.0 was the pack's version");
        ProviderPins.IsHarnessDefault("darylmcd.roslynmcp", "5.5.0").Should().BeTrue();
        ProviderPins.IsHarnessDefault("Darylmcd.RoslynMcp", "5.4.1").Should().BeTrue("5.4.1 was the pack's version");
        ProviderPins.IsHarnessDefault("Darylmcd.RoslynMcp", "5.2.0").Should().BeFalse();
    }

    [Fact]
    public void APinIsAPackageAtAVersionInTheArgsOfDnx()
    {
        var pin = ProviderPins.Of(
            "nuget",
            new() { Command = @"C:\Program Files\dotnet\dnx.cmd", Args = ["--yes", "DimonSmart.NugetMcpServer@1.1.10", "--", "x@1.0"] }
        )!;
        (pin.Package, pin.Version, pin.Index, pin.Default).Should().Be(("DimonSmart.NugetMcpServer", "1.1.10", 1, ProviderPins.NugetMcpServerVersion));
        ProviderPins.Of("tool", new() { Command = "roslynmcp", Args = ["Darylmcd.RoslynMcp@5.3.0"] }).Should().BeNull("not started through dnx");
        ProviderPins.Of("tool", new() { Command = "dnx", Args = ["Darylmcd.RoslynMcp", "--yes"] }).Should().BeNull("no version");
        ProviderPins.Of("tool", new() { Command = "dnx", Args = ["--", "Darylmcd.RoslynMcp@5.3.0"] }).Should().BeNull("an argument of the server");
        ProviderPins.WithVersion(["--yes", "DimonSmart.NugetMcpServer@1.1.10"], pin, "1.2.0").Should().Equal("--yes", "DimonSmart.NugetMcpServer@1.2.0");
    }

    [Fact]
    public void MigrateMovesAPinHarnessWroteAndKeepsOneTheUserChose()
    {
        var text = """
            # my providers
            [providers.roslyn-backed-mcp]      # compiler-exact C# callers
            command = "dnx"
            args = ["Darylmcd.RoslynMcp@5.3.0", "--yes", "--source", "https://api.nuget.org/v3/index.json"]
            timeout_ms = 600000

            [providers.roslyn-old]
            pack = "roslyn-backed-mcp"
            args = ["Darylmcd.RoslynMcp@5.2.0", "--yes"]

            [providers.nuget]
            command = "dnx"
            args = ["DimonSmart.NugetMcpServer@1.1.10", "--yes"]

            [providers.ripwire]
            command = "/opt/ripwire"
            """.ReplaceLineEndings("\n");

        var update = ProviderPins.Update(text);

        update.Problem.Should().BeEmpty();
        update.Moved.Select(move => (move.Pin.Provider, move.Pin.Version, move.To)).Should().Equal(("roslyn-backed-mcp", "5.3.0", RoslynDefault));
        update.Kept.Select(pin => (pin.Provider, pin.Version, pin.Default)).Should().Equal(("roslyn-old", "5.2.0", RoslynDefault));
        update.Text.Should().Be(
            text.Replace(
                "args = [\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\", \"--source\", \"https://api.nuget.org/v3/index.json\"]",
                $"args = [\"Darylmcd.RoslynMcp@{RoslynDefault}\", \"--yes\", \"--source\", \"https://api.nuget.org/v3/index.json\"]",
                StringComparison.Ordinal
            ),
            "only the pin changes: comments, other keys and other tables stay as written"
        );
        ProviderPins.Update(update.Text).Changed.Should().BeFalse("a second run has nothing to move");
        ProviderPins.Update("not [ toml").Moved.Should().BeEmpty();
    }

    [Fact]
    public async Task ADryRunSaysWhatMovesAndWritesNothing()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "config.toml");
        var text = "[providers.roslyn-backed-mcp]\ncommand = \"dnx\"\nargs = [\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\"]\n";
        await File.WriteAllTextAsync(path, text, Token);

        var planned = await ProviderPins.UpdateFileAsync(path, dryRun: true, Token);
        planned.Moved.Should().ContainSingle();
        (await File.ReadAllTextAsync(path, Token)).Should().Be(text);

        var written = await ProviderPins.UpdateFileAsync(path, dryRun: false, Token);
        written.Moved.Should().ContainSingle();
        (await File.ReadAllTextAsync(path, Token)).Should().Contain($"Darylmcd.RoslynMcp@{RoslynDefault}");
        (await ProviderPins.UpdateFileAsync(Path.Combine(directory.Path, "missing.toml"), false, Token)).Changed.Should().BeFalse();
    }

    [Fact]
    public async Task UpdatePinsAVersionWhereTheArgsAreOrAddsThemOverThePack()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "config.toml");
        await File.WriteAllTextAsync(path, "[providers.roslyn-backed-mcp]\ntimeout_ms = 600000\n", Token);

        var (changed, pin) = await ProviderPins.SetVersionAsync(path, "roslyn-backed-mcp", "9.9.9", Token);

        changed.Should().BeTrue();
        pin.Version.Should().Be(RoslynDefault, "it came from the pack");
        (await File.ReadAllTextAsync(path, Token)).Should().Be(
            "[providers.roslyn-backed-mcp]\ntimeout_ms = 600000\nargs = [\"Darylmcd.RoslynMcp@9.9.9\", \"--yes\"]\n"
        );
        ConfigurationLoader.LoadFiles(path, "").Value.Providers["roslyn-backed-mcp"].Args.Should().Equal("Darylmcd.RoslynMcp@9.9.9", "--yes");

        (await ProviderPins.SetVersionAsync(path, "roslyn-backed-mcp", "9.9.9", Token)).Changed.Should().BeFalse();
        var later = await ProviderPins.SetVersionAsync(path, "roslyn-backed-mcp", "10.0.0", Token);
        later.Pin.Version.Should().Be("9.9.9");
        (await File.ReadAllTextAsync(path, Token)).Should().Contain("args = [\"Darylmcd.RoslynMcp@10.0.0\", \"--yes\"]").And.NotContain("9.9.9");

        await File.WriteAllTextAsync(path, "[providers.ripwire]\ncommand = \"/opt/ripwire\"\n", Token);
        await FluentActions
            .Awaiting(() => ProviderPins.SetVersionAsync(path, "ripwire", "1.0.0", Token))
            .Should()
            .ThrowAsync<InvalidOperationException>();
        await FluentActions
            .Awaiting(() => ProviderPins.SetVersionAsync(path, "roslyn-backed-mcp", "not a version", Token))
            .Should()
            .ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void MachineToolsListsAPinnedProviderWithItsPackageAndVersion()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "config.toml");
        File.WriteAllText(
            path,
            "[providers.roslyn-backed-mcp]\ncommand = \"dnx\"\nargs = [\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\"]\n\n[providers.nuget]\nenabled = false\ncommand = \"dnx\"\nargs = [\"DimonSmart.NugetMcpServer@1.1.10\", \"--yes\"]\n"
        );
        var providers = ConfigurationLoader.LoadFiles(path, "").Value.Providers;

        var tools = MachineTools.Detect(
            providers,
            new Harness.Infrastructure.Clients.ClientConfiguration(Harness.Infrastructure.Clients.ClientPaths.Current()),
            new Harness.Core.Providers.ToolLocator()
        );

        var roslyn = tools.Single(tool => tool.Name == "roslyn-backed-mcp");
        (roslyn.Kind, roslyn.State, roslyn.Table, roslyn.Pin!.Package, roslyn.Pin.Version, roslyn.Pin.BehindDefault)
            .Should()
            .Be((MachineTools.Provider, MachineTools.Configured, "roslyn-backed-mcp", "Darylmcd.RoslynMcp", "5.3.0", true));
        roslyn.Detail.Should().StartWith("[providers.roslyn-backed-mcp] starts Darylmcd.RoslynMcp 5.3.0 through ");
        var nuget = tools.Single(tool => tool.Name == "nuget");
        (nuget.State, nuget.On, nuget.Pin!.Version).Should().Be((MachineTools.Off, false, "1.1.10"));
    }

    [Fact]
    public void TheUpdateSummarySaysWhichProvidersMovedAndWhichWereKept()
    {
        var json = """
            {"machine":{"items":[{"kind":"provider","target":"config.toml","state":"updated","detail":"[providers.roslyn-backed-mcp] Darylmcd.RoslynMcp 5.4.1 to 5.5.0"}]},
             "projects":[{"items":[{"kind":"provider","target":"repo/.harness/config.toml","state":"kept","detail":"[providers.r] pins Darylmcd.RoslynMcp 5.2.0, chosen by you"}]}]}
            """;

        Harness.Cli.UpdateCommand.ProviderLines(json).Should().Equal(
            "Provider moved: config.toml: [providers.roslyn-backed-mcp] Darylmcd.RoslynMcp 5.4.1 to 5.5.0",
            "Provider kept: repo/.harness/config.toml: [providers.r] pins Darylmcd.RoslynMcp 5.2.0, chosen by you"
        );
        Harness.Cli.UpdateCommand.ProviderLines("""{"machine":{"items":[]},"projects":[]}""").Should().Equal("Provider versions: up to date.");
        Harness.Cli.UpdateCommand.ProviderLines("Usage: harness [command]").Should().BeNull("an older harness without --providers");
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("harness-pins-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
