using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.ProviderWorker;

Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false);
if (Environment.GetEnvironmentVariable("HARNESS_FAKE_AGENT") is { Length: > 0 } agent)
{
    Environment.ExitCode = await AgentWorker.RunAsync(agent, args);
    return;
}
var mode = args.FirstOrDefault() ?? "normal";
if (mode is "descendant")
{
    // Renamed into place: waiters poll File.Exists and must never read a created but still empty file.
    var pending = args[1] + ".tmp";
    await File.WriteAllTextAsync(pending, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    File.Move(pending, args[1]);
    await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
    return;
}
var directory = args.Length > 1 ? args[1] : "";

// HARNESS_PROVIDER_STARTS: a file that gets this process's id, one line per start (shared server tests).
if (Environment.GetEnvironmentVariable("HARNESS_PROVIDER_STARTS") is { Length: > 0 } starts)
{
    await File.AppendAllTextAsync(starts, Environment.ProcessId + Environment.NewLine);
}
if (mode is "stderr")
{
    await Console.Error.WriteAsync(new string('x', 1024 * 1024));
    await Console.Error.WriteLineAsync("\nline-1\nline-2");
    await Console.Error.WriteLineAsync(
        Environment.GetEnvironmentVariable("HARNESS_PROVIDER_STDERR_FIXTURE") ?? "line-3"
    );
    await Console.Error.WriteLineAsync("line-4\nlast-line");
    await Console.Error.FlushAsync();
}
if (mode is "acl-start")
{
    // codebase-memory-mcp refusing to start next to Codex's sandbox ACLs on Windows (TASK-0282)
    await Console.Error.WriteLineAsync(
        "error: secure CLI coordination could not be created: C:\\Users\\me\\AppData grants mutation rights to untrusted identity S-1-5-21-1-2-3-1009"
    );
    await Console.Error.FlushAsync();
    Environment.Exit(1);
}
if (mode is "startup-spawn-exit")
{
    await SpawnAsync(directory);
    return;
}
using var writes = new SemaphoreSlim(1, 1);

// rate-limit: "<calls> <window ms>", counted as Roslyn-Backed-MCP does: every answered call of the last window, all
// sessions together; a refused call is not counted (TASK-0301).
var answered = new Queue<long>();

// <tool>.after: the calls asked for while that file exists, by tool
var held = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
while (await Console.In.ReadLineAsync() is { } line)
{
    _ = HandleAsync(line);
}

if (mode is "ignore-eof")
{
    await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
}

async Task HandleAsync(string line)
{
    try
    {
        var request = JsonNode.Parse(line)!.AsObject();
        var id = request["id"]?.DeepClone();
        if (id is null)
        {
            return;
        }

        var method = request["method"]!.GetValue<string>();
        JsonNode result;
        if (method is "initialize")
        {
            if (mode is "stall-start")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            }

            if (mode is "fail-start")
            {
                await Console.Error.WriteLineAsync("cannot initialize fixture");
                Environment.Exit(23);
            }
            result = new JsonObject
            {
                ["protocolVersion"] = request["params"]!["protocolVersion"]!.DeepClone(),
                ["serverInfo"] = new JsonObject { ["name"] = "provider-fixture", ["version"] = "1.0" },
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            };
        }
        else if (method is "tools/list")
        {
            var cursor = request["params"]?["cursor"]?.GetValue<string>();
            var page = Path.Combine(directory, cursor is null ? "tools-list.page" : "tools-list-next.page");
            if (File.Exists(page))
            {
                result = JsonNode.Parse(await File.ReadAllTextAsync(page))!;
            }
            else
            {
                var names = Directory.Exists(directory)
                    ? Directory
                        .GetFiles(directory, "*.json")
                        .Select(Path.GetFileNameWithoutExtension)
                        .Select(name =>
                            name!
                                .Replace(".result", "", StringComparison.Ordinal)
                                .Replace(".keyed", "", StringComparison.Ordinal)
                        )
                    : [];
                var tools = names
                    .Concat(new[] { "echo", "hang", "crash", "oversized", "spawn", "exit-after-spawn" })
                    .Distinct(StringComparer.Ordinal)
                    .Select(name =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["name"] = name,
                                ["inputSchema"] = new JsonObject { ["type"] = "object" },
                            }
                    )
                    .ToArray();
                result = new JsonObject { ["tools"] = new JsonArray(tools) };
            }
        }
        else if (method is "tools/call")
        {
            var tool = request["params"]!["name"]!.GetValue<string>();
            if (tool != Path.GetFileName(tool))
            {
                throw new InvalidDataException("Invalid fixture tool name.");
            }

            var arguments = request["params"]?["arguments"]?.DeepClone() ?? new JsonObject();
            // HARNESS_PROVIDER_CALLS: a file that gets each called tool's name, one line per call.
            if (Environment.GetEnvironmentVariable("HARNESS_PROVIDER_CALLS") is { Length: > 0 } calls)
            {
                await writes.WaitAsync(CancellationToken.None);
                try
                {
                    await File.AppendAllTextAsync(calls, tool + Environment.NewLine);
                }
                finally
                {
                    writes.Release();
                }
            }
            if (await RefusedAsync(tool))
            {
                await SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = new JsonObject
                        {
                            ["isError"] = true,
                            ["content"] = new JsonArray(
                                new JsonObject
                                {
                                    ["type"] = "text",
                                    ["text"] =
                                        """{"error":true,"category":"RateLimited","message":"The request rate limit was exceeded. Wait for the current rate-limit window to reset, then retry."}""",
                                }
                            ),
                        },
                    }
                );
                return;
            }
            if (Directory.Exists(directory))
            {
                await writes.WaitAsync(CancellationToken.None);
                try
                {
                    await File.WriteAllTextAsync(Path.Combine(directory, tool + ".args"), arguments.ToJsonString());
                }
                finally
                {
                    writes.Release();
                }
            }
            if (tool is "crash")
            {
                Environment.Exit(17);
            }

            if (tool is "hang")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            }

            if (tool is "oversized")
            {
                await Console.Out.WriteAsync(new string('x', 17 * 1024 * 1024));
                await Console.Out.FlushAsync();
                return;
            }
            // <tool>.gate: the tool's answers wait until the test removes the file
            while (File.Exists(Path.Combine(directory, tool + ".gate")))
            {
                await Task.Delay(10, CancellationToken.None);
            }

            // <tool>.after: how many calls are answered; the later ones wait until the test removes the file
            var after = Path.Combine(directory, tool + ".after");
            if (
                File.Exists(after)
                && held.AddOrUpdate(tool, 1, (_, calls) => calls + 1)
                    > int.Parse(await File.ReadAllTextAsync(after), CultureInfo.InvariantCulture)
            )
            {
                while (File.Exists(after))
                {
                    await Task.Delay(10, CancellationToken.None);
                }
            }

            var delay = Path.Combine(directory, tool + ".delay");
            if (File.Exists(delay))
            {
                await Task.Delay(
                    int.Parse(await File.ReadAllTextAsync(delay), CultureInfo.InvariantCulture),
                    CancellationToken.None
                );
            }

            if (tool is "spawn" or "exit-after-spawn")
            {
                await SpawnAsync(arguments["pid_file"]!.GetValue<string>());
            }

            var protocolError = Path.Combine(directory, tool + ".protocol-error");
            if (File.Exists(protocolError))
            {
                await SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32603,
                            ["message"] = await File.ReadAllTextAsync(protocolError),
                        },
                    }
                );
                return;
            }
            var fullResult = Path.Combine(directory, tool + ".result.json");
            // <tool>.keyed.json: {"key": argument name, or names (the first given counts; a number as its text),
            // "answers": {argument value: answer}, "errors": {argument value: answer of a failed call}, "default": answer}
            var keyed = Path.Combine(directory, tool + ".keyed.json");
            if (File.Exists(fullResult))
            {
                result = JsonNode.Parse(await File.ReadAllTextAsync(fullResult))!;
            }
            else if (File.Exists(keyed))
            {
                var table = JsonNode.Parse(await File.ReadAllTextAsync(keyed))!;
                var keys = table["key"] is JsonArray names
                    ? names.Select(name => name!.GetValue<string>()).ToArray()
                    : [table["key"]!.GetValue<string>()];
                var value = keys.Select(key => arguments[key]?.ToString()).FirstOrDefault(found => found is not null)
                    ?? "";
                var failure = table["errors"]?[value];
                var answer = failure ?? table["answers"]?[value] ?? table["default"];
                result = new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = answer?.ToJsonString() ?? "{}" }
                    ),
                };
                if (failure is not null)
                {
                    result["isError"] = true;
                }
            }
            else
            {
                var fixture = Path.Combine(directory, tool + ".json");
                var body = File.Exists(fixture)
                    ? await File.ReadAllTextAsync(fixture)
                    : JsonSerializer.Serialize(
                        new
                        {
                            arguments,
                            cwd = Environment.CurrentDirectory,
                            environment = Environment.GetEnvironmentVariable("HARNESS_PROVIDER_TEST"),
                            process_arguments = args,
                        }
                    );
                result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body }),
                };
                if (File.Exists(Path.Combine(directory, tool + ".error")))
                {
                    result["isError"] = true;
                }
            }
            if (tool is "exit-after-spawn")
            {
                await SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = result,
                    }
                );
                Environment.Exit(0);
            }
        }
        else if (method is "ping")
        {
            result = new JsonObject();
        }
        else
        {
            await SendAsync(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" },
                }
            );
            return;
        }
        await SendAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            }
        );
    }
    catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
    {
        await Console.Error.WriteLineAsync(error.GetType().Name);
    }
}

async Task<bool> RefusedAsync(string tool)
{
    var file = Path.Combine(directory, "rate-limit");
    if (!File.Exists(file))
    {
        return false;
    }

    await writes.WaitAsync(CancellationToken.None);
    try
    {
        var parts = (await File.ReadAllTextAsync(file)).Split(' ');
        var now = Environment.TickCount64;
        while (answered.TryPeek(out var first) && now - first >= long.Parse(parts[1], CultureInfo.InvariantCulture))
        {
            answered.Dequeue();
        }

        if (answered.Count < int.Parse(parts[0], CultureInfo.InvariantCulture))
        {
            answered.Enqueue(now);
            return false;
        }

        await File.AppendAllTextAsync(Path.Combine(directory, "refused.log"), tool + Environment.NewLine);
        return true;
    }
    finally
    {
        writes.Release();
    }
}

async Task SendAsync(JsonObject response)
{
    await writes.WaitAsync(CancellationToken.None);
    try
    {
        await Console.Out.WriteLineAsync(response.ToJsonString());
        await Console.Out.FlushAsync();
    }
    finally
    {
        writes.Release();
    }
}

static async Task SpawnAsync(string pidFile)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (
        string.Equals(
            Path.GetFileNameWithoutExtension(Environment.ProcessPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase
        )
    )
    {
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    }

    start.ArgumentList.Add("descendant");
    start.ArgumentList.Add(pidFile);
    using var child = Process.Start(start)!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!File.Exists(pidFile))
    {
        await Task.Delay(10, timeout.Token);
    }
}
