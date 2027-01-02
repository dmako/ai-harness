using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Cli.Memory;
using Harness.Infrastructure.Processes.Shared;

namespace Harness.Cli;

internal sealed class ProviderServeSettings
{
    public string Spec { get; init; } = "";

    /// <summary>Whether the background measurer starts it, and may stop it.</summary>
    public bool Measuring { get; init; }
}

/// <summary>The detached broker of one shared provider server, started by its first session.</summary>
internal sealed class ProviderServeCommand(CliErrorOutput error)
{
    public Task<int> ExecuteAsync(ProviderServeSettings settings, CancellationToken cancellationToken) =>
        SharedServerHost.RunAsync(settings.Spec, settings.Measuring, error.Writer, cancellationToken);
}

/// <summary>The shared provider servers as harness providers sessions shows and changes them.</summary>
internal static class SharedServerListing
{
    public static SharedServerFiles Files(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "shared-servers"));

    public static JsonObject Json(SharedServerRecord record)
    {
        var json = record.ToJson();
        json["id"] = record.Key;
        return json;
    }

    /// <summary>One line: key, root, provider and state.</summary>
    public static string Line(SharedServerRecord record, Func<string, string> home) =>
        $"{record.Key[..8], -9} {home(record.Root), -46} {record.Provider} (shared): {Summary(record)}";

    /// <summary>"ready, 2 sessions, 1.2 GB": the state first, then what it says.</summary>
    public static string Summary(SharedServerRecord record)
    {
        List<string> parts = [State(record), record.Clients is 1 ? "1 session" : record.Clients + " sessions"];
        if (record.MemoryBytes > 0)
        {
            parts.Add((record.MemoryBytes / (double)(1L << 30)).ToString("F1", CultureInfo.InvariantCulture) + " GB");
        }

        if (record.Restarts > 0)
        {
            parts.Add(record.Restarts is 1 ? "restarted once" : "restarted " + record.Restarts + " times");
        }

        if (record.Measuring)
        {
            parts.Add("started by the background measuring");
        }

        return string.Join(", ", parts);
    }

    public static string State(SharedServerRecord record) =>
        record.State switch
        {
            "ready" => "ready",
            "stopping" => "stopping",
            _ when record.ServerPid is 0 => "waiting for its first session",
            _ => "loading",
        };

    /// <summary>Asks the broker to stop or restart its server; false when it does not answer.</summary>
    public static async Task<bool> ChangeAsync(SharedServerRecord record, string verb, CancellationToken token) =>
        await SharedServers.ControlAsync(record.Key, verb, token).ConfigureAwait(false) is { } answer
        && answer["ok"]?.GetValue<bool>() is true;
}
