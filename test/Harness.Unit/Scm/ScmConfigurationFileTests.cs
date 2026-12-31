using AwesomeAssertions;
using Harness.Infrastructure.Scm;
using Harness.Scm;
using Xunit;

namespace Harness.Unit.Scm;

public sealed class ScmConfigurationFileTests : IDisposable
{
    private const string Secret = "glpat-AbCdEf0123456789xyz";
    private readonly string _directory = Directory.CreateTempSubdirectory("harness-scm-").FullName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_directory, "scm.toml");

    private ScmConfigurationFile Store() => new(FilePath, name => _environment.GetValueOrDefault(name));

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task EntriesPersistInScmTomlBesideTheGlobalConfigurationWithTheirTokenMasked()
    {
        ScmConfigurationFile.ForGlobal(Path.Combine(_directory, "config.toml")).FilePath.Should().Be(FilePath);

        var added = await Store()
            .AddAsync(new ScmEntryInput("work", "GitLab", "https://gitlab.example.com/", Secret, null), Token);

        added.Endpoint.Kind.Should().Be(ScmKind.Gitlab);
        added.Endpoint.BaseUrl.AbsoluteUri.Should().Be("https://gitlab.example.com/");
        added.MaskedToken.Should().Be("****9xyz");
        added.TokenSource.Should().Be(ScmTokenSource.Stored);
        added.TokenAvailable.Should().BeTrue();

        var text = await File.ReadAllTextAsync(FilePath, Token);
        text.Should()
            .Contain("[scm.work]")
            .And.Contain("type = \"gitlab\"")
            .And.Contain("url = \"https://gitlab.example.com\"");
        text.Should().Contain("token_protected = \"").And.NotContain(Secret).And.NotContain("token = ");

        var fresh = Store();
        fresh.List().Should().ContainSingle().Which.Should().BeEquivalentTo(added);
        fresh.Find("WORK")!.Name.Should().Be("work");
        fresh.Find("other").Should().BeNull();
        fresh.List().Select(entry => entry.ToString()).Should().NotContain(line => line.Contains(Secret));
        fresh.Resolve("work").Token.Should().Be(Secret);
        fresh.Resolve("work").ToString().Should().NotContain(Secret);
    }

    [Fact]
    public async Task MissingFileMeansNoScmAndNoFileIsCreatedByReads()
    {
        Store().List().Should().BeEmpty();
        Store().Inspect().Exists.Should().BeFalse();
        File.Exists(FilePath).Should().BeFalse();
        (await Store().RemoveAsync("none", Token)).Should().BeFalse();
    }

    [Theory]
    [InlineData("-bad", "gitlab", "https://h", Secret, null, "name")]
    [InlineData("has space", "gitlab", "https://h", Secret, null, "name")]
    [InlineData("ok", "bitbucket", "https://h", Secret, null, "Unknown SCM type 'bitbucket'")]
    [InlineData("ok", "gitlab", "gitlab.example.com", Secret, null, "http")]
    [InlineData("ok", "gitlab", "https://h?x=1", Secret, null, "base address")]
    [InlineData("ok", "gitlab", "https://h", null, null, "token is required")]
    [InlineData("ok", "gitlab", "https://h", Secret, "GL_TOKEN", "not both")]
    [InlineData("ok", "gitlab", "https://h", null, "1BAD", "environment variable name")]
    [InlineData("ok", "gitlab", "https://h", "two words", null, "whitespace")]
    public async Task InvalidEntriesAreRefusedWithTheReasonAndNothingIsWritten(
        string name,
        string type,
        string address,
        string? token,
        string? variable,
        string reason
    )
    {
        var add = () => Store().AddAsync(new ScmEntryInput(name, type, address, token, variable), Token);

        var failure = await add.Should().ThrowAsync<ScmConfigurationException>();
        failure.Which.Message.Should().Contain(reason).And.NotContain(Secret);
        File.Exists(FilePath).Should().BeFalse();
    }

    [Fact]
    public async Task GithubEntriesAreStoredWithTheirType()
    {
        await Store().AddAsync(new ScmEntryInput("hub", "GitHub", "https://github.com/", Secret, null), Token);

        (await File.ReadAllTextAsync(FilePath, Token)).Should().Contain("type = \"github\"");
        var entry = Store().Find("hub")!;
        entry.Endpoint.Kind.Should().Be(ScmKind.Github);
        entry.Endpoint.BaseUrl.AbsoluteUri.Should().Be("https://github.com/");
    }

    [Fact]
    public async Task NamesAreUniqueIgnoringCase()
    {
        await Store().AddAsync(new ScmEntryInput("Forge", "forgejo", "https://git.example.org", Secret, null), Token);

        var duplicate = () =>
            Store().AddAsync(new ScmEntryInput("forge", "gitlab", "https://gitlab.com", Secret, null), Token);

        (await duplicate.Should().ThrowAsync<ScmConfigurationException>())
            .Which.Message.Should()
            .Contain("already exists");
        Store().List().Should().ContainSingle();
    }

    [Fact]
    public async Task UpdatesRenameRetargetAndSwitchBetweenStoredAndEnvironmentTokens()
    {
        var store = Store();
        await store.AddAsync(new ScmEntryInput("a", "gitlab", "https://one.example.com", Secret, null), Token);
        await store.AddAsync(new ScmEntryInput("b", "forgejo", "https://two.example.com", Secret, null), Token);

        var renamed = await store.UpdateAsync(
            "A",
            new ScmEntryChange(Address: "https://one.example.com/gitlab/", Rename: "alpha"),
            Token
        );
        renamed.Name.Should().Be("alpha");
        renamed.Endpoint.BaseUrl.AbsoluteUri.Should().Be("https://one.example.com/gitlab");

        var toB = () => store.UpdateAsync("alpha", new ScmEntryChange(Rename: "B"), Token);
        (await toB.Should().ThrowAsync<ScmConfigurationException>()).Which.Message.Should().Contain("already exists");

        var env = await store.UpdateAsync("alpha", new ScmEntryChange(TokenEnv: "GL_TOKEN"), Token);
        env.TokenSource.Should().Be(ScmTokenSource.Environment);
        env.TokenAvailable.Should().BeFalse();
        env.MaskedToken.Should().BeEmpty();
        (await File.ReadAllTextAsync(FilePath, Token)).Should().Contain("token_env = \"GL_TOKEN\"");
        var resolve = () => store.Resolve("alpha");
        resolve.Should().Throw<ScmConfigurationException>().WithMessage("*GL_TOKEN*not set*");

        _environment["GL_TOKEN"] = "env-token-0123456789";
        store.Find("alpha")!.MaskedToken.Should().Be("****6789");
        store.Resolve("alpha").Token.Should().Be("env-token-0123456789");

        var stored = await store.UpdateAsync(
            "alpha",
            new ScmEntryChange(Type: "forgejo", Token: "new-token-abcdefgh"),
            Token
        );
        stored.TokenSource.Should().Be(ScmTokenSource.Stored);
        stored.Endpoint.Kind.Should().Be(ScmKind.Forgejo);
        (await File.ReadAllTextAsync(FilePath, Token))
            .Should()
            .NotContain("token_env")
            .And.Contain("token_protected")
            .And.NotContain("new-token-abcdefgh");
        Store().Resolve("alpha").Token.Should().Be("new-token-abcdefgh");

        Store().List().Select(entry => entry.Name).Should().Equal("alpha", "b");
        var missing = () => store.UpdateAsync("zeta", new ScmEntryChange(Type: "gitlab"), Token);
        await missing.Should().ThrowAsync<ScmConfigurationException>().WithMessage("No SCM is named 'zeta'.");
    }

    [Fact]
    public async Task RemovingKeepsTheOtherEntries()
    {
        var store = Store();
        await store.AddAsync(new ScmEntryInput("a", "gitlab", "https://a.example.com", Secret, null), Token);
        await store.AddAsync(new ScmEntryInput("b.dotted", "gitlab", "https://b.example.com", Secret, null), Token);

        (await store.RemoveAsync("A", Token)).Should().BeTrue();
        (await store.RemoveAsync("a", Token)).Should().BeFalse();

        Store().List().Should().ContainSingle().Which.Name.Should().Be("b.dotted");
        (await File.ReadAllTextAsync(FilePath, Token)).Should().Contain("[scm.\"b.dotted\"]");
    }

    [Fact]
    public async Task TokensWithQuotesAndBackslashesRoundTrip()
    {
        const string Odd = "to\"ken\\with'quotes";
        await Store().AddAsync(new ScmEntryInput("x", "forgejo", "http://localhost:3000", Odd, null), Token);

        Store().Resolve("x").Token.Should().Be(Odd);
    }

    [Fact]
    public async Task MalformedFilesAreReportedWithoutEchoingTokens()
    {
        await File.WriteAllTextAsync(FilePath, $"[scm.a]\ntype = \"gitlab\"\ntoken = \"{Secret}\"\n", Token);
        var missingUrl = () => Store().List();
        missingUrl
            .Should()
            .Throw<ScmConfigurationException>()
            .Which.Message.Should()
            .Contain("'url' is missing")
            .And.NotContain(Secret);

        await File.WriteAllTextAsync(FilePath, $"[scm.a\ntoken = \"{Secret}\"\n", Token);
        var broken = Store().Inspect();
        broken.Exists.Should().BeTrue();
        broken.Error.Should().Contain("not valid TOML").And.NotContain(Secret);

        await File.WriteAllTextAsync(FilePath, "[scm.a]\ntype = \"gitlab\"\nurl = 3\n", Token);
        Store().Inspect().Error.Should().Contain("'url' must be a string");
    }

    [Fact]
    public async Task WrittenFilesAreOwnerOnlyAndWiderPermissionsAreReportedThenTightened()
    {
        await Store().AddAsync(new ScmEntryInput("a", "gitlab", "https://a.example.com", Secret, null), Token);
        var written = Store().Inspect();
        written.OwnerOnly.Should().BeTrue(written.PermissionDetail);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(FilePath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // a file created by hand: inherited ACL on Windows, the umask's mode elsewhere
        var text = await File.ReadAllTextAsync(FilePath, Token);
        File.Delete(FilePath);
        await File.WriteAllTextAsync(FilePath, text, Token);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }

        var wide = Store().Inspect();
        wide.OwnerOnly.Should().BeFalse();
        wide.PermissionDetail.Should().NotBeEmpty();

        await Store().UpdateAsync("a", new ScmEntryChange(Type: "gitlab"), Token);
        Store().Inspect().OwnerOnly.Should().BeTrue();
        Directory.GetFiles(_directory, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task AliasesAreStoredNormalisedBesideTheOtherFieldsAndKeptByLaterWrites()
    {
        var store = Store();
        var added = await store.AddAsync(
            new ScmEntryInput(
                "work",
                "gitlab",
                "https://gitlab.example.com",
                Secret,
                null,
                ["https://Git-Alias.example.com/", " SSH-Alias "]
            ),
            Token
        );
        added.Endpoint.Aliases.Select(alias => alias.Text).Should().Equal("https://git-alias.example.com", "ssh-alias");

        var text = await File.ReadAllTextAsync(FilePath, Token);
        text.Should()
            .Contain("aliases = [\"https://git-alias.example.com\", \"ssh-alias\"]")
            .And.Contain("token_protected")
            .And.NotContain(Secret);

        // a write that does not touch them keeps them, and a rename takes them along
        await store.UpdateAsync("work", new ScmEntryChange(Type: "gitlab", Rename: "corp"), Token);
        var renamed = Store().Find("corp")!;
        renamed
            .Endpoint.Aliases.Select(alias => alias.Text)
            .Should()
            .Equal("https://git-alias.example.com", "ssh-alias");
        Store().Resolve("corp").Token.Should().Be(Secret);
        Store().Resolve("corp").Endpoint.Aliases.Should().HaveCount(2);

        var edited = await store.UpdateAliasesAsync(
            "CORP",
            aliases => ScmAliasEdits.Replace(aliases, "SSH-ALIAS", "ssh://git@ssh-alias:2222"),
            Token
        );
        edited
            .Endpoint.Aliases.Select(alias => alias.Text)
            .Should()
            .Equal("https://git-alias.example.com", "ssh://ssh-alias:2222");

        var cleared = await store.UpdateAsync("corp", new ScmEntryChange(Aliases: []), Token);
        cleared.Endpoint.Aliases.Should().BeEmpty();
        (await File.ReadAllTextAsync(FilePath, Token)).Should().NotContain("aliases");

        await store.UpdateAsync("corp", new ScmEntryChange(Aliases: ["ssh-alias"]), Token);
        (await store.RemoveAsync("corp", Token)).Should().BeTrue();
        (await File.ReadAllTextAsync(FilePath, Token)).Should().NotContain("ssh-alias");
    }

    [Theory]
    [InlineData(new[] { "ssh-alias", "SSH-ALIAS" }, "already an alias")]
    [InlineData(new[] { "https://gitlab.example.com/" }, "own URL")]
    [InlineData(new[] { "gitlab.example.com" }, "own URL host")]
    [InlineData(new[] { "ftp://elsewhere" }, "not an alias URL")]
    public async Task InvalidAliasesAreRefusedAndNothingIsWritten(string[] aliases, string message)
    {
        var add = () =>
            Store()
                .AddAsync(
                    new ScmEntryInput("work", "gitlab", "https://gitlab.example.com", Secret, null, aliases),
                    Token
                );

        (await add.Should().ThrowAsync<ScmConfigurationException>()).Which.Message.Should().Contain(message);
        File.Exists(FilePath).Should().BeFalse();
    }

    [Fact]
    public async Task ANewUrlCannotEqualAKeptAliasAndUnknownAliasesAreReported()
    {
        var store = Store();
        await store.AddAsync(
            new ScmEntryInput(
                "work",
                "gitlab",
                "https://gitlab.example.com",
                Secret,
                null,
                ["https://alias.example.com"]
            ),
            Token
        );

        var retarget = () => store.UpdateAsync("work", new ScmEntryChange(Address: "https://alias.example.com"), Token);
        (await retarget.Should().ThrowAsync<ScmConfigurationException>()).Which.Message.Should().Contain("own URL");

        var unknown = () => store.UpdateAliasesAsync("work", aliases => ScmAliasEdits.Remove(aliases, "other"), Token);
        (await unknown.Should().ThrowAsync<ScmConfigurationException>())
            .Which.Message.Should()
            .Contain("'other' is not an alias")
            .And.Contain("https://alias.example.com");

        var missing = () => store.UpdateAliasesAsync("zeta", aliases => ScmAliasEdits.Add(aliases, "x"), Token);
        await missing.Should().ThrowAsync<ScmConfigurationException>().WithMessage("No SCM is named 'zeta'.");
    }

    [Fact]
    public async Task FilesWithoutAliasesReadAsBeforeAndMalformedAliasesAreReported()
    {
        await WriteEntryAsync(
            """
            token_env = "A_TOKEN"
            """
        );
        Store().Find("a")!.Endpoint.Aliases.Should().BeEmpty();

        await WriteEntryAsync(
            """
            aliases = "b"
            """
        );
        Store().Inspect().Error.Should().Contain("'aliases' must be an array of strings");

        await WriteEntryAsync(
            """
            aliases = ["ftp://b"]
            """
        );
        Store().Inspect().Error.Should().Contain("[scm.a]").And.Contain("not an alias URL");
    }

    private static readonly ScmTokenExpiry March = ScmTokenExpiry.Parse("2027-03-01")!;

    [Fact]
    public async Task AnExpiryIsKeptWithItsTokenAndGoesWithIt()
    {
        var store = Store();
        await store.AddAsync(new ScmEntryInput("a", "gitlab", "https://a.example.com", Secret, null), Token);
        store.Find("a")!.Expiry.Should().BeNull("nobody asked the server yet");

        var tested = store.Resolve("a");
        await store.RecordExpiryAsync(tested, March, Token);
        Store().Find("a")!.Expiry.Should().Be(March);
        (await File.ReadAllTextAsync(FilePath, Token))
            .Should()
            .Contain("token_expires = \"2027-03-01\"")
            .And.NotContain("token_expires_for");

        await store.UpdateAsync("a", new ScmEntryChange(Rename: "b", Aliases: ["ssh-a"]), Token);
        store.Find("b")!.Expiry.Should().Be(March, "it is still the same token");
        await store.RecordExpiryAsync(store.Resolve("b"), ScmTokenExpiry.Never, Token);
        Store().Find("b")!.Expiry.Should().Be(ScmTokenExpiry.Never, "no expiry is told apart from unknown");

        (await store.UpdateAsync("b", new ScmEntryChange(Address: "https://b.example.com"), Token))
            .Expiry.Should()
            .BeNull();
        await store.RecordExpiryAsync(store.Resolve("b"), March, Token);
        (await store.UpdateAsync("b", new ScmEntryChange(Token: "another-token-0123"), Token)).Expiry.Should().BeNull();
        (await File.ReadAllTextAsync(FilePath, Token)).Should().NotContain("token_expires");

        // a test that ends after its token was replaced says nothing about the new one
        await store.RecordExpiryAsync(tested with { Endpoint = store.Find("b")!.Endpoint }, March, Token);
        store.Find("b")!.Expiry.Should().BeNull();
    }

    [Fact]
    public async Task AVariablesExpiryIsShownOnlyForTheValueItWasReadFor()
    {
        var store = Store();
        await store.AddAsync(new ScmEntryInput("a", "gitlab", "https://a.example.com", null, "GL_TOKEN"), Token);
        _environment["GL_TOKEN"] = Secret;
        await store.RecordExpiryAsync(store.Resolve("a"), March, Token);
        store.Find("a")!.Expiry.Should().Be(March);

        _environment["GL_TOKEN"] = "another-token-0123456789";
        Store().Find("a")!.Expiry.Should().BeNull();
        _environment.Remove("GL_TOKEN");
        Store().Find("a")!.Expiry.Should().BeNull();
        _environment["GL_TOKEN"] = Secret;
        Store().Find("a")!.Expiry.Should().Be(March);
        (await File.ReadAllTextAsync(FilePath, Token)).Should().NotContain(Secret);

        (await store.UpdateAsync("a", new ScmEntryChange(TokenEnv: "OTHER"), Token)).Expiry.Should().BeNull();
        (await File.ReadAllTextAsync(FilePath, Token)).Should().NotContain("token_expires");
    }

    [Fact]
    public async Task AFileWithoutOrWithAnUnreadableExpiryReadsAsBeforeWithTheDateUnknown()
    {
        foreach (var line in new[] { "token_expires = \"some day\"", "token_expires = 2027-03-01", "" })
        {
            await WriteEntryAsync("token_protected = \"x\"\n" + line);
            Store().Inspect().Error.Should().BeEmpty();
            Store().Find("a")!.Expiry.Should().BeNull();
        }

        // a plain token typed over an encrypted one is another token than the date's
        await WriteEntryAsync($"token = \"{Secret}\"\ntoken_expires = \"2027-03-01\"");
        var entry = Store().Find("a")!;
        (entry.TokenAvailable, entry.Expiry).Should().Be((true, null));
    }

    [Fact]
    public async Task AnUnchangedExpiryDoesNotWriteTheFile()
    {
        var store = Store();
        await store.AddAsync(new ScmEntryInput("a", "gitlab", "https://a.example.com", Secret, null), Token);
        await store.RecordExpiryAsync(store.Resolve("a"), March, Token);
        await File.AppendAllTextAsync(FilePath, "# still here\n", Token);

        await store.RecordExpiryAsync(store.Resolve("a"), March, Token);

        (await File.ReadAllTextAsync(FilePath, Token)).Should().Contain("# still here");
    }

    private Task WriteEntryAsync(string line) =>
        File.WriteAllTextAsync(
            FilePath,
            $"""
            [scm.a]
            type = "gitlab"
            url = "https://a.example.com"
            {line}

            """,
            Token
        );
}
