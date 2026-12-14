using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Harness.Core.Providers;

/// <summary>One observed call of a provider's tool: how long it took and how it failed, when it did.</summary>
public sealed record ProviderObservedCall(
    DateTimeOffset At,
    string Tool,
    long Ms,
    bool Ok,
    bool TimedOut = false,
    string Error = ""
);

/// <summary>
/// What a provider's server did that its settings bound (TASK-0243): each load, each call that took
/// <see cref="SlowCall"/> or longer, and each failure that names a limit (a timeout, a refused request, a full
/// workspace table, a path outside the sanctioned roots). One small file per provider and repository under the
/// machine's provider directory, the last <see cref="Kept"/> entries, written whole under a short retry; recording is
/// best effort and never fails a call. harness doctor and harness ui read it to propose settings from what was
/// measured.
/// </summary>
public sealed partial class ProviderObservations(string directory)
{
    /// <summary>The entries a file keeps, newest last.</summary>
    public const int Kept = 50;

    /// <summary>A call this slow is kept even when it succeeded: it is what a timeout is measured against.</summary>
    public static readonly TimeSpan SlowCall = TimeSpan.FromSeconds(5);

    /// <summary>A failure that is about a limit rather than the question (a symbol not found).</summary>
    [GeneratedRegex(
        @"ROSLYNMCP_[A-Z_]+|timed out|timer expired|timeout|rate limit|already tracking|sanctioned",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex LimitFailure { get; }

    /// <summary>The observations directory next to the global config: providers/observed.</summary>
    public static string DirectoryFor(string globalConfigurationPath) =>
        Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!,
            "providers",
            "observed"
        );

    /// <summary>Whether a call is worth keeping: a load, a slow call, or a failure about a limit.</summary>
    public static bool Worth(ProviderObservedCall call, bool load)
    {
        ArgumentNullException.ThrowIfNull(call);
        return load
            || call.TimedOut
            || call.Ms >= (long)SlowCall.TotalMilliseconds
            || !call.Ok && LimitFailure.IsMatch(call.Error);
    }

    /// <summary>Adds a call to the provider's file for the repository, dropping the oldest past <see cref="Kept"/>.</summary>
    public void Record(string provider, string root, ProviderObservedCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var path = PathFor(provider, root);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.CreateDirectory(directory);
                using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var calls = Parse(stream).ToList();
                calls.Add(call);
                var kept = calls.Skip(Math.Max(0, calls.Count - Kept)).ToArray();
                var text = Serialize(provider, root, kept);
                stream.SetLength(0);
                stream.Write(Encoding.UTF8.GetBytes(text));
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(20 * (attempt + 1));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>The provider's observed calls for the repository, oldest first; none when nothing was recorded.</summary>
    public IReadOnlyList<ProviderObservedCall> Read(string provider, string root)
    {
        try
        {
            using var stream = new FileStream(
                PathFor(provider, root),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite
            );
            return Parse(stream);
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            return [];
        }
    }

    private static ProviderObservedCall[] Parse(Stream stream)
    {
        if (stream.Length is 0)
        {
            return [];
        }

        try
        {
            var node = JsonNode.Parse(stream)?["calls"] as JsonArray;
            return node is null
                ? []
                : node.OfType<JsonObject>()
                    .Select(call => new ProviderObservedCall(
                        DateTimeOffset.TryParse(
                            (string?)call["at"],
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out var at
                        )
                            ? at
                            : DateTimeOffset.MinValue,
                        (string?)call["tool"] ?? "",
                        (long?)call["ms"] ?? 0,
                        (bool?)call["ok"] ?? true,
                        (bool?)call["timed_out"] ?? false,
                        (string?)call["error"] ?? ""
                    ))
                    .ToArray();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
        finally
        {
            stream.Position = 0;
        }
    }

    private static string Serialize(string provider, string root, IEnumerable<ProviderObservedCall> calls)
    {
        var array = new JsonArray();
        foreach (var call in calls)
        {
            var entry = new JsonObject
            {
                ["at"] = call.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                ["tool"] = call.Tool,
                ["ms"] = call.Ms,
                ["ok"] = call.Ok,
            };
            if (call.TimedOut)
            {
                entry["timed_out"] = true;
            }

            if (call.Error.Length > 0)
            {
                entry["error"] = call.Error.Length > 500 ? call.Error[..500] : call.Error;
            }

            array.Add((JsonNode)entry);
        }

        return new JsonObject
        {
            ["provider"] = provider,
            ["root"] = root,
            ["calls"] = array,
        }.ToJsonString();
    }

    /// <summary>One file per provider and repository, whichever spelling of the root (c:\ or C:\ on Windows).</summary>
    private string PathFor(string provider, string root)
    {
        var key = OperatingSystem.IsWindows() ? Path.GetFullPath(root).ToUpperInvariant() : Path.GetFullPath(root);
        return Path.Combine(
            directory,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\n" + key)))[..32] + ".json"
        );
    }
}
