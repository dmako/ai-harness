using System.Globalization;
using AwesomeAssertions;
using Harness.Cli;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Unit.Updates;

/// <summary>harness update --check and harness update, against an in-memory GitHub and a temp install folder.</summary>
public sealed class UpdateCliTests : IDisposable
{
    private readonly TempFolder _global = new();
    private readonly TempFolder _install = new();
    private readonly FakeReleases _github = new();

    public void Dispose()
    {
        _global.Dispose();
        _install.Dispose();
        _github.Dispose();
    }

    [Fact]
    public async Task CheckPrintsTheCurrentAndLatestVersion()
    {
        Releases("v0.13");

        var (code, output, error) = await RunAsync("0.12", "update", "--check");

        code.Should().Be(0, error);
        output
            .Should()
            .Be(
                "current  0.12\n"
                    + "latest   0.13, published 2026-12-01\n"
                    + "Version 0.13 is available (https://github.test/dmako/ai-harness/releases/tag/v0.13): 'harness update' installs it.\n"
            );
        (await RunAsync("0.13", "update", "--check")).Output.Should().EndWith("Up to date.\n");
        _github.Requests.Should().HaveCount(2, "--check asks GitHub every time: the user asked (TASK-0252)");
        File.Exists(_global.Combine("update-check.json"))
            .Should()
            .BeTrue("the fresh answer is kept for the Machine page's daily check");
    }

    [Fact]
    public async Task OfflineCheckSaysTheLatestVersionIsUnknown()
    {
        _github.Offline = true;

        var (code, output, _) = await RunAsync("0.12", "update", "--check");

        code.Should().Be(0);
        output
            .Should()
            .Be(
                "current  0.12\nlatest   unknown\nCould not check for a newer release: cannot reach GitHub (offline?)\n"
            );
    }

    [Fact]
    public async Task UpdateInstallsTheNewerReleaseOverTheExecutables()
    {
        _install.Write(Executable("harness"), "old");
        var archive = Archive(new Dictionary<string, string> { [Executable("harness")] = "new harness" });
        Releases("v0.13", archive);

        var (code, output, error) = await RunAsync("0.12", "update");

        code.Should().Be(0, error);
        (await File.ReadAllTextAsync(_install.Combine(Executable("harness")), TestContext.Current.CancellationToken))
            .Should()
            .Be("new harness");
        output
            .Should()
            .Contain("Verified " + ArchiveName("0.13"))
            .And.Contain("Updated harness 0.12 to 0.13 in " + _install.Path);
        output.Should().Contain("harness migrate");
    }

    [Fact]
    public async Task UpdateWhenUpToDateChangesNothing()
    {
        _install.Write(Executable("harness"), "old");
        Releases("v0.13", Archive(new Dictionary<string, string> { [Executable("harness")] = "new" }));

        var (code, output, _) = await RunAsync("0.13", "update");

        code.Should().Be(0);
        output.Should().Be("harness 0.13 is up to date (latest 0.13).\n");
        (await File.ReadAllTextAsync(_install.Combine(Executable("harness")), TestContext.Current.CancellationToken))
            .Should()
            .Be("old");
    }

    [Fact]
    public async Task AFailedUpdateSaysWhyOnStandardError()
    {
        _install.Write(Executable("harness"), "old");
        Releases("v0.13", Archive(new Dictionary<string, string> { [Executable("harness")] = "new" }), "bad sums\n");

        var (code, _, error) = await RunAsync("0.12", "update");

        code.Should().Be(1);
        error.Should().StartWith("harness update: SHA256SUMS does not list " + ArchiveName("0.13"));
        (await File.ReadAllTextAsync(_install.Combine(Executable("harness")), TestContext.Current.CancellationToken))
            .Should()
            .Be("old");
    }

    private static UpdateTarget Target => UpdateTarget.Current!;

    private static string Executable(string name) => Target.Executable(name);

    private static string ArchiveName(string version) =>
        $"harness-{version}-{Target.Os}-{Target.Architecture}{Target.Extension}";

    private static byte[] Archive(Dictionary<string, string> files) =>
        Target.Windows ? FakeReleases.Zip(files) : FakeReleases.TarGz(files);

    /// <summary>GitHub's release list with one release, its archive for this runtime when given.</summary>
    private void Releases(string tag, byte[]? archive = null, string? sums = null)
    {
        var version = tag[1..];
        var release = _github.Release(
            tag,
            archive is null ? new Dictionary<string, byte[]>() : new() { [ArchiveName(version)] = archive },
            sums
        );
        var assets = string.Join(
            ",",
            release.Assets.Select(a =>
                $$"""{"name":"{{a.Name}}","browser_download_url":"{{a.BrowserDownloadUrl}}","size":{{a.Size}}}"""
            )
        );
        _github.Answer(
            FakeReleases.Api,
            $$"""
            [{"tag_name":"{{tag}}","draft":false,"prerelease":false,"html_url":"{{release.HtmlUrl}}","published_at":"2026-12-01T14:44:06Z","body":"notes","assets":[{{assets}}]}]
            """
        );
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(string version, params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var error = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var code = await CliApplication.RunConfiguredAsync(
            args,
            output,
            error,
            builder =>
            {
                builder.Services.AddSingleton(new BuildInformation(version, "", "", false, ".NET test", "test/test"));
                builder.Services.AddSingleton(new ProjectLifecycle(_global.Combine("config.toml"), version));
                builder.Services.AddSingleton(_github.Options(_install.Path));
            },
            null,
            TestContext.Current.CancellationToken
        );
        return (code, output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal), error.ToString());
    }
}
