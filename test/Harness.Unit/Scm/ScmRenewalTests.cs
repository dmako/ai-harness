using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Cli;
using Harness.Cli.Scm;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Scm;
using Harness.Scm;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Unit.Scm;

/// <summary>Renewing a GitLab token (TASK-0342): once, saved, and clear about every way it can end.</summary>
public sealed class ScmRenewalTests : IDisposable
{
    private const string Old = "glpat-old-token-0123456789";
    private const string New = "glpat-new-token-9876543210";
    private const string Page = "https://gitlab.example.com/-/user_settings/personal_access_tokens";
    private static readonly DateOnly Expires = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(90);
    private static readonly string Date = Expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private readonly string _directory = Directory.CreateTempSubdirectory("harness-scm-renew-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_directory, "scm.toml");
    private ScmConfigurationFile Store => new(FilePath, _ => null);

    /// <summary>The server of a test that lets a renewal go on beside it.</summary>
    private RotatingGitlab? _gitlab;

    public void Dispose()
    {
        _gitlab?.Dispose();
        Directory.Delete(_directory, true);
    }

    /// <summary>
    /// A GitLab with one token, as its rotate service and token reuse detection work: a rotation replaces the token, and
    /// one asked for with a replaced token revokes the token in use too.
    /// </summary>
    private sealed class RotatingGitlab : HttpMessageHandler
    {
        private readonly HashSet<string> _replaced = [];

        public string? Valid { get; private set; } = Old;
        public string Scopes { get; init; } = "\"api\"";
        public string ExpiresAt { get; set; } =
            "\"" + DateTime.UtcNow.AddDays(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\"";
        public List<string> Rotations { get; } = [];
        public int Requests { get; private set; }

        /// <summary>Runs once the token was replaced, before that is answered.</summary>
        public Func<Task>? Replaced { get; init; }

        /// <summary>The answer to a rotation instead of GitLab's own.</summary>
        public Func<HttpResponseMessage>? Answer { get; init; }

        /// <summary>Whether the rotation is refused, so nothing is replaced.</summary>
        public bool Refuses { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            var token = request.Headers.GetValues("PRIVATE-TOKEN").Single();
            if (request.Method == HttpMethod.Post)
            {
                request.RequestUri!.AbsolutePath.Should().Be("/api/v4/personal_access_tokens/self/rotate");
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Rotations.Add(body);
                if (_replaced.Contains(token))
                {
                    Valid = null;
                }

                if (token != Valid)
                {
                    return Unauthorized();
                }

                if (!Refuses)
                {
                    _replaced.Add(token);
                    Valid = New;
                    ExpiresAt = JsonNode.Parse(body)!["expires_at"]!.ToJsonString();
                }

                if (Replaced is { } replaced)
                {
                    await replaced();
                }

                if (Answer is { } answer)
                {
                    return answer();
                }

                return Json(
                    HttpStatusCode.OK,
                    $$"""{"id":5,"name":"harness","scopes":[{{Scopes}}],"expires_at":{{ExpiresAt}},"token":"{{New}}"}"""
                );
            }

            if (token != Valid)
            {
                return Unauthorized();
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v4/version" => Json(HttpStatusCode.OK, """{"version":"17.9.0"}"""),
                "/api/v4/user" => Json(HttpStatusCode.OK, """{"id":1,"username":"alice"}"""),
                _ => Json(HttpStatusCode.OK, $$"""{"id":4,"scopes":[{{Scopes}}],"expires_at":{{ExpiresAt}}}"""),
            };
        }

        private static HttpResponseMessage Unauthorized() =>
            Json(HttpStatusCode.Unauthorized, """{"error":"invalid_token","error_description":"Token was revoked."}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string type = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private Task<ScmEntry> AddAsync(string type = "gitlab", string? variable = null) =>
        Store.AddAsync(new("work", type, "https://gitlab.example.com", variable is null ? Old : null, variable), Token);

    private Task<ScmRenewal> RenewAsync(HttpMessageHandler gitlab, CancellationTokenSource? stop = null) =>
        ScmRenewals.RenewAsync(Store, "work", Expires, gitlab, stop?.Token ?? Token);

    private async Task<(int Code, string Output, string Error)> RunAsync(
        HttpMessageHandler gitlab,
        string stdin,
        string[] args,
        CancellationTokenSource? stop = null
    )
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var code = await CliApplication.RunConfiguredAsync(
            args,
            output,
            error,
            builder =>
            {
                builder.Services.AddSingleton(new ProjectLifecycle(Path.Combine(_directory, "config.toml")));
                builder.Services.AddSingleton(new CliInput(() => new StringReader(stdin)));
                builder.Services.AddSingleton(new ScmHttpOptions(gitlab));
            },
            null,
            stop?.Token ?? Token
        );
        (output.ToString() + error).Should().NotContain(Old).And.NotContain(New);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task ARenewedTokenIsStoredEncryptedWithItsDateAndTested()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab();

        var run = await RunAsync(gitlab, "y\n", ["scm", "renew", "work", "--expires", Date]);

        run.Code.Should().Be(0, run.Error);
        run.Error.Should().Contain("stops working at once, everywhere it is used").And.Contain(Date + "? [y/N]");
        run.Output.Should()
            .Contain("Renewed the token of SCM work")
            .And.Contain("signed in as alice")
            .And.Contain("expires " + Date);
        gitlab.Rotations.Should().Equal($$"""{"expires_at":"{{Date}}"}""");
        Store.Resolve("work").Token.Should().Be(New);
        Store.Find("work")!.Expiry!.Date.Should().Be(Date);
        (await File.ReadAllTextAsync(FilePath, Token))
            .Should()
            .Contain("token_protected")
            .And.Contain($"token_expires = \"{Date}\"")
            .And.NotContain(New)
            .And.NotContain(Old);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("n\n")]
    public async Task WithoutAYesNothingIsAskedOfGitlab(string answer)
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab();

        var run = await RunAsync(gitlab, answer, ["scm", "renew", "work"]);

        run.Code.Should().Be(1);
        run.Error.Should().Contain("not confirmed, nothing was changed");
        gitlab.Rotations.Should().BeEmpty();
        Store.Resolve("work").Token.Should().Be(Old);
    }

    [Fact]
    public async Task YesRenewsWithoutAskingForTheDefaultDateAndJsonStaysJson()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab();
        var expected = DateTime.UtcNow.AddDays(364).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var run = await RunAsync(gitlab, "", ["scm", "renew", "work", "--yes", "--json"]);

        run.Code.Should().Be(0, run.Error);
        run.Error.Should().BeEmpty();
        var json = JsonNode.Parse(run.Output)!;
        json["expiry"]!["date"]!.GetValue<string>().Should().Be(expected);
        json["test"]!["ok"]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [InlineData("tomorrow", "must be a date")]
    [InlineData("2020-01-01", "must be after today")]
    public async Task ADateThatCannotBeIsRefusedBeforeAnyCall(string date, string said)
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab();

        var run = await RunAsync(gitlab, "y\n", ["scm", "renew", "work", "--expires", date]);

        run.Code.Should().Be(1);
        run.Error.Should().Contain(said);
        gitlab.Requests.Should().Be(0);
    }

    [Fact]
    public async Task ADateGitlabRefusesIsReportedWithItsReasonAndTheOldTokenStays()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab
        {
            Refuses = true,
            Answer = () =>
                Json(
                    HttpStatusCode.BadRequest,
                    $$"""{"message":"400 Bad request - Expiration date must be before 2027-12-31 ({{Old}})","token":"{{New}}"}"""
                ),
        };

        var run = await RunAsync(gitlab, "", ["scm", "renew", "work", "--yes"]);

        run.Code.Should().Be(1);
        run.Error.Should()
            .Contain("Expiration date must be before 2027-12-31")
            .And.Contain("The old token is still in use")
            .And.NotContain("Token page");
        Store.Resolve("work").Token.Should().Be(Old).And.Be(gitlab.Valid);
        gitlab.Rotations.Should().ContainSingle();
    }

    [Fact]
    public async Task ARateLimitIsNotTriedAgain()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab
        {
            Refuses = true,
            Answer = () =>
            {
                var limited = Json(HttpStatusCode.TooManyRequests, "Retry later", "text/plain");
                limited.Headers.TryAddWithoutValidation("Retry-After", "0");
                return limited;
            },
        };

        (await RenewAsync(gitlab)).State.Should().Be(ScmRenewalState.Refused);
        gitlab.Rotations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("\"read_api\"", "\"2099-01-01\"", "neither the `self_rotate` nor the `api` scope")]
    [InlineData("\"granular\"", "\"2099-01-01\"", "fine-grained")]
    [InlineData("\"api\"", "\"2020-01-01\"", "expired on 2020-01-01")]
    [InlineData("\"api\"", "null", "no expiry date")]
    public async Task ATokenThatMayNotBeRenewedIsRefusedBeforeAnythingChanges(
        string scopes,
        string expires,
        string said
    )
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab { Scopes = scopes, ExpiresAt = expires };

        foreach (string[] args in new[] { new[] { "--yes" }, [] })
        {
            var run = await RunAsync(gitlab, "y\n", ["scm", "renew", "work", .. args]);

            run.Code.Should().Be(1);
            run.Error.Should().Contain(said).And.Contain("Create a new token").And.Contain("Token page: " + Page);
            run.Error.Should().NotContain("[y/N]");
        }

        gitlab.Rotations.Should().BeEmpty();
        Store.Resolve("work").Token.Should().Be(Old);
    }

    [Fact]
    public async Task ARejectedTokenIsNeverSentToTheRotation()
    {
        // GitLab revokes the whole family when a replaced token asks for a rotation
        await AddAsync();
        using var gitlab = new RotatingGitlab();
        (await RenewAsync(gitlab)).State.Should().Be(ScmRenewalState.Renewed);
        await Store.UpdateAsync("work", new ScmEntryChange(Token: Old), Token);

        var again = await RenewAsync(gitlab);

        again.State.Should().Be(ScmRenewalState.Refused);
        again.Message.Should().Contain("expired or revoked").And.Contain("Create a new token");
        again.Page.Should().Be(new Uri(Page));
        gitlab.Rotations.Should().ContainSingle();
        gitlab.Valid.Should().Be(New);
    }

    [Theory]
    [InlineData("gitlab", "GL_TOKEN_UNSET", "environment variable GL_TOKEN_UNSET", "set GL_TOKEN_UNSET to it")]
    [InlineData("forgejo", null, "do not expire", "nothing to renew")]
    [InlineData("github", null, "only be renewed on its website", "harness scm set work")]
    public async Task OtherTokensAreRefusedWithoutACallAndSayWhatToDo(
        string type,
        string? variable,
        string why,
        string what
    )
    {
        await AddAsync(type, variable);
        using var gitlab = new RotatingGitlab();

        var run = await RunAsync(gitlab, "y\n", ["scm", "renew", "work"]);

        run.Code.Should().Be(1);
        run.Error.Should().Contain(why).And.Contain(what);
        gitlab.Requests.Should().Be(0);
    }

    [Fact]
    public async Task WhenTheNewTokenCouldNotBeSavedGitlabIsNotAsked()
    {
        // a readable plain token, and a file where the key folder has to be
        await File.WriteAllTextAsync(
            FilePath,
            $"[scm.work]\ntype = \"gitlab\"\nurl = \"https://gitlab.example.com\"\ntoken = \"{Old}\"\n",
            Token
        );
        await File.WriteAllTextAsync(Path.Combine(_directory, "scm-keys"), "", Token);
        using var gitlab = new RotatingGitlab();

        var renewal = await RenewAsync(gitlab);

        renewal.State.Should().Be(ScmRenewalState.Refused);
        renewal.Message.Should().Contain("could not be saved").And.Contain("none was asked for");
        gitlab.Rotations.Should().BeEmpty();
        Store.Resolve("work").Token.Should().Be(Old);
    }

    [Fact]
    public async Task OfTwoRenewalsAtOnceOneRenewsAndTheOtherChangesNothing()
    {
        await AddAsync();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        _gitlab = new RotatingGitlab
        {
            Replaced = () =>
            {
                reached.TrySetResult();
                return gate.Task;
            },
        };

        var first = RenewAsync(_gitlab);
        await Task.WhenAny(reached.Task, first);
        var second = RenewAsync(_gitlab); // it has read the old token, and waits for the lock
        second.IsCompleted.Should().BeFalse();
        gate.SetResult();

        (await first).State.Should().Be(ScmRenewalState.Renewed);
        var refused = await second;
        refused.State.Should().Be(ScmRenewalState.Refused);
        refused.Message.Should().Contain("changed meanwhile");
        _gitlab.Rotations.Should().ContainSingle();
        Store.Resolve("work").Token.Should().Be(New).And.Be(_gitlab.Valid);
    }

    [Fact]
    public async Task AWriteThatWaitsTooLongForTheLockFailsWithoutChangingAnything()
    {
        await AddAsync();
        var before = await File.ReadAllTextAsync(FilePath, Token);
        await using var held = new FileStream(
            FilePath + ".lock",
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );

        await FluentActions
            .Awaiting(() => Store.RemoveAsync("work", Token))
            .Should()
            .ThrowAsync<ScmConfigurationException>()
            .WithMessage("*another harness process*nothing was changed*");
        (await File.ReadAllTextAsync(FilePath, Token)).Should().Be(before);
    }

    public static TheoryData<string> LostAnswers { get; } =
    ["connection", "timeout", "502", "html", "no token", "null", "proxy page", "sent twice"];

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task ALostAnswerNeedsANewTokenAndIsNotAskedForAgain(string how)
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab
        {
            Answer = () =>
                how switch
                {
                    "connection" => throw new HttpRequestException($"invalid response: {New}"),
                    "timeout" => throw new TaskCanceledException(),
                    "502" => Json(HttpStatusCode.BadGateway, $$"""{"message":"{{New}}"}"""),
                    "html" => Json(HttpStatusCode.OK, New, "text/html"),
                    "no token" => Json(HttpStatusCode.OK, $$"""{"tokens":"{{New}}"}"""),
                    "null" => Json(HttpStatusCode.OK, "null"),
                    "sent twice" => throw new InvalidOperationException("This request must not be sent twice."),
                    _ => Json(HttpStatusCode.Forbidden, $"<html>{New}</html>", "text/html"),
                },
        };

        var run = await RunAsync(gitlab, "", ["scm", "renew", "work", "--yes"]);

        run.Code.Should().Be(1);
        run.Output.Should().BeEmpty();
        run.Error.Should()
            .Contain("nobody can tell whether it replaced the token")
            .And.Contain("needs a new token now")
            .And.Contain("Do not renew this one again")
            .And.Contain("Token page: " + Page);
        gitlab.Rotations.Should().ContainSingle();

        // asked again all the same, it stops at the check, which has no effect at GitLab
        (await RenewAsync(gitlab)).State.Should().Be(ScmRenewalState.Refused);
        gitlab.Rotations.Should().ContainSingle();
    }

    [Fact]
    public async Task ANewTokenThatCannotBeSavedIsReportedAsLost()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab
        {
            Replaced = () =>
            {
                File.Delete(FilePath);
                Directory.CreateDirectory(FilePath); // nothing can be put in its place
                return Task.CompletedTask;
            },
        };

        var renewal = await RenewAsync(gitlab);

        renewal.State.Should().Be(ScmRenewalState.TokenLost);
        renewal.Message.Should().Contain("could not be saved").And.Contain("needs a new token now");
        renewal.Message.Should().NotContain(New).And.NotContain(Old);
        renewal.Page.Should().Be(new Uri(Page));
        gitlab.Rotations.Should().ContainSingle();
        Directory
            .GetFiles(_directory, "*.tmp")
            .Should()
            .BeEmpty("the encrypted token is not left behind in a file nobody reads");
    }

    [Fact]
    public async Task CancellingAfterGitlabWasAskedStillSavesTheNewToken()
    {
        await AddAsync();
        using var cancellation = new CancellationTokenSource();
        using var gitlab = new RotatingGitlab { Replaced = cancellation.CancelAsync };

        var run = await RunAsync(gitlab, "", ["scm", "renew", "work", "--yes"], cancellation);

        run.Code.Should().Be(0, run.Error);
        run.Output.Should().Contain("Renewed the token of SCM work");
        Store.Resolve("work").Token.Should().Be(New);
        Store.Find("work")!.Expiry!.Date.Should().NotBeNull();
    }

    [Fact]
    public async Task CancellingBeforeGitlabIsAskedChangesNothing()
    {
        await AddAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var gitlab = new RotatingGitlab();

        await FluentActions
            .Awaiting(() => RenewAsync(gitlab, cancellation))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        gitlab.Rotations.Should().BeEmpty();
        Store.Resolve("work").Token.Should().Be(Old);
    }

    [Fact]
    public async Task TheProcessWaitsForARenewalUnderWay()
    {
        await AddAsync();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        _gitlab = new RotatingGitlab
        {
            Replaced = () =>
            {
                reached.TrySetResult();
                return gate.Task;
            },
        };
        var renewing = RenewAsync(_gitlab);
        await Task.WhenAny(reached.Task, renewing);

        var settled = ScmRenewals.SettledAsync();
        settled.IsCompleted.Should().BeFalse();
        gate.SetResult();
        await settled.WaitAsync(Token);

        Store.Resolve("work").Token.Should().Be(New);
        (await renewing).State.Should().Be(ScmRenewalState.Renewed);
    }

    [Fact]
    public async Task ARequestThatNeverLeftIsNoLostToken()
    {
        await AddAsync();
        using var gitlab = new FakeScmServer();
        gitlab.Json(
            "GET",
            "/api/v4/personal_access_tokens/self",
            """{"scopes":["self_rotate"],"expires_at":"2099-01-01"}"""
        );
        using var broken = new Unconnected(gitlab);

        var renewal = await RenewAsync(broken);

        renewal.State.Should().Be(ScmRenewalState.Refused);
        renewal.Message.Should().Contain("not renewed").And.Contain("Cannot reach gitlab.example.com");
    }

    /// <summary>Answers GETs, and fails a POST before anything of it was sent.</summary>
    private sealed class Unconnected(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            request.Method == HttpMethod.Post
                ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
                : base.SendAsync(request, cancellationToken);
    }

    /// <summary>Sends every POST's body a second time, as a handler that retries or follows a redirect does.</summary>
    private sealed class Repeating(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Bodies { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            for (var time = 0; request.Content is { } content && time < 2; time++)
            {
                using var wire = new MemoryStream();
                await content.CopyToAsync(wire, cancellationToken);
                Bodies++;
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task NoHandlerCanSendTheRotationTwice()
    {
        await AddAsync();
        using var gitlab = new RotatingGitlab();
        using var repeating = new Repeating(gitlab);

        (await RenewAsync(repeating)).State.Should().Be(ScmRenewalState.TokenLost);

        repeating.Bodies.Should().Be(1);
        ((SocketsHttpHandler)ScmHttpClient.DirectHandler).AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public void AReplacedTokenNeverShowsAsText() =>
        new ScmReplacedToken(New, ScmTokenExpiry.Never).ToString().Should().NotContain(New).And.Contain("****3210");
}
