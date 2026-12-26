using AwesomeAssertions;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The desktop app's preferences file: what one launch chooses the next one reads, a missing, empty or malformed file
/// reads as no preferences and is replaced by the next write, and Home's last visit survives a restart.
/// </summary>
public sealed class FilePreferencesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("harness-preferences-").FullName;

    private string File => Path.Combine(_folder, "ui-app", "preferences.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void WhatOneInstanceSetsTheNextReads()
    {
        var first = new FilePreferences(File);
        first.Get("theme").Should().BeNull();
        first.Set("theme", "dark");
        first.Set("project.view", "board");
        first.Set("theme", "light");

        var second = new FilePreferences(File);
        second.Get("theme").Should().Be("light");
        second.Get("project.view").Should().Be("board");
        System.IO.Directory.GetFiles(Path.GetDirectoryName(File)!).Should().Equal([File], "the temporary file is gone");
    }

    [Fact]
    public void AWriteKeepsWhatAnotherWindowWroteMeanwhile()
    {
        var one = new FilePreferences(File);
        var other = new FilePreferences(File);
        one.Get("theme").Should().BeNull();

        other.Set("theme", "dark");
        one.Set("seen.home", "2026-12-16T10:00:00Z");

        var next = new FilePreferences(File);
        next.Get("theme").Should().Be("dark");
        next.Get("seen.home").Should().Be("2026-12-16T10:00:00Z");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{"theme": 3, "days": "7"}""")]
    public void AnEmptyOrMalformedFileReadsAsNoPreferencesAndIsReplaced(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, content);

        var preferences = new FilePreferences(File);
        preferences.Get("theme").Should().BeNull();
        preferences.Set("theme", "dark");

        new FilePreferences(File).Get("theme").Should().Be("dark");
        System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(File)).Should().NotBeNull();
    }

    [Fact]
    public void TheDesktopFileLivesInTheUsersLocalApplicationData() =>
        FilePreferences
            .DefaultPath()
            .Should()
            .StartWith(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify
                )
            )
            .And.EndWith(Path.Combine("harness", "ui-app", "preferences.json"));

    [Fact]
    public Task HomeRemembersTheLastVisitAcrossARestart() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/activity"] = """{"days":7,"items":[]}""";

            var (_, _, first) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/",
                preferences: new FilePreferences(File)
            );
            var home = (HomePage)first.Page!;
            await Ui.UntilAsync(() => home.Activity is { HasContent: true });
            home.Activity!.Since.Should().StartWith("Welcome to Home");

            // the next launch: a new host and a new preferences object over the same file
            var (_, _, second) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/",
                preferences: new FilePreferences(File)
            );
            home = (HomePage)second.Page!;
            await Ui.UntilAsync(() => home.Activity is { HasContent: true });
            home.Activity!.Since.Should().StartWith("Since your last visit");
        });
}
