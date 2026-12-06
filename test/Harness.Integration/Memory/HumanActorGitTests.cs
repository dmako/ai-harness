using AwesomeAssertions;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Memory;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Memory;

/// <summary>The human actor read from real repositories' git configuration (TASK-0233).</summary>
public sealed class HumanActorGitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string> GitsEmailAsync(SyncFixture fixture)
    {
        var (_, output, _) = await fixture.ProcessAsync("git", ["-C", fixture.Root, "config", "--get", "user.email"]);
        return output.Trim();
    }

    [Fact]
    public async Task TheHumanIsGitsEmailOfTheRepositoryIncludingConditionalIncludesAndChangesAreSeen()
    {
        using var fixture = await SyncFixture.CreateAsync(commit: false);
        (await HumanActor.ForProjectAsync(fixture.Root, Token)).Should().Be("human:test@example.invalid");

        // a conditional include for this repository, read after the local value, wins as it does for git
        var included = Path.Combine(fixture.DirectoryRoot, "work.gitconfig");
        await File.WriteAllTextAsync(included, "[user]\n\temail = work@example.invalid\n", Token);
        var repository = await GitRepository.DiscoverAsync(fixture.Root, Token);
        // "<folder>/" matches every git directory below it, as people configure a work folder
        var folder = repository.Root.Replace('\\', '/');
        await fixture.GitAsync("config", $"includeIf.gitdir/i:{folder}/.path", included);
        (await GitsEmailAsync(fixture)).Should().Be("work@example.invalid");
        (await HumanActor.ForProjectAsync(fixture.Root, Token)).Should().Be("human:work@example.invalid");

        // a change in the included file is picked up; an unchanged configuration is not asked again
        await File.WriteAllTextAsync(included, "[user]\n\temail = changed@example.invalid\n", Token);
        (await HumanActor.ForProjectAsync(fixture.Root, Token)).Should().Be("human:changed@example.invalid");
        var starts = await SyncGitStartsTests.CountAsync(
            fixture.Root,
            () => HumanActor.ForProjectAsync(fixture.Root, Token)
        );
        starts.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEmptyGitEmailGivesGitsUserName()
    {
        using var fixture = await SyncFixture.CreateAsync(commit: false);
        await fixture.GitAsync("config", "user.email", "");
        await fixture.GitAsync("config", "user.name", "Dana Novak");
        (await HumanActor.ForProjectAsync(fixture.Root, Token)).Should().Be("human:Dana Novak");
    }

    [Fact]
    public async Task AWorkspaceIsReadThroughItsFirstMemberInGit()
    {
        using var fixture = await SyncFixture.CreateAsync(commit: false);
        var plain = Directory.CreateDirectory(Path.Combine(fixture.DirectoryRoot, "plain")).FullName;
        var missing = Path.Combine(fixture.DirectoryRoot, "missing");
        (await HumanActor.ForWorkspaceAsync([missing, plain, fixture.Root], Token))
            .Should()
            .Be("human:test@example.invalid");
    }

    [Fact]
    public async Task AFolderOutsideGitIsTheHumanTheOperatingSystemKnows()
    {
        var plain = Directory.CreateTempSubdirectory("harness-human-").FullName;
        try
        {
            (await HumanActor.ForProjectAsync(plain, Token)).Should().Be(HumanActor.Current());
            (await HumanActor.ForWorkspaceAsync([], Token)).Should().Be(HumanActor.Current());
        }
        finally
        {
            Directory.Delete(plain, true);
        }
    }
}
