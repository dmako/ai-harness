using AwesomeAssertions;
using Harness.Core.Agents;
using Xunit;

namespace Harness.Unit.Agents;

/// <summary>
/// Whether an agent client is installed (TASK-0239): its command found on PATH, with the Windows executable
/// extensions, or the HARNESS_*_COMMAND override taken instead; a missing one says how to make it available.
/// </summary>
public sealed class AgentAvailabilityTests
{
    private static Func<string, string?> Variables(Dictionary<string, string> values) =>
        name => values.GetValueOrDefault(name);

    [Fact]
    public void AClientOnPathIsFoundWithItsWindowsExtension()
    {
        string[] files = [@"C:\tools\claude.cmd", @"C:\bin\codex.exe"];
        var claude = AgentAvailability.Detect(
            AgentClients.Claude,
            Variables([]),
            @"C:\bin;C:\tools",
            windows: true,
            exists: files.Contains
        );
        (claude.Available, claude.Command, claude.Path, claude.Hint)
            .Should()
            .Be((true, "claude", @"C:\tools\claude.cmd", ""));
        AgentAvailability
            .Detect(AgentClients.Codex, Variables([]), @"C:\bin;C:\tools", windows: true, exists: files.Contains)
            .Path.Should()
            .Be(@"C:\bin\codex.exe");
    }

    [Fact]
    public void AMissingClientIsNotAvailableAndSaysHowToFixIt()
    {
        var codex = AgentAvailability.Detect(
            AgentClients.Codex,
            Variables([]),
            "/usr/bin:/opt/bin",
            windows: false,
            exists: _ => false
        );
        codex.Available.Should().BeFalse();
        codex.Path.Should().BeEmpty();
        codex.Label.Should().Be("Codex");
        codex.Hint.Should().Contain("Codex (codex) was not found").And.Contain("HARNESS_CODEX_COMMAND");
    }

    [Fact]
    public void TheOverrideVariableNamesTheExecutableInsteadOfTheClientsOwnName()
    {
        var variables = Variables(new() { ["HARNESS_CLAUDE_COMMAND"] = "/opt/agents/claude-wrapper" });
        var found = AgentAvailability.Detect(AgentClients.Claude, variables, "/usr/bin", windows: false, exists: path =>
            path is "/opt/agents/claude-wrapper"
        );
        (found.Available, found.Command).Should().Be((true, "/opt/agents/claude-wrapper"));
        AgentAvailability.Command(AgentClients.Claude, variables).Should().Be("/opt/agents/claude-wrapper");
        AgentAvailability.Override(AgentClients.Codex, variables).Should().BeNull();

        // the override is not looked for under the default name: a missing override leaves the client missing
        var missing = AgentAvailability.Detect(
            AgentClients.Claude,
            variables,
            "/usr/bin",
            windows: false,
            exists: path => path is "/usr/bin/claude"
        );
        missing.Available.Should().BeFalse();
        missing.Hint.Should().Contain("/opt/agents/claude-wrapper");
    }

    [Fact]
    public void EveryKnownClientIsAnsweredAndAnUnknownOneIsNeverAvailable()
    {
        AgentAvailability.Refresh();
        AgentAvailability.Current().Select(a => a.Client).Should().Equal(AgentClients.Claude, AgentClients.Codex);
        AgentAvailability.IsAvailable("gemini").Should().BeFalse();
        AgentAvailability.Current().Should().BeSameAs(AgentAvailability.Current(), "answers are kept for a while");
    }
}
