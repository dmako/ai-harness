using AwesomeAssertions;
using Harness.Infrastructure.Memory;
using Xunit;

namespace Harness.Unit.Memory;

public sealed class HumanActorTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Sources answering from a table of folders; a folder not in it is not in git.</summary>
    private static HumanSources Sources(
        IReadOnlyDictionary<string, GitUser>? git = null,
        string? systemEmail = null,
        string account = "CORP\\dana",
        List<string>? asked = null
    ) =>
        new(
            (root, _) =>
            {
                asked?.Add(root);
                return Task.FromResult(git?.GetValueOrDefault(root));
            },
            () => systemEmail,
            () => account
        );

    [Fact]
    public async Task AProjectInGitIsTheHumanByGitsEmail()
    {
        var sources = Sources(new Dictionary<string, GitUser> { ["/p"] = new("dana@example.com", "Dana") });
        (await HumanActor.ResolveAsync(["/p"], sources, Token)).Should().Be("human:dana@example.com");
    }

    [Fact]
    public async Task WithoutAGitEmailGitsUserNameIsUsed()
    {
        var sources = Sources(
            new Dictionary<string, GitUser> { ["/p"] = new("", "Dana Novak") },
            systemEmail: "os@example.com"
        );
        (await HumanActor.ResolveAsync(["/p"], sources, Token)).Should().Be("human:Dana Novak");
    }

    [Fact]
    public async Task AWorkspaceUsesItsFirstMemberThatIsInGit()
    {
        List<string> asked = [];
        var sources = Sources(
            new Dictionary<string, GitUser>
            {
                ["/second"] = new("second@example.com", ""),
                ["/third"] = new("third@example.com", ""),
            },
            asked: asked
        );
        (await HumanActor.ResolveAsync(["", "/missing", "/second", "/third"], sources, Token))
            .Should()
            .Be("human:second@example.com");
        asked.Should().Equal("/missing", "/second");
    }

    [Fact]
    public async Task AWorkspaceWithoutAMemberInGitFallsToTheOperatingSystem()
    {
        (await HumanActor.ResolveAsync(["/a", "/b"], Sources(systemEmail: "os@example.com"), Token))
            .Should()
            .Be("human:os@example.com");
        (await HumanActor.ResolveAsync([], Sources(), Token)).Should().Be("human:CORP\\dana");
    }

    [Fact]
    public async Task AProjectOutsideGitUsesTheOperatingSystemsEmail()
    {
        (await HumanActor.ResolveAsync(["/plain"], Sources(systemEmail: "dana@corp.example"), Token))
            .Should()
            .Be("human:dana@corp.example");
    }

    [Fact]
    public async Task GitWithoutAUserFallsToTheOperatingSystemNotToTheNextMember()
    {
        var sources = Sources(
            new Dictionary<string, GitUser> { ["/first"] = new("", ""), ["/second"] = new("second@example.com", "") },
            systemEmail: "os@example.com"
        );
        (await HumanActor.ResolveAsync(["/first", "/second"], sources, Token)).Should().Be("human:os@example.com");
    }

    [Fact]
    public async Task WithoutAnyEmailTheAccountIsUsedAndHumanIsTheLastResort()
    {
        (await HumanActor.ResolveAsync(["/plain"], Sources(systemEmail: "not an email"), Token))
            .Should()
            .Be("human:CORP\\dana");
        (await HumanActor.ResolveAsync(["/plain"], Sources(account: ""), Token)).Should().Be("human");
    }

    [Fact]
    public async Task FailingSourcesAreSkippedWithoutAnError()
    {
        HumanSources failing = new(
            (_, _) => throw new IOException("git is not installed"),
            () => throw new UnauthorizedAccessException("registry"),
            () => throw new InvalidOperationException("no account")
        );
        (await HumanActor.ResolveAsync(["/p"], failing, Token)).Should().Be("human");
    }

    [Fact]
    public async Task CancellationIsNotSwallowed()
    {
        HumanSources cancelled = new((_, _) => throw new OperationCanceledException(), () => null, () => "x");
        await FluentActions
            .Awaiting(() => HumanActor.ResolveAsync(["/p"], cancelled, Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("dana@example.com", true)]
    [InlineData("dana@corp.local", true)]
    [InlineData("@example.com", false)]
    [InlineData("dana@", false)]
    [InlineData("dana", false)]
    [InlineData("dana @example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnEmailHasTextOnBothSidesOfTheAtAndNoSpaces(string? text, bool email) =>
        HumanActor.IsEmail(text).Should().Be(email);
}
