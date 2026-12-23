using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Providers;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>
/// The codebase-memory-runtime check's decisions (TASK-0282) against a stand-in for the machine's groups, ACLs and
/// environment, so no test needs Codex or changes an ACL.
/// </summary>
public sealed class CodebaseMemoryRuntimeTests
{
    private static readonly string Base = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cbm-runtime-tests"));
    private static readonly string ProfileDir = Path.Combine(Base, "Users", "me");
    private static readonly string LocalDir = Path.Combine(ProfileDir, "AppData", "Local");
    private static readonly string Runtime = Path.Combine(Base, "cbmrt");

    private sealed class FakeSecurity : IRuntimeSecurity
    {
        public bool IsWindows { get; init; } = true;
        public bool Group { get; init; }
        public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase) { Base, ProfileDir, LocalDir };
        public Dictionary<string, string> Grants { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Path, bool Ancestor)> Asked { get; } = [];

        public string? Environment(string name) => Variables.GetValueOrDefault(name);

        public bool GroupExists(string name) => Group && name == CodebaseMemoryRuntimeCheck.SandboxGroup;

        public bool DirectoryExists(string path) => Folders.Contains(path);

        public IReadOnlyList<string> Writers(string path, bool ancestor)
        {
            Asked.Add((path, ancestor));
            return Grants.TryGetValue(path, out var principal) ? [principal] : [];
        }

        public string LocalAppData => LocalDir;
        public string Profile => ProfileDir;
    }

    private static Dictionary<string, ProviderConfiguration> Providers(Dictionary<string, string>? env = null)
    {
        var provider = new ProviderConfiguration { Type = "mcp", Command = "codebase-memory-mcp" };
        foreach (var (key, value) in env ?? [])
        {
            provider.Env[key] = value;
        }

        return new(StringComparer.Ordinal) { ["codebase-memory"] = provider };
    }

    private static HealthCheck? Check(
        FakeSecurity security,
        Dictionary<string, ProviderConfiguration>? providers = null
    ) => CodebaseMemoryRuntimeCheck.Check(providers ?? Providers(), security, Base);

    [Fact]
    public void WithTheSandboxGroupAndNoVariableItWarnsWithTheExplanationAndTheSteps()
    {
        var check = Check(new() { Group = true });

        check.Should().NotBeNull();
        check.Name.Should().Be("codebase-memory-runtime");
        check.Level.Should().Be("warn");
        check
            .Detail.Should()
            .Contain("CodexSandboxUsers")
            .And.Contain("CBM_RUNTIME_DIR is not set")
            .And.Contain("CBM_CACHE_DIR alone does not help")
            .And.Contain("https://github.com/DeusData/codebase-memory-mcp/issues/2023");
        check
            .Fix.Should()
            .Contain("PowerShell")
            .And.Contain("New-Item -ItemType Directory")
            .And.Contain("/inheritance:r")
            .And.Contain("SetEnvironmentVariable('CBM_RUNTIME_DIR'")
            .And.Contain("restart")
            .And.Contain("issues/2023");
        HarnessFix.Fixable(check).Should().BeFalse("harness never changes ACLs or the environment itself");
    }

    [Fact]
    public void AnOwnerOnlyRuntimeFolderPasses()
    {
        var security = new FakeSecurity { Group = true };
        security.Folders.Add(Runtime);
        security.Variables["CBM_RUNTIME_DIR"] = Runtime;

        var check = Check(security);

        check!.Level.Should().Be("ok");
        check.Detail.Should().Contain(Runtime);
        security.Asked.Should().Contain((Runtime, false)).And.Contain((Base, true), "its parents are checked too");
    }

    [Fact]
    public void AMissingRuntimeFolderWarnsAndNamesIt()
    {
        var security = new FakeSecurity { Group = true };
        security.Variables["CBM_RUNTIME_DIR"] = Runtime;

        var check = Check(security);

        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain($"'{Runtime}', which does not exist");
    }

    [Fact]
    public void ARuntimeFolderGrantingWriteAccessToAnotherPrincipalWarnsAndNamesBoth()
    {
        var security = new FakeSecurity { Group = true };
        security.Folders.Add(Runtime);
        security.Variables["CBM_RUNTIME_DIR"] = Runtime;
        security.Grants[Runtime] = @"MACHINE\CodexSandboxUsers";

        var check = Check(security);

        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain($"'{Runtime}' grants write access to MACHINE\\CodexSandboxUsers");
    }

    [Fact]
    public void AParentGrantingWriteAccessToAnotherPrincipalWarnsAndNamesTheParent()
    {
        var security = new FakeSecurity { Group = true };
        security.Folders.Add(Runtime);
        security.Variables["CBM_RUNTIME_DIR"] = Runtime;
        security.Grants[Base] = "S-1-15-2-1";

        var check = Check(security);

        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain($"'{Base}' grants write access to S-1-15-2-1");
    }

    [Fact]
    public void TheProvidersEnvBlockWinsOverTheProcessEnvironment()
    {
        var security = new FakeSecurity { Group = true };
        security.Folders.Add(Runtime);
        security.Variables["CBM_RUNTIME_DIR"] = Path.Combine(Base, "missing");

        Check(security, Providers(new() { ["CBM_RUNTIME_DIR"] = Runtime }))!.Level.Should().Be("ok");
        Check(security, Providers(new() { ["CBM_RUNTIME_DIR"] = "{root}" }))!
            .Detail.Should()
            .Contain($"'{Base}'", "the root placeholder is the project root");
    }

    [Fact]
    public void AForeignWriteGrantOnTheProfileChainShowsTheSandboxWithoutItsGroup()
    {
        var security = new FakeSecurity();
        security.Grants[ProfileDir] = @"MACHINE\CodexSandboxUsers";

        var check = Check(security);

        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain($"'{ProfileDir}' grants write access to MACHINE\\CodexSandboxUsers");
        security.Asked.Should().Contain((LocalDir, false)).And.Contain((ProfileDir, true));
        security.Asked.Should().NotContain(asked => asked.Path == Base, "the chain stops at the profile");
    }

    [Fact]
    public void ItIsSkippedWithoutTheSandboxOffWindowsOrWithoutTheProvider()
    {
        Check(new()).Should().BeNull("no CodexSandboxUsers group and no foreign grant on the profile chain");
        Check(new() { Group = true, IsWindows = false }).Should().BeNull("only Windows has the problem");
        Check(new() { Group = true }, new(StringComparer.Ordinal)).Should().BeNull("no codebase-memory provider");
        var disabled = Providers();
        disabled["codebase-memory"].Enabled = false;
        Check(new() { Group = true }, disabled).Should().BeNull("its provider is disabled");
    }

    [Theory]
    [InlineData(
        "codebase-memory: start: The server shut down unexpectedly.\nstderr (last lines):\nerror: secure CLI coordination could not be created"
    )]
    [InlineData(
        "level=error msg=\"C:\\Users\\me\\AppData grants mutation rights (FILE_WRITE_DATA) to untrusted identity S-1-5-21-1-2-3-1009\""
    )]
    [InlineData("SECURE CLI COORDINATION COULD NOT BE CREATED")]
    public void TheSecureCoordinationErrorIsRecognizedAndExplained(string message)
    {
        CodebaseMemoryRuntime.Recognizes(message).Should().BeTrue();
        CodebaseMemoryRuntime
            .HintFor(message, "generic")
            .Should()
            .Contain("CBM_RUNTIME_DIR")
            .And.Contain("CBM_CACHE_DIR alone does not help")
            .And.Contain("issues/2023");
        CodebaseMemoryRuntime
            .Explain(new("unavailable", message, "check that the configured command starts"))
            .Fix.Should()
            .Be(CodebaseMemoryRuntime.Hint);
        HarnessFix.Command(CodebaseMemoryRuntime.Hint).Should().BeNull("the hint is not a command harness runs");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("codebase-memory: start: provider process exited")]
    [InlineData("to untrusted identity grants mutation rights")]
    public void OtherErrorsKeepTheirGenericHint(string? message)
    {
        CodebaseMemoryRuntime.Recognizes(message).Should().BeFalse();
        CodebaseMemoryRuntime.HintFor(message, "generic").Should().Be("generic");
        CodebaseMemoryRuntime.Explain(new("unavailable", message, "generic")).Fix.Should().Be("generic");
    }
}
