using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Ui.Api;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// What a refused request says (TASK-0347): the server's message as it is, or the request and its status when the
/// answer holds none. The status is the exception's <see cref="HarnessApiException.Status"/> either way.
/// </summary>
public sealed class RefusalTests
{
    [Fact]
    public async Task ARefusalSaysTheServersMessageWithoutTheStatus()
    {
        var read = await RefusedAsync(HttpStatusCode.Conflict, """{"error":"TASK-1 is claimed"}""");
        var write = await RefusedAsync(HttpStatusCode.BadRequest, """{"error":"TASK-1 is claimed"}""", write: true);

        (read.Message, read.Status).Should().Be(("TASK-1 is claimed", 409));
        (write.Message, write.Status).Should().Be(("TASK-1 is claimed", 400));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"error":null}""")]
    [InlineData("""{"error":""}""")]
    [InlineData("""{"error":"  "}""")]
    [InlineData("""{"error":7}""")]
    public async Task AnAnswerWithoutAMessageNamesTheRequestAndItsStatus(string? body)
    {
        // HTTP/2 and the browser give no reason phrase
        var bare = await RefusedAsync(HttpStatusCode.BadGateway, body, reason: "");
        var phrased = await RefusedAsync(HttpStatusCode.BadGateway, body, write: true);

        (bare.Message, bare.Status).Should().Be(("GET /api/search: failed with status 502", 502));
        phrased.Message.Should().Be("POST /api/search: failed with status 502 Bad Gateway");
    }

    private static async Task<HarnessApiException> RefusedAsync(
        HttpStatusCode status,
        string? body,
        string? reason = null,
        bool write = false
    )
    {
        using var handler = new Answer(() =>
            new HttpResponseMessage(status)
            {
                ReasonPhrase = reason,
                Content = body is null ? null : new StringContent(body, Encoding.UTF8),
            }
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1/") };
        var api = new HarnessApi(http);
        const string Path = "api/search?q=secret";
        Func<Task> asking = write
            ? () => api.PostAsync(Path, new(), UiJsonContext.Default.DictionaryStringString, CancellationToken.None)
            : () => api.ReadAsync(Path, CancellationToken.None);
        return (await asking.Should().ThrowAsync<HarnessApiException>()).Which;
    }

    private sealed class Answer(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(answer());
    }
}
