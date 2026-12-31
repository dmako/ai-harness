using AwesomeAssertions;
using Harness.Cli.Scm;
using Harness.Scm;
using Xunit;

namespace Harness.Unit.Scm;

/// <summary>The links to a server's token form (TASK-0341): what is filled in, on which address.</summary>
public sealed class ScmNewTokenTests
{
    private const string GitlabPage = "/-/user_settings/personal_access_tokens";
    private const string ForgejoPage = "/user/settings/applications";

    private static ScmNewToken? Create(ScmKind kind, string typed, ScmTokenLevel level) =>
        ScmProviders.NewToken(new ScmEndpoint("x", kind, ScmEntryRules.BaseUrl(typed)), level);

    [Theory]
    [InlineData("https://gitlab.example.com", "https://gitlab.example.com")]
    [InlineData("https://host:8443/gitlab/", "https://host:8443/gitlab")]
    public void GitlabsFormGetsNameDescriptionAndScopesBelowTheBaseUrl(string typed, string root)
    {
        var read = Create(ScmKind.Gitlab, typed, ScmTokenLevel.ReadOnly)!;
        var write = Create(ScmKind.Gitlab, typed, ScmTokenLevel.ReadWrite)!;

        read.Link.AbsoluteUri.Should()
            .Be(
                root
                    + GitlabPage
                    + "?name=harness&description=harness:%20agents%20read%20merge%20requests&scopes=read_api,self_rotate"
            );
        write
            .Link.AbsoluteUri.Should()
            .Be(
                root
                    + GitlabPage
                    + "?name=harness&description=harness:%20agents%20read%20and%20write%20merge%20requests&scopes=api"
            );
        read.Scopes.Should().Equal("read_api", "self_rotate");
        read.Note.Should().Contain("only lets the token renew itself").And.Contain("without it works too");
        read.Page.AbsoluteUri.Should().Be(root + GitlabPage);
    }

    /// <summary>The read and write link is the one that filled in the form of a 17.0.2 server (2026-12-31).</summary>
    [Theory]
    [InlineData(ScmTokenLevel.ReadOnly, "&scope=read:user&scope=read:repository&scope=read:issue")]
    [InlineData(ScmTokenLevel.ReadWrite, "&scope=read:user&scope=write:repository&scope=write:issue")]
    public void ForgejosFormGetsNameAllRepositoriesAndThreeScopes(ScmTokenLevel level, string scopes)
    {
        var created = Create(ScmKind.Forgejo, "https://git.example.com", level)!;

        created
            .Link.AbsoluteUri.Should()
            .Be($"https://git.example.com{ForgejoPage}/tokens/new?name=harness&resource=all{scopes}");
        created.Page.AbsoluteUri.Should().Be("https://git.example.com" + ForgejoPage);
        created.Scopes.Should().HaveCount(3);
        created.Note.Should().Contain("before 15");
    }

    [Fact]
    public void GithubHasNoLink() =>
        Create(ScmKind.Github, "https://github.com", ScmTokenLevel.ReadWrite).Should().BeNull();

    [Fact]
    public void ValuesCannotAddToTheQuery()
    {
        var endpoint = new ScmEndpoint("x", ScmKind.Gitlab, new Uri("https://h/sub"));

        ScmNewToken
            .Address(endpoint, "p", ("a", "1&b=2#c d+"))
            .AbsoluteUri.Should()
            .Be("https://h/sub/p?a=1%26b%3D2%23c%20d%2B");
    }
}
