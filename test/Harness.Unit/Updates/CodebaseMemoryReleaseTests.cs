using AwesomeAssertions;
using Harness.Infrastructure.Updates;
using Xunit;

namespace Harness.Unit.Updates;

/// <summary>
/// codebase-memory-mcp's releases (TASK-0279): the version a server reports or its executable prints, compared with
/// the newest release known (never below the one harness was checked against), read from GitHub without waiting.
/// </summary>
public sealed class CodebaseMemoryReleaseTests : IDisposable
{
    private readonly TempFolder _global = new();
    private readonly FakeReleases _github = new();

    public void Dispose()
    {
        _global.Dispose();
        _github.Dispose();
    }

    [Theory]
    [InlineData("codebase-memory-mcp 0.12.1", "0.12.1")]
    [InlineData("codebase-memory-mcp 0.13.0\r\n", "0.13.0")]
    [InlineData("0.13.0", "0.13.0")]
    [InlineData("v0.11.0", "0.11.0")]
    [InlineData("codebase-memory-mcp 0.13.1-rc.1", "0.13.1-rc.1")]
    public void TheVersionIsReadFromServerInfoOrVersionOutput(string reported, string expected) =>
        CodebaseMemoryRelease.Version(reported)!.Text.Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("codebase-memory-mcp")]
    [InlineData("codebase-memory-mcp dev")]
    public void NoVersionIsNoVersion(string? reported) => CodebaseMemoryRelease.Version(reported).Should().BeNull();

    [Theory]
    [InlineData("codebase-memory-mcp 0.12.1")]
    [InlineData("codebase-memory-mcp 0.11.0")]
    [InlineData("codebase-memory-mcp 0.13.0-rc.1")]
    public void AVersionOlderThanTheKnownReleaseIsToldToUpdate(string reported)
    {
        var release = CodebaseMemoryRelease.Compare(reported)!;

        release.Latest.Should().Be(CodebaseMemoryRelease.Known);
        release.Installed.Should().Be(CodebaseMemoryRelease.Version(reported)!.Text);
        release
            .Url.ToString()
            .Should()
            .Be("https://github.com/DeusData/codebase-memory-mcp/releases/tag/v" + CodebaseMemoryRelease.Known);
        release.Detail.Should().Contain(release.Installed).And.Contain("0.13.0");
        release.Fix.Should().Contain(release.Url.ToString());
    }

    [Theory]
    [InlineData("codebase-memory-mcp 0.13.0")]
    [InlineData("codebase-memory-mcp 0.13.1")]
    [InlineData("codebase-memory-mcp 0.14.0")]
    [InlineData("codebase-memory-mcp dev")]
    [InlineData("")]
    public void AnUpToDateOrUnknownVersionHasNoNote(string reported) =>
        CodebaseMemoryRelease.Compare(reported).Should().BeNull();

    [Fact]
    public void ANewerReleaseOnGithubRaisesTheBarAndAnOlderOneDoesNotLowerIt()
    {
        var newer = new GithubRelease
        {
            TagName = "v0.14.0",
            HtmlUrl = new Uri("https://github.com/DeusData/codebase-memory-mcp/releases/tag/v0.14.0"),
        };

        var release = CodebaseMemoryRelease.Compare("codebase-memory-mcp 0.13.0", newer)!;
        release.Latest.Should().Be("0.14.0");
        release.Url.Should().Be(newer.HtmlUrl);
        CodebaseMemoryRelease.Compare("codebase-memory-mcp 0.14.0", newer).Should().BeNull();

        var older = new GithubRelease { TagName = "v0.12.1" };
        CodebaseMemoryRelease.Compare("codebase-memory-mcp 0.12.1", older)!.Latest.Should().Be("0.13.0");
    }

    [Fact]
    public async Task TheCheckNeverWaitsForGithubAndUsesItsAnswerOnceKept()
    {
        _github.Answer(
            FakeReleases.Api,
            """
            [
              { "tag_name": "v0.14.0-rc.1", "prerelease": true, "html_url": "https://github.test/cbm/releases/tag/v0.14.0-rc.1" },
              { "tag_name": "v0.14.0", "html_url": "https://github.test/cbm/releases/tag/v0.14.0" },
              { "tag_name": "v0.13.0", "html_url": "https://github.test/cbm/releases/tag/v0.13.0" }
            ]
            """
        );
        var options = _github.Options();

        // nothing kept yet: the known release answers, and GitHub is asked in the background
        CodebaseMemoryRelease.Check("0.13.0", _global.Path, ask: true, options).Should().BeNull();
        var kept = Path.Combine(_global.Path, CodebaseMemoryRelease.CacheName);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!File.Exists(kept) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        File.Exists(kept).Should().BeTrue("the background check keeps GitHub's answer");
        var release = CodebaseMemoryRelease.Check("0.13.0", _global.Path, ask: true, options)!;
        release.Latest.Should().Be("0.14.0", "a prerelease is not offered");
        release.Url.ToString().Should().Be("https://github.test/cbm/releases/tag/v0.14.0");
        _github.Requests.Should().ContainSingle("a kept answer is not due again within a day");
        File.Exists(Path.Combine(_global.Path, "update-check.json")).Should().BeFalse("harness's own check is apart");
    }

    [Fact]
    public void WithoutAskingGithubIsNeverAskedAndTheKnownReleaseAnswers()
    {
        var release = CodebaseMemoryRelease.Check(
            "codebase-memory-mcp 0.12.1",
            _global.Path,
            ask: false,
            _github.Options()
        )!;

        release.Latest.Should().Be(CodebaseMemoryRelease.Known);
        _github.Requests.Should().BeEmpty();
        CodebaseMemoryRelease
            .Check("0.12.1", _global.Path, ask: true, new UpdateOptions { Offline = true })!
            .Latest.Should()
            .Be(CodebaseMemoryRelease.Known, "HARNESS_UPDATE_OFFLINE never asks GitHub");
    }
}
