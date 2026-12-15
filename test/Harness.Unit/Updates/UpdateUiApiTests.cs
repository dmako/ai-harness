using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Web;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Updates;
using Xunit;

namespace Harness.Unit.Updates;

/// <summary>harness ui's GET /api/update and POST /api/update/apply against an in-memory GitHub and a temp install.</summary>
public sealed class UpdateUiApiTests : IAsyncDisposable
{
    private readonly TempFolder _global = new();
    private readonly TempFolder _install = new();
    private readonly FakeReleases _github = new();
    private readonly ProjectLifecycle _lifecycle;
    private readonly UiProjectCatalog _catalog;

    public UpdateUiApiTests()
    {
        _lifecycle = new ProjectLifecycle(_global.Combine("config.toml"));
        _catalog = new UiProjectCatalog(_lifecycle);
    }

    public ValueTask DisposeAsync()
    {
        _catalog.Dispose();
        _global.Dispose();
        _install.Dispose();
        _github.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task UpdateAnswersTheCurrentAndNewestVersionAndWhetherItCanBeInstalled()
    {
        Release();

        var answer = (await Service().ReadAsync(Read("/api/update"), Token))!.AsObject();

        ((string)answer["current"]!).Should().NotBeEmpty();
        ((string?)answer["latest"]).Should().Be("99.0");
        ((bool?)answer["newer"]).Should().BeTrue();
        ((string?)answer["url"]).Should().Be("https://github.test/dmako/ai-harness/releases/tag/v99.0");
        ((string?)answer["notes"]).Should().Be("notes");
        ((string?)answer["published"]).Should().Be("2026-12-01T14:44:06Z");
        ((bool)answer["can_apply"]!).Should().BeTrue();
        answer.Select(p => p.Key).Should().Contain(["error", "checked_at", "apply_note", "check", "prerelease"]);
    }

    [Fact]
    public async Task WithTheCheckTurnedOffGithubIsNotAsked()
    {
        Release();
        _global.Write("config.toml", "[update]\ncheck = false\n");

        var answer = (await Service().ReadAsync(Read("/api/update"), Token))!.AsObject();

        ((bool)answer["check"]!).Should().BeFalse();
        answer["latest"].Should().BeNull();
        answer["newer"].Should().BeNull();
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheUsersOwnCheckAsksGithubEveryTimeAndTheDailyCheckKeepsItsAnswer()
    {
        Release();
        var refresh = new UiReadRequest(
            "/api/update",
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["refresh"] = "1" },
            true
        );

        await Service().ReadAsync(Read("/api/update"), Token);
        await Service().ReadAsync(Read("/api/update"), Token);
        _github.Requests.Should().ContainSingle("the page's own check asks at most daily");

        await Service().ReadAsync(refresh, Token);
        await Service().ReadAsync(refresh, Token);
        _github.Requests.Should().HaveCount(3, "Check for updates asks GitHub every time (TASK-0252)");

        _global.Write("config.toml", "[update]\ncheck = false\n");
        var asked = (await Service().ReadAsync(refresh, Token))!.AsObject();
        _github.Requests.Should().HaveCount(4, "an explicit check asks even with [update] check = false");
        ((string?)asked["latest"]).Should().Be("99.0");
    }

    [Fact]
    public async Task OfflineTheAnswerSaysUnknownWithoutFailing()
    {
        _github.Offline = true;

        var answer = (await Service().ReadAsync(Read("/api/update"), Token))!.AsObject();

        answer["latest"].Should().BeNull();
        answer["newer"].Should().BeNull();
        ((bool)answer["can_apply"]!).Should().BeFalse();
        ((string?)answer["error"]).Should().Be("cannot reach GitHub (offline?)");
    }

    [Fact]
    public async Task ApplyInstallsTheNewestRelease()
    {
        var target = UpdateTarget.Current!;
        _install.Write(target.Executable("harness"), "old");
        Release();

        var answer = (await Service().WriteAsync(new UiWriteRequest(Read("/api/update/apply"), []), Token))!.AsObject();

        ((string?)answer["version"]).Should().Be("99.0");
        ((bool)answer["restart"]!).Should().BeTrue();
        (await File.ReadAllTextAsync(_install.Combine(target.Executable("harness")), Token)).Should().Be("new harness");
    }

    [Fact]
    public async Task ApplyWhenUpToDateIsRefused()
    {
        Release("v0.0.1");

        var apply = () => Service().WriteAsync(new UiWriteRequest(Read("/api/update/apply"), []), Token);

        (await apply.Should().ThrowAsync<UiRequestException>()).Which.Message.Should().Contain("is up to date");
    }

    private UiReadService Service() => new(_lifecycle, _catalog, updates: _github.Options(_install.Path));

    private static UiReadRequest Read(string endpoint) =>
        new(endpoint, new Dictionary<string, string>(), new Dictionary<string, string>(), true);

    /// <summary>GitHub's release list with one release holding this runtime's archive of a new harness.</summary>
    private void Release(string tag = "v99.0")
    {
        var target = UpdateTarget.Current!;
        var files = new Dictionary<string, string> { [target.Executable("harness")] = "new harness" };
        var name = $"harness-{tag[1..]}-{target.Os}-{target.Architecture}{target.Extension}";
        var release = _github.Release(
            tag,
            new Dictionary<string, byte[]>
            {
                [name] = target.Windows ? FakeReleases.Zip(files) : FakeReleases.TarGz(files),
            }
        );
        var assets = new JsonArray([
            .. release.Assets.Select(a => new JsonObject
            {
                ["name"] = a.Name,
                ["browser_download_url"] = a.BrowserDownloadUrl!.ToString(),
                ["size"] = a.Size,
            }),
        ]);
        _github.Answer(
            FakeReleases.Api,
            new JsonArray(
                new JsonObject
                {
                    ["tag_name"] = tag,
                    ["html_url"] = release.HtmlUrl!.ToString(),
                    ["published_at"] = "2026-12-01T14:44:06Z",
                    ["body"] = "notes",
                    ["assets"] = assets,
                }
            ).ToJsonString()
        );
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
