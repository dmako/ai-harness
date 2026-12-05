using System.Net;
using AwesomeAssertions;
using Harness.Infrastructure.Updates;
using Xunit;

namespace Harness.Unit.Updates;

/// <summary>
/// The release check (TASK-0004): versions ordered as Semantic Versioning orders them, the newest release chosen from
/// GitHub's answer (prereleases only when asked for), the answer kept for a day and a failure never thrown.
/// </summary>
public sealed class UpdateCheckTests : IDisposable
{
    /// <summary>GitHub's releases list, cut to the fields harness reads plus a few it does not.</summary>
    private const string Releases = """
        [
          {
            "url": "https://api.github.com/repos/dmako/ai-harness/releases/3",
            "html_url": "https://github.com/dmako/ai-harness/releases/tag/v0.14.0-preview.1",
            "tag_name": "v0.14.0-preview.1",
            "name": "Harness 0.14.0-preview.1",
            "draft": false,
            "prerelease": true,
            "published_at": "2026-12-03T10:00:00Z",
            "assets": [],
            "body": "Preview"
          },
          {
            "html_url": "https://github.com/dmako/ai-harness/releases/tag/v0.13",
            "tag_name": "v0.13",
            "name": "Harness 0.13",
            "draft": false,
            "prerelease": false,
            "published_at": "2026-12-01T14:44:06Z",
            "assets": [
              {
                "name": "harness-0.13-windows-amd64.zip",
                "browser_download_url": "https://github.com/dmako/ai-harness/releases/download/v0.13/harness-0.13-windows-amd64.zip",
                "size": 34307788,
                "content_type": "application/zip"
              },
              {
                "name": "SHA256SUMS",
                "browser_download_url": "https://github.com/dmako/ai-harness/releases/download/v0.13/SHA256SUMS",
                "size": 1032
              }
            ],
            "body": "## What's Changed\n* Self-update"
          },
          { "tag_name": "nightly", "draft": false, "prerelease": false, "assets": [] },
          { "tag_name": "v0.15", "draft": true, "prerelease": false, "assets": [] },
          { "tag_name": "v0.12", "draft": false, "prerelease": false, "published_at": "2026-11-13T14:44:06Z", "assets": [] }
        ]
        """;

    private readonly TempFolder _global = new();
    private readonly FakeReleases _github = new();
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        _global.Dispose();
        _github.Dispose();
    }

    [Theory]
    [InlineData("0.12", "0.13")]
    [InlineData("0.9", "0.10")]
    [InlineData("v0.12", "0.12.1")]
    [InlineData("0.13.0-localbuild", "0.13")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta")]
    [InlineData("1.0.0-beta", "1.0.0-beta.2")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11")]
    [InlineData("1.0.0-beta.11", "1.0.0-rc.1")]
    [InlineData("1.0.0-rc.1", "1.0.0")]
    [InlineData("0.99.99", "1.0")]
    public void VersionsAreOrderedAsSemanticVersioningOrdersThem(string lower, string higher)
    {
        var low = SemanticVersion.Parse(lower);
        var high = SemanticVersion.Parse(higher);

        (low < high).Should().BeTrue();
        (high > low).Should().BeTrue();
        low.CompareTo(high).Should().BeNegative();
        high.CompareTo(low).Should().BePositive();
        (low == high).Should().BeFalse();
    }

    [Theory]
    [InlineData("v0.13", "0.13.0")]
    [InlineData("1.0.0+build.5", "1.0.0")]
    [InlineData("V2.1", "2.1.0.0")]
    public void SpellingsOfOneVersionAreEqual(string left, string right)
    {
        var a = SemanticVersion.Parse(left);
        var b = SemanticVersion.Parse(right);

        a.Should().Be(b);
        a.GetHashCode().Should().Be(b.GetHashCode());
        (a <= b && a >= b).Should().BeTrue();
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("")]
    [InlineData("1..2")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-beta..1")]
    [InlineData("x1.2")]
    [InlineData("1.2.3.4.5")]
    [InlineData("-1.2")]
    public void WhatIsNoVersionIsRefused(string text)
    {
        SemanticVersion.TryParse(text, out var version).Should().BeFalse();
        version.Should().BeNull();
    }

    [Fact]
    public void TheNewestReleaseIsTheHighestVersionNeitherDraftNorPrerelease()
    {
        List<GithubRelease> releases =
        [
            new() { TagName = "v0.9" },
            new() { TagName = "v0.12" },
            new() { TagName = "v0.10" },
            new() { TagName = "v0.20", Draft = true },
            new() { TagName = "v0.14.0-rc.1", Prerelease = true },
            new() { TagName = "v0.13.0-preview" }, // a prerelease by its tag, even unflagged
            new() { TagName = "latest" },
        ];

        UpdateChecker.Newest(releases, prerelease: false)!.TagName.Should().Be("v0.12");
        UpdateChecker.Newest(releases, prerelease: true)!.TagName.Should().Be("v0.14.0-rc.1");
        UpdateChecker.Newest([new() { TagName = "nightly" }], prerelease: true).Should().BeNull();
    }

    [Fact]
    public async Task TheCheckReadsGithubsReleasesAndSaysWhetherOneIsNewer()
    {
        _github.Answer(FakeReleases.Api, Releases);
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));

        var status = await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);

        status.Current.Should().Be("0.12");
        status.Latest.Should().Be("0.13");
        status.Newer.Should().BeTrue();
        status.Url.Should().Be(new Uri("https://github.com/dmako/ai-harness/releases/tag/v0.13"));
        status.Notes.Should().Be("## What's Changed\n* Self-update");
        status.Published.Should().Be("2026-12-01T14:44:06Z");
        status.Error.Should().BeNull();
        status.Release!.Assets.Select(a => a.Name).Should().Equal("harness-0.13-windows-amd64.zip", "SHA256SUMS");
        _github.Requests.Should().ContainSingle().Which.UserAgent.Should().Be("harness-updater/1");

        (await checker.CheckAsync("0.13", prerelease: false, refresh: false, Token)).Newer.Should().BeFalse();
        (await checker.CheckAsync("0.13.0-localbuild", prerelease: false, refresh: false, Token))
            .Newer.Should()
            .BeTrue();
        (await checker.CheckAsync("dev", prerelease: false, refresh: false, Token)).Newer.Should().BeNull();
        _github.Requests.Should().ContainSingle("the answer is kept");
    }

    [Fact]
    public async Task PrereleasesCountOnlyWhenAskedFor()
    {
        _github.Answer(FakeReleases.Api, Releases);
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));

        var status = await checker.CheckAsync("0.13", prerelease: true, refresh: false, Token);

        status.Latest.Should().Be("0.14.0-preview.1");
        status.Newer.Should().BeTrue();
        status.Prerelease.Should().BeTrue();
        (await checker.CheckAsync("0.13", prerelease: false, refresh: false, Token)).Latest.Should().Be("0.13");
        _github.Requests.Should().HaveCount(2, "a kept answer counts for the same choice only");
    }

    [Fact]
    public async Task GithubIsAskedAtMostOnceADay()
    {
        _github.Answer(FakeReleases.Api, Releases);
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));

        await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);
        _time.Now += TimeSpan.FromHours(23);
        // another process (harness ui, the CLI) reads the same file
        var other = new UpdateChecker(_global.Path, _github.Options(time: _time));
        (await other.CheckAsync("0.12", prerelease: false, refresh: false, Token)).Latest.Should().Be("0.13");
        _github.Requests.Should().ContainSingle();
        File.Exists(checker.CachePath).Should().BeTrue();

        _time.Now += TimeSpan.FromHours(2);
        await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);
        _github.Requests.Should().HaveCount(2);

        await checker.CheckAsync("0.12", prerelease: false, refresh: true, Token);
        _github.Requests.Should().HaveCount(3, "refresh asks again");
    }

    [Fact]
    public async Task OfflineTheNewestVersionIsUnknownAndNothingIsThrown()
    {
        _github.Offline = true;
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));

        var status = await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);

        status.Latest.Should().BeNull();
        status.Newer.Should().BeNull();
        status.Url.Should().BeNull();
        status.Error.Should().Be("cannot reach GitHub (offline?)");

        // a failure is kept for an hour, then asked again
        await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);
        _github.Requests.Should().ContainSingle();
        _time.Now += TimeSpan.FromMinutes(61);
        _github.Offline = false;
        _github.Answer(FakeReleases.Api, Releases);
        (await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token)).Latest.Should().Be("0.13");
    }

    [Fact]
    public async Task AFailureKeepsTheLastKnownReleaseAndSaysWhy()
    {
        _github.Answer(FakeReleases.Api, Releases);
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));
        await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token);
        _github.Answer(FakeReleases.Api, """{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);

        var status = await checker.CheckAsync("0.12", prerelease: false, refresh: true, Token);

        status.Latest.Should().Be("0.13");
        status.Error.Should().StartWith("GitHub answered 403");
        _github.Answer(FakeReleases.Api, "<html>");
        (await checker.CheckAsync("0.12", prerelease: false, refresh: true, Token))
            .Error.Should()
            .Be("GitHub's answer was not a release list");
    }

    [Fact]
    public async Task AnUnreadableCacheIsAskedAgain()
    {
        _github.Answer(FakeReleases.Api, Releases);
        var checker = new UpdateChecker(_global.Path, _github.Options(time: _time));
        await File.WriteAllTextAsync(checker.CachePath, "{not json", Token);

        (await checker.CheckAsync("0.12", prerelease: false, refresh: false, Token)).Latest.Should().Be("0.13");
        _github.Requests.Should().ContainSingle();
    }

    [Fact]
    public void TheUpdateTableOfTheGlobalConfigIsOptional()
    {
        UpdateChecker
            .Configured(_global.Combine("config.toml"))
            .Should()
            .Be(new Harness.Infrastructure.Configuration.UpdateConfiguration());
        _global.Write("config.toml", "[update]\nprerelease = true\ncheck = false\n");
        var configured = UpdateChecker.Configured(_global.Combine("config.toml"));
        configured.Prerelease.Should().BeTrue();
        configured.Check.Should().BeFalse();
        _global.Write("config.toml", "[update]\nnightly = true\n");
        UpdateChecker
            .Configured(_global.Combine("config.toml"))
            .Prerelease.Should()
            .BeFalse("an invalid file falls back to the defaults");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
