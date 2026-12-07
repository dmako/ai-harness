using AwesomeAssertions;
using Harness.Infrastructure.Updates;
using Xunit;

namespace Harness.Unit.Updates;

/// <summary>
/// Updating in place (TASK-0005) against temp folders and an in-memory GitHub: the archive for the runtime is
/// chosen, verified against SHA256SUMS before anything changes, and its files moved in with the old ones moved aside
/// and restored on a failure; files harness did not install are never touched.
/// </summary>
public sealed class UpdateInstallTests : IDisposable
{
    private static readonly UpdateTarget Windows = UpdateTarget.FromRid("win-x64")!;
    private static readonly UpdateTarget Linux = UpdateTarget.FromRid("linux-x64")!;

    /// <summary>The v0.12 release's assets as GitHub lists them, and the desktop app's as release.yml adds them.</summary>
    private static readonly string[] Assets =
    [
        "harness-0.13-darwin-arm64.tar.gz",
        "harness-0.13-linux-amd64.tar.gz",
        "harness-0.13-linux-arm64.tar.gz",
        "harness-0.13-windows-amd64.zip",
        "harness-devtools-0.13-darwin-arm64.tar.gz",
        "harness-devtools-0.13-linux-amd64.tar.gz",
        "harness-devtools-0.13-linux-arm64.tar.gz",
        "harness-devtools-0.13-windows-amd64.zip",
        "harness-ui-app-0.13-darwin-arm64.tar.gz",
        "harness-ui-app-0.13-linux-amd64.tar.gz",
        "harness-ui-app-0.13-linux-arm64.tar.gz",
        "harness-ui-app-0.13-windows-amd64.zip",
        "SHA256SUMS",
    ];

    private readonly TempFolder _install = new();
    private readonly FakeReleases _github = new();

    public void Dispose()
    {
        _install.Dispose();
        _github.Dispose();
    }

    [Theory]
    [InlineData("win-x64", "harness-0.13-windows-amd64.zip", "harness-ui-app-0.13-windows-amd64.zip")]
    [InlineData("linux-x64", "harness-0.13-linux-amd64.tar.gz", "harness-ui-app-0.13-linux-amd64.tar.gz")]
    [InlineData("linux-arm64", "harness-0.13-linux-arm64.tar.gz", "harness-ui-app-0.13-linux-arm64.tar.gz")]
    [InlineData("osx-arm64", "harness-0.13-darwin-arm64.tar.gz", "harness-ui-app-0.13-darwin-arm64.tar.gz")]
    public void EachRuntimeGetsItsOwnArchive(string rid, string main, string app)
    {
        var release = new GithubRelease
        {
            TagName = "v0.13",
            Assets = [.. Assets.Select(name => new GithubAsset { Name = name })],
        };
        var target = UpdateTarget.FromRid(rid)!;

        target.MainArchive(release)!.Name.Should().Be(main);
        target.AppArchive(release)!.Name.Should().Be(app);
        UpdateTarget.Sums(release)!.Name.Should().Be("SHA256SUMS");
        target.Extension.Should().Be(rid.StartsWith("win", StringComparison.Ordinal) ? ".zip" : ".tar.gz");
    }

    [Fact]
    public void AnArchiveIsFoundWhenTheTagIsSpelledOtherwiseButNeverTheDeveloperTools()
    {
        var release = new GithubRelease
        {
            TagName = "release-13",
            Assets =
            [
                new() { Name = "harness-devtools-0.13-linux-amd64.tar.gz" },
                new() { Name = "harness-ui-app-0.13-linux-amd64.tar.gz" },
                new() { Name = "harness-0.13-linux-amd64.tar.gz" },
            ],
        };

        Linux.MainArchive(release)!.Name.Should().Be("harness-0.13-linux-amd64.tar.gz");
        Windows.MainArchive(release).Should().BeNull();
        UpdateTarget.FromRid("win-x86").Should().BeNull();
    }

    [Fact]
    public void Sha256SumsIsReadAsSha256sumWritesIt()
    {
        var sums = UpdateInstaller.ParseSums(
            "011903695284bc0662c392b04ea2fcf850144b7abb29147820b973bb71654cda  harness-0.12-darwin-arm64.tar.gz\n"
                + "B2CA19E9A2C3597639DEBE2171A47CE819E11492CB4BE7D3DB42BF345D75073A *ui-app/harness-ui-app-0.12-windows-amd64.zip\r\n"
                + "not a line\n"
        );

        sums.Should().HaveCount(2);
        sums["harness-0.12-darwin-arm64.tar.gz"].Should().StartWith("011903695284BC06");
        sums["harness-ui-app-0.12-windows-amd64.zip"].Should().StartWith("B2CA19E9");
    }

    [Fact]
    public async Task AWindowsUpdateReplacesWhatHarnessInstalledRemovesWhatItRetiredAndNothingElse()
    {
        Install("harness.exe", "harness-graphify.exe", "e_sqlite3.dll", "LICENSE");
        _install.Write("notes.txt", "mine");
        _install.Write("other.dll.txt", "mine");
        var archive = FakeReleases.Zip(NewFiles(".exe", "e_sqlite3.dll"));
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-windows-amd64.zip"] = archive }
        );
        List<string> steps = [];

        var result = await new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(
            release,
            new Progress(steps),
            Token
        );

        _install
            .Files()
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string>
                {
                    ["harness.exe"] = "new harness.exe",
                    ["harness-agents.exe"] = "new harness-agents.exe",
                    ["e_sqlite3.dll"] = "new e_sqlite3.dll",
                    ["LICENSE"] = "new LICENSE",
                    ["notes.txt"] = "mine",
                    ["other.dll.txt"] = "mine",
                },
                "harness-graphify.exe is retired; README.md and LICENSES were not installed, so they are not added; "
                    + "nothing is left aside or staged"
            );
        result.Version.Should().Be("0.13");
        result.Archives.Should().Equal("harness-0.13-windows-amd64.zip");
        result
            .Replaced.Should()
            .BeEquivalentTo("harness.exe", "harness-agents.exe", "e_sqlite3.dll", "LICENSE");
        result.Kept.Should().BeEmpty("nothing here was running");
        result.Notes.Should().Equal("removed harness-graphify.exe: harness no longer ships it");
        steps.Should().Contain("Verified harness-0.13-windows-amd64.zip against SHA256SUMS");
        _github.Requests.Should().OnlyContain(r => r.UserAgent == "harness-updater/1");
    }

    [Fact]
    public async Task ALinuxUpdateUnpacksTheTarballWithItsLicencesWhereTheyWereInstalled()
    {
        Install("harness", "harness-graphify", "libe_sqlite3.so", "LICENSES/sqlite.txt");
        var archive = FakeReleases.TarGz(NewFiles("", "libe_sqlite3.so"));
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-linux-amd64.tar.gz"] = archive }
        );

        await new UpdateInstaller(_github.Options(_install.Path, Linux)).InstallAsync(release, null, Token);

        var files = _install.Files();
        files
            .Keys.Should()
            .BeEquivalentTo(
                "harness",
                "harness-agents",
                "libe_sqlite3.so",
                "LICENSES/sqlite.txt",
                "LICENSES/new.txt"
            );
        files.Should().OnlyContain(f => f.Value == "new " + f.Key);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(_install.Combine("harness")).Should().HaveFlag(UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task AChecksumMismatchStopsTheUpdateWithNothingReplaced()
    {
        Install("harness.exe", "e_sqlite3.dll");
        var before = _install.Files();
        var archive = FakeReleases.Zip(NewFiles(".exe", "e_sqlite3.dll"));
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-windows-amd64.zip"] = archive },
            new string('a', 64) + "  harness-0.13-windows-amd64.zip\n"
        );

        var update = () =>
            new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

        (await update.Should().ThrowAsync<UpdateException>())
            .Which.Message.Should()
            .Contain("does not match SHA256SUMS");
        _install.Files().Should().BeEquivalentTo(before);
        Directory.EnumerateFileSystemEntries(_install.Path).Should().HaveCount(2, "the staging folder is gone");
    }

    [Fact]
    public async Task AnArchiveMissingFromSha256SumsIsNotInstalled()
    {
        Install("harness.exe");
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-windows-amd64.zip"] = FakeReleases.Zip(NewFiles(".exe")) },
            "# nothing listed\n"
        );

        var update = () =>
            new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

        (await update.Should().ThrowAsync<UpdateException>()).Which.Message.Should().Contain("does not list");
        _install.Files().Should().Equal(new Dictionary<string, string> { ["harness.exe"] = "old harness.exe" });
    }

    [Fact]
    public async Task AReleaseWithoutThisRuntimesArchiveChangesNothing()
    {
        Install("harness.exe");
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-linux-amd64.tar.gz"] = [1] }
        );

        var update = () =>
            new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

        (await update.Should().ThrowAsync<UpdateException>())
            .Which.Message.Should()
            .Be("release v0.13 has no archive for windows/amd64");
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnArchiveEntryOutsideItsFolderStopsTheUpdate()
    {
        Install("harness.exe");
        var archive = FakeReleases.Zip(
            new Dictionary<string, string> { ["harness.exe"] = "new", ["../escape.txt"] = "x" }
        );
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-windows-amd64.zip"] = archive }
        );

        var update = () =>
            new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

        (await update.Should().ThrowAsync<UpdateException>()).Which.Message.Should().Contain("outside its folder");
        _install.Files().Should().Equal(new Dictionary<string, string> { ["harness.exe"] = "old harness.exe" });
        File.Exists(Path.Combine(Path.GetDirectoryName(_install.Path)!, "escape.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task OneUpdateAtATimePerInstall()
    {
        Install("harness.exe");
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]> { ["harness-0.13-windows-amd64.zip"] = FakeReleases.Zip(NewFiles(".exe")) }
        );
        await using (
            new FileStream(
                _install.Combine(".harness-update-lock"),
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            var update = () =>
                new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

            (await update.Should().ThrowAsync<UpdateException>())
                .Which.Message.Should()
                .Be("an update is already running");
        }
        _github.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheDesktopAppIsUpdatedWhenItIsInstalledBeside()
    {
        Install("harness.exe", "harness-ui-app.exe", "libSkiaSharp.dll");
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]>
            {
                ["harness-0.13-windows-amd64.zip"] = FakeReleases.Zip(NewFiles(".exe")),
                ["harness-ui-app-0.13-windows-amd64.zip"] = FakeReleases.Zip(
                    new Dictionary<string, string>
                    {
                        ["harness-ui-app.exe"] = "new harness-ui-app.exe",
                        ["libSkiaSharp.dll"] = "new libSkiaSharp.dll",
                        ["README.md"] = "the app's readme",
                    }
                ),
            }
        );

        var result = await new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(
            release,
            null,
            Token
        );

        result.Archives.Should().Equal("harness-0.13-windows-amd64.zip", "harness-ui-app-0.13-windows-amd64.zip");
        _install.Files().Should().OnlyContain(f => f.Value == "new " + f.Key);
        _install.Files().Keys.Should().Contain("harness-ui-app.exe").And.NotContain("README.md");
    }

    [Fact]
    public async Task WithoutTheDesktopAppItsArchiveIsNotDownloaded()
    {
        Install("harness.exe");
        var release = _github.Release(
            "v0.13",
            new Dictionary<string, byte[]>
            {
                ["harness-0.13-windows-amd64.zip"] = FakeReleases.Zip(NewFiles(".exe")),
                ["harness-ui-app-0.13-windows-amd64.zip"] = [1, 2, 3],
            }
        );

        await new UpdateInstaller(_github.Options(_install.Path, Windows)).InstallAsync(release, null, Token);

        _github
            .Requests.Select(r => r.Url)
            .Should()
            .NotContain(url => url.Contains("ui-app", StringComparison.Ordinal));
        _install.Files().Keys.Should().NotContain("harness-ui-app.exe");
    }

    [Fact]
    public void AFailedReplaceRestoresEveryFile()
    {
        Install("harness.exe", "harness-agents.exe");
        var staged = new TempFolder();
        try
        {
            var first = staged.Write("harness.exe", "new harness.exe");
            List<(string, string)> plan =
            [
                (first, _install.Combine("harness.exe")),
                (staged.Combine("harness-agents.exe"), _install.Combine("harness-agents.exe")), // not staged: fails
            ];

            var replace = () => UpdateInstaller.Replace(plan);

            replace.Should().Throw<UpdateException>().Which.Message.Should().Contain("every file was restored");
            _install
                .Files()
                .Should()
                .BeEquivalentTo(
                    new Dictionary<string, string>
                    {
                        ["harness.exe"] = "old harness.exe",
                        ["harness-agents.exe"] = "old harness-agents.exe",
                    }
                );
        }
        finally
        {
            staged.Dispose();
        }
    }

    [Fact]
    public void ReplacingMovesTheOldFileAsideAndDeletesItOnceItIsFree()
    {
        Install("harness.exe");
        _install.Write("harness.exe.old", "an earlier update's copy");
        using var staged = new TempFolder();
        var source = staged.Write("harness.exe", "new harness.exe");

        var kept = UpdateInstaller.Replace([(source, _install.Combine("harness.exe"))]);

        kept.Should().BeEmpty("nothing here was running");
        _install.Files().Should().Equal(new Dictionary<string, string> { ["harness.exe"] = "new harness.exe" });
    }

    [Fact]
    public void LeftoversOfAnEarlierUpdateAreDeletedAndNothingElse()
    {
        Install("harness.exe", "e_sqlite3.dll");
        _install.Write("harness.exe.old", "old");
        _install.Write("harness.exe.2.old", "older");
        _install.Write("e_sqlite3.dll.old", "old");
        _install.Write("notes.txt.old", "mine");
        _install.Write("tool.exe.old", "mine"); // no tool.exe here: not one harness installed
        Directory.CreateDirectory(_install.Combine(".harness-update-0123456789ab"));

        UpdateInstaller.CleanStale(_install.Path);

        _install.Files().Keys.Should().BeEquivalentTo("harness.exe", "e_sqlite3.dll", "notes.txt.old", "tool.exe.old");
        Directory.EnumerateDirectories(_install.Path).Should().BeEmpty();
    }

    [Fact]
    public void OnlyAHarnessStartedFromItsExecutableUpdatesItself()
    {
        UpdateInstaller.RunningInstall(_install.Combine("harness.exe")).Should().Be(_install.Path);
        UpdateInstaller.RunningInstall(_install.Combine("harness")).Should().Be(_install.Path);
        UpdateInstaller.RunningInstall(_install.Combine("dotnet.exe")).Should().BeNull();
        UpdateInstaller.RunningInstall("").Should().BeNull();
    }

    /// <summary>Files as installed: "old NAME".</summary>
    private void Install(params string[] names)
    {
        foreach (var name in names)
        {
            _install.Write(name, "old " + name);
        }
    }

    /// <summary>The main archive's files ("new NAME"), executables with the suffix, and the native library.</summary>
    private static Dictionary<string, string> NewFiles(string suffix, string? library = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "harness", "harness-agents" })
        {
            files[name + suffix] = "new " + name + suffix;
        }
        if (library is not null)
        {
            files[library] = "new " + library;
        }
        foreach (var name in new[] { "README.md", "LICENSE", "LICENSES/sqlite.txt", "LICENSES/new.txt", "BUILD.json" })
        {
            files[name] = "new " + name;
        }
        return files;
    }

    private sealed class Progress(List<string> steps) : IProgress<string>
    {
        public void Report(string value) => steps.Add(value);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
