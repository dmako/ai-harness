using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using Harness.Core.Providers;

namespace Harness.Integration.Providers;

/// <summary>
/// A provider's MCP server in this process, so that a test can decide each answer in code and see the order of the
/// calls. Calls are answered as they come, not one after another: a caller that asks two at once shows in the log.
/// </summary>
/// <param name="answer">A tool call's result for the tool and its arguments; the token ends with the server.</param>
internal sealed class InMemoryServer(Func<string, JsonObject, CancellationToken, Task<JsonObject>> answer)
    : IProviderProcessFactory,
        ISharedServerProbe
{
    /// <summary>Whether it stands for a shared server's broker, which is told of questions.</summary>
    public bool Shares { get; init; }

    /// <summary>Called with each question announced: whether it begins.</summary>
    public Action<bool>? Question { get; init; }

    public bool IsRunning(string key) => true;

    public IProviderProcess Start(ProviderProcessOptions options) => new Session(this);

    internal static JsonObject Text(string text, bool error = false) =>
        new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = error,
        };

    private sealed class Session : IProviderProcess
    {
        private readonly InMemoryServer _server;
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        private readonly SemaphoreSlim _writes = new(1, 1);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentBag<Task> _calls = [];
        private readonly Task _running;
        private int _stopped;

        internal Session(InMemoryServer server)
        {
            _server = server;
            Input = _input.Writer.AsStream();
            Output = _output.Reader.AsStream();
            _running = Task.Run(RunAsync, CancellationToken.None);
        }

        public int Id => 42;
        public Stream Input { get; }
        public Stream Output { get; }
        public Stream Error => Stream.Null;
        public Task<int> Completion => _exit.Task;

        public void KillTree()
        {
            if (Interlocked.Exchange(ref _stopped, 1) is 0)
            {
                _stop.Cancel();
                _exit.TrySetResult(-1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            KillTree();
            await _running;
            await Task.WhenAll(_calls);
            _writes.Dispose();
            _stop.Dispose();
        }

        private async Task RunAsync()
        {
            try
            {
                using var lines = new StreamReader(_input.Reader.AsStream(), new UTF8Encoding(false));
                while (await lines.ReadLineAsync(_stop.Token) is { } line)
                {
                    if (JsonNode.Parse(line) is JsonObject message)
                    {
                        Handle(message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // the server was stopped
            }
            finally
            {
                await _output.Writer.CompleteAsync();
            }
        }

        /// <summary>Notifications in the order they came; each call by itself.</summary>
        private void Handle(JsonObject message)
        {
            var method = message["method"]?.GetValue<string>();
            if (message["id"]?.DeepClone() is { } id)
            {
                _calls.Add(AnswerAsync(method, id, message["params"]));
            }
            else if (method is SharedServerMessages.Question)
            {
                _server.Question?.Invoke(message["params"]!["open"]!.GetValue<bool>());
            }
        }

        private async Task AnswerAsync(string? method, JsonNode id, JsonNode? parameters)
        {
            try
            {
                var result = method switch
                {
                    "initialize" => new JsonObject
                    {
                        ["protocolVersion"] = parameters!["protocolVersion"]!.DeepClone(),
                        ["serverInfo"] = new JsonObject { ["name"] = "in-memory", ["version"] = "1.0" },
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    },
                    "tools/call" => await _server.Answer(parameters!, _stop.Token),
                    _ => [],
                };
                var response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result,
                };
                await _writes.WaitAsync(_stop.Token);
                try
                {
                    await _output.Writer.WriteAsync(
                        Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"),
                        _stop.Token
                    );
                }
                finally
                {
                    _writes.Release();
                }
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
            {
                // the server was stopped
            }
        }
    }

    private Task<JsonObject> Answer(JsonNode parameters, CancellationToken cancellationToken) =>
        answer(
            parameters["name"]!.GetValue<string>(),
            parameters["arguments"]?.DeepClone().AsObject() ?? [],
            cancellationToken
        );
}
