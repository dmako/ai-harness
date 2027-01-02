using System.Globalization;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Cli;
using Harness.Cli.Scm;
using Harness.Infrastructure.Projects;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Unit.Scm;

public sealed class ScmCliTests : IDisposable
{
    private const string Secret = "glpat-CliSecret0123456789";
    private readonly string _directory = Directory.CreateTempSubdirectory("harness-scm-cli-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, true);

    private async Task<(int Code, string Output, string Error)> RunAsync(string stdin, params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        using var server = new FakeScmServer(); // a saved connection is tested: nothing here may leave the machine
        var code = await CliApplication.RunConfiguredAsync(
            args,
            output,
            error,
            builder =>
            {
                builder.Services.AddSingleton(new ProjectLifecycle(Path.Combine(_directory, "config.toml")));
                builder.Services.AddSingleton(new CliInput(() => new StringReader(stdin)));
                builder.Services.AddSingleton(new ScmHttpOptions(server));
            },
            null,
            Token
        );
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task AddListSetAndRemoveManageTheMachineFileWithoutShowingTokens()
    {
        var add = await RunAsync(
            Secret + "\n",
            "scm",
            "add",
            "work",
            "--type",
            "gitlab",
            "--url",
            "https://gitlab.example.com/",
            "--token-stdin"
        );
        add.Code.Should().Be(0, add.Error);
        add.Output.Should().Contain("Added SCM work (GitLab, https://gitlab.example.com), token ****6789.");
        (await File.ReadAllTextAsync(Path.Combine(_directory, "scm.toml"), Token))
            .Should()
            .Contain("token_protected")
            .And.NotContain(Secret);

        var list = await RunAsync("", "scm", "list");
        list.Output.Should().MatchRegex(@"work\s+gitlab\s+https://gitlab\.example\.com\s+token \*\*\*\*6789");

        var json = await RunAsync("", "scm", "list", "--json");
        var entry = JsonNode.Parse(json.Output)!["scm"]![0]!;
        entry["name"]!.GetValue<string>().Should().Be("work");
        entry["type"]!.GetValue<string>().Should().Be("gitlab");
        entry["token_source"]!.GetValue<string>().Should().Be("stored");
        entry["token"]!.GetValue<string>().Should().Be("****6789");
        entry["token_available"]!.GetValue<bool>().Should().BeTrue();

        var set = await RunAsync(
            "",
            "scm",
            "set",
            "work",
            "--rename",
            "corp",
            "--url",
            "https://gitlab.example.com/gitlab",
            "--token-env",
            "CORP_TOKEN_UNSET_FOR_TEST"
        );
        set.Code.Should().Be(0, set.Error);
        set.Output.Should().Contain("Updated SCM corp").And.Contain("token from $CORP_TOKEN_UNSET_FOR_TEST (not set)");

        var remove = await RunAsync("", "scm", "remove", "CORP");
        remove.Code.Should().Be(0, remove.Error);
        (await RunAsync("", "scm", "list")).Output.Should().Contain("No SCM configured");

        foreach (var run in new[] { add, list, json, set, remove })
        {
            (run.Output + run.Error).Should().NotContain(Secret);
        }
    }

    [Fact]
    public async Task TokensOnTheCommandLineWorkButWarnAboutShellHistory()
    {
        var add = await RunAsync(
            "",
            "scm",
            "add",
            "f",
            "--type",
            "forgejo",
            "--url",
            "http://localhost:3000",
            "--token",
            Secret
        );

        add.Code.Should().Be(0, add.Error);
        add.Error.Should().Contain("shell history").And.NotContain(Secret);
        add.Output.Should().NotContain(Secret);
    }

    [Fact]
    public async Task GithubIsAnAcceptedType()
    {
        var add = await RunAsync(
            "",
            "scm",
            "add",
            "hub",
            "--type",
            "github",
            "--url",
            "https://github.com",
            "--token-env",
            "GH_TOKEN"
        );

        add.Code.Should().Be(0, add.Error);
        add.Output.Should().Contain("GitHub");
        (await RunAsync("", "scm", "set", "hub", "--type", "github", "--url", "https://ghe.example.com"))
            .Code.Should()
            .Be(0);
    }

    [Theory]
    [InlineData(new[] { "scm", "add", "x", "--type", "gitlab", "--url", "https://h" }, "token is required")]
    [InlineData(
        new[] { "scm", "add", "x", "--type", "gitlab", "--url", "https://h", "--token-stdin", "--token-env", "V" },
        "only one of"
    )]
    [InlineData(new[] { "scm", "add", "x", "--type", "gitlab", "--url", "nope", "--token-env", "V" }, "http")]
    [InlineData(new[] { "scm", "set", "missing", "--type", "gitlab" }, "No SCM is named 'missing'")]
    [InlineData(new[] { "scm", "set", "missing" }, "Nothing to change")]
    [InlineData(new[] { "scm", "remove", "missing" }, "No SCM is named 'missing'")]
    public async Task FailuresGoToStderrWithExitOne(string[] args, string message)
    {
        var result = await RunAsync("", args);

        result.Code.Should().Be(1);
        result.Error.Should().Contain("harness scm").And.Contain(message);
        result.Output.Should().BeEmpty();
    }

    [Theory]
    [InlineData("gitlab", null, "scopes=api", "select, if the page does not fill them in: api")]
    [InlineData("gitlab", "read-only", "scopes=read_api,self_rotate", "read_api, self_rotate")]
    [InlineData("forgejo", "read-write", "scope=write:repository&scope=write:issue", "write:repository, write:issue")]
    [InlineData("forgejo", "read-only", "scope=read:repository&scope=read:issue", "read:repository, read:issue")]
    public async Task WithoutATokenAddSaysHowToCreateOneAndAddsNothing(
        string type,
        string? access,
        string query,
        string scopes
    )
    {
        string[] args = ["scm", "add", "x", "--type", type, "--url", "https://git.example.com/sub/", "--json"];

        var add = await RunAsync("", access is null ? args : [.. args, "--access", access]);

        add.Code.Should().Be(1);
        add.Output.Should().BeEmpty();
        add.Error.Should().Contain("A token is required").And.Contain(query).And.Contain(scopes);
        add.Error.Should().Contain("Token page: https://git.example.com/sub/");
        (await RunAsync("", "scm", "list")).Output.Should().Contain("No SCM configured");
    }

    [Fact]
    public async Task WithoutATokenSetSaysHowToCreateOneForTheStoredServer()
    {
        await AddWorkAsync();
        const string Page = "https://gitlab.example.com/-/user_settings/personal_access_tokens";

        var nothing = await RunAsync("", "scm", "set", "work", "--access", "read-only");
        nothing.Code.Should().Be(1);
        nothing.Error.Should().Contain("Nothing to change").And.Contain(Page + "?name=harness");
        nothing.Error.Should().Contain("scopes=read_api,self_rotate").And.NotContain(Secret);

        var moved = await RunAsync("", "scm", "set", "work", "--url", "https://new.example.com", "--json");
        moved.Code.Should().Be(0, moved.Error);
        JsonNode.Parse(moved.Output)!["url"]!.GetValue<string>().Should().Be("https://new.example.com");
        moved.Error.Should().Contain("https://new.example.com/-/user_settings/").And.Contain("scopes=api");

        // a rename has nothing to do with the token, and a token given needs no link
        (await RunAsync("", "scm", "set", "work", "--rename", "corp")).Error.Should().BeEmpty();
        (await RunAsync(Secret, "scm", "set", "corp", "--token-stdin")).Error.Should().BeEmpty();
    }

    [Fact]
    public async Task GithubWithoutATokenIsRefusedAsBefore()
    {
        var add = await RunAsync("", "scm", "add", "hub", "--type", "github", "--url", "https://github.com");

        add.Code.Should().Be(1);
        add.Error.Trim()
            .Should()
            .Be(
                "harness scm add: A token is required: pipe it with --token-stdin, or name an environment variable with --token-env."
            );
    }

    [Fact]
    public async Task UnknownTypesAndMissingOptionsAreParseErrors()
    {
        (await RunAsync("", "scm", "add", "x", "--type", "bitbucket", "--url", "https://h", "--token-env", "V"))
            .Code.Should()
            .Be(2);
        (await RunAsync("", "scm", "add", "x", "--url", "https://h", "--token-env", "V")).Code.Should().Be(2);
    }

    [Fact]
    public async Task EmptyStandardInputIsRefused()
    {
        var result = await RunAsync("\n", "scm", "add", "x", "--type", "gitlab", "--url", "https://h", "--token-stdin");

        result.Code.Should().Be(1);
        result.Error.Should().Contain("No token was read from standard input");
    }

    [Fact]
    public async Task ScmAppearsInHelpAndCompletion()
    {
        (await RunAsync("", "--help")).Output.Should().MatchRegex(@"(?m)^\s*scm\s");

        var top = await RunAsync("", "__complete", "bash", "sc");
        top.Output.Should().Contain("scm");
        var verbs = await RunAsync("", "__complete", "bash", "scm", "");
        verbs.Output.Should().Contain("list").And.Contain("add").And.Contain("set").And.Contain("remove");
    }

    private async Task AddWorkAsync()
    {
        var add = await RunAsync(
            Secret + "\n",
            "scm",
            "add",
            "work",
            "--type",
            "gitlab",
            "--url",
            "https://gitlab.example.com",
            "--token-stdin"
        );
        add.Code.Should().Be(0, add.Error);
    }

    [Fact]
    public async Task AliasCommandsAddReplaceListAndRemoveNormalisedAliases()
    {
        await AddWorkAsync();

        var empty = await RunAsync("", "scm", "alias", "list", "work");
        empty.Code.Should().Be(0, empty.Error);
        empty.Output.Should().Contain("SCM work has no alias");

        var add = await RunAsync("", "scm", "alias", "add", "work", "https://Git-Alias.example.com/");
        add.Code.Should().Be(0, add.Error);
        add.Output.Should().Contain("Added an alias of SCM work.").And.Contain("https://git-alias.example.com");
        (await RunAsync("", "scm", "alias", "add", "WORK", "SSH-Alias")).Code.Should().Be(0);

        var list = await RunAsync("", "scm", "alias", "list", "work");
        list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should()
            .Equal("https://git-alias.example.com", "ssh-alias");

        var set = await RunAsync("", "scm", "alias", "set", "work", "ssh-alias", "ssh://git@ssh-alias:2222");
        set.Code.Should().Be(0, set.Error);
        var json = JsonNode.Parse((await RunAsync("", "scm", "alias", "list", "work", "--json")).Output)!;
        json["aliases"]!
            .AsArray()
            .Select(node => node!.GetValue<string>())
            .Should()
            .Equal("https://git-alias.example.com", "ssh://ssh-alias:2222");

        var scmList = await RunAsync("", "scm", "list");
        scmList.Output.Should().Contain("aliases: https://git-alias.example.com, ssh://ssh-alias:2222");
        scmList.Output.Should().NotContain(Secret);
        var scmJson = JsonNode.Parse((await RunAsync("", "scm", "list", "--json")).Output)!["scm"]![0]!;
        scmJson["aliases"]!.AsArray().Should().HaveCount(2);

        var remove = await RunAsync("", "scm", "alias", "remove", "work", "HTTPS://git-alias.example.com");
        remove.Code.Should().Be(0, remove.Error);
        (await RunAsync("", "scm", "alias", "list", "work")).Output.Trim().Should().Be("ssh://ssh-alias:2222");

        // a rename keeps them
        (await RunAsync("", "scm", "set", "work", "--rename", "corp")).Code.Should().Be(0);
        (await RunAsync("", "scm", "alias", "list", "corp")).Output.Trim().Should().Be("ssh://ssh-alias:2222");
    }

    [Theory]
    [InlineData(new[] { "list", "nope" }, "No SCM is named 'nope'")]
    [InlineData(new[] { "add", "nope", "alias-host" }, "No SCM is named 'nope'")]
    [InlineData(new[] { "add", "work", "ssh-alias" }, "already an alias")]
    [InlineData(new[] { "add", "work", "https://gitlab.example.com/" }, "own URL")]
    [InlineData(new[] { "add", "work", "ftp://elsewhere" }, "not an alias URL")]
    [InlineData(new[] { "add", "work", "https://me:secret-pw@alias.example.com" }, "user name or password")]
    [InlineData(new[] { "set", "work", "unknown-alias", "other-alias" }, "'unknown-alias' is not an alias")]
    [InlineData(new[] { "set", "work", "ssh-alias", "gitlab.example.com" }, "own URL host")]
    [InlineData(new[] { "remove", "work", "unknown-alias" }, "'unknown-alias' is not an alias")]
    public async Task AliasFailuresGoToStderrWithExitOne(string[] args, string message)
    {
        await AddWorkAsync();
        (await RunAsync("", "scm", "alias", "add", "work", "ssh-alias")).Code.Should().Be(0);

        var result = await RunAsync("", ["scm", "alias", .. args]);

        result.Code.Should().Be(1);
        result.Error.Should().Contain("harness scm alias " + args[0] + ":").And.Contain(message);
        result.Error.Should().NotContain("secret-pw").And.NotContain(Secret);
        (await RunAsync("", "scm", "alias", "list", "work")).Output.Trim().Should().Be("ssh-alias");
    }
}
