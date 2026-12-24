using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Unit.Projects;

/// <summary>Change coupling without a Git repository; CouplingProcessTests covers it with one.</summary>
public sealed class ChangeCouplingSessionTests
{
    private const string Unknown =
        "no Git history and no provider offers arch.change_coupling (ripwire does): partners are unknown";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<ChangeCouplingReport> AskAsync(ChangeCouplingRequest request)
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-" + Guid.NewGuid().ToString("N"));
        var location = new ProjectLocation(
            root,
            root,
            Path.Combine(root, "harness.db"),
            null,
            ConfigurationLoader.LoadFiles(root, root)
        );
        await using var session = new HarnessStateSession(
            location,
            new(Path.Combine(root, "projects.json")),
            new("test", "", "test", "test")
        );
        return await session.ChangeCouplingAsync(request, null, Token);
    }

    [Fact]
    public async Task AFileWithoutHistoryOrProviderHasUnknownPartners()
    {
        var report = await AskAsync(new(File: "./a.cs", Check: true));

        report.Should().Be(new ChangeCouplingReport { Note = Unknown });
    }

    [Fact]
    public async Task ACheckOfNamedFilesWithoutHistoryLeavesNothingOut()
    {
        var report = await AskAsync(new(Check: true, Files: ["b.cs"]));

        report.Changed.Should().Equal("b.cs");
        report.Missing.Should().BeNull();
        report.Note.Should().Be(Unknown + "; no usual partner is left out");
    }

    [Theory]
    [InlineData(true, "not a Git repository: name the changed files")]
    [InlineData(false, "hotspots need a Git repository")]
    public async Task WhatNeedsGitSaysSo(bool check, string message)
    {
        var ask = () => AskAsync(new(Check: check, Files: []));

        (await ask.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage(message);
    }
}
