using System.Globalization;
using Harness.Cli.Memory;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Updates;

namespace Harness.Cli;

internal sealed class UpdateSettings
{
    public bool Check { get; init; }
    public bool Prerelease { get; init; }
}

/// <summary>
/// harness update: --check says whether GitHub has a newer release; without it the newest release is installed over
/// the running harness when newer. Either way GitHub is asked now (the user asked), and the answer kept for the
/// Machine page's daily check.
/// </summary>
internal sealed class UpdateCommand(
    BuildInformation build,
    ProjectLifecycle lifecycle,
    UpdateOptions options,
    TextWriter output,
    CliErrorOutput error
)
{
    public async Task<int> ExecuteAsync(UpdateSettings settings, CancellationToken cancellationToken)
    {
        var prerelease = settings.Prerelease || UpdateChecker.Configured(lifecycle.GlobalConfigurationPath).Prerelease;
        var checker = new UpdateChecker(
            Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!,
            options
        );
        var status = await checker.CheckAsync(build.Version, prerelease, refresh: true, cancellationToken);
        return settings.Check ? await ReportAsync(status) : await InstallAsync(status, cancellationToken);
    }

    private async Task<int> ReportAsync(UpdateStatus status)
    {
        var published = status.Published is { Length: >= 10 } date ? ", published " + date[..10] : "";
        await output.WriteLineAsync("current  " + status.Current, CancellationToken.None);
        await output.WriteLineAsync(
            "latest   " + (status.Latest is null ? "unknown" : status.Latest + published),
            CancellationToken.None
        );
        await output.WriteLineAsync(Verdict(status), CancellationToken.None);
        return 0;
    }

    private static string Verdict(UpdateStatus status) =>
        status switch
        {
            { Newer: true } => $"Version {status.Latest} is available ({status.Url}): 'harness update' installs it.",
            { Newer: false } => "Up to date.",
            { Latest: null } => "Could not check for a newer release: " + (status.Error ?? "no release found"),
            _ => $"This build ({status.Current}) is not a release version, so it cannot be compared.",
        };

    private async Task<int> InstallAsync(UpdateStatus status, CancellationToken cancellationToken)
    {
        if (status.Release is null)
        {
            await error.Writer.WriteLineAsync(
                "harness update: cannot find a newer release: " + (status.Error ?? "GitHub lists none"),
                CancellationToken.None
            );
            return 1;
        }
        if (status.Newer is not true)
        {
            await (
                status.Newer is false
                    ? output.WriteLineAsync(
                        $"harness {status.Current} is up to date (latest {status.Latest}).",
                        CancellationToken.None
                    )
                    : error.Writer.WriteLineAsync(
                        $"harness update: this build ({status.Current}) is not a release version; download {status.Latest} from {status.Url}",
                        CancellationToken.None
                    )
            );
            return status.Newer is false ? 0 : 1;
        }
        try
        {
            var result = await new UpdateInstaller(options).InstallAsync(
                status.Release,
                new Lines(output),
                cancellationToken
            );
            await output.WriteLineAsync(Summary(status.Current, result), CancellationToken.None);
            await output.WriteLineAsync(
                string.Join(Environment.NewLine, await ProvidersAsync(result.Directory, cancellationToken)),
                CancellationToken.None
            );
            return 0;
        }
        catch (Exception exception)
            when (exception
                    is UpdateException
                        or HttpRequestException
                        or IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
            )
        {
            await error.Writer.WriteLineAsync("harness update: " + exception.Message, CancellationToken.None);
            return 1;
        }
    }

    internal static string Summary(string current, UpdateResult result)
    {
        var lines = new List<string>
        {
            string.Create(
                CultureInfo.InvariantCulture,
                $"Updated harness {current} to {result.Version} in {result.Directory} ({result.Replaced.Count} files)."
            ),
        };
        lines.AddRange(result.Notes);
        if (result.Kept.Count > 0)
        {
            lines.Add(
                "Still running, deleted at the next start: " + string.Join(", ", result.Kept.Select(Path.GetFileName))
            );
        }
        lines.Add(
            "Restart harness ui and the desktop app if they are running, then run 'harness migrate' to bring projects up to date."
        );
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// The provider step of migrate, run by the harness just installed (it knows the new provider versions): 'harness
    /// migrate --providers --json' in <paramref name="directory"/>, answered as lines naming the providers moved and
    /// kept, or saying to run 'harness migrate' when it could not run.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ProvidersAsync(string directory, CancellationToken token)
    {
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "harness.exe" : "harness");
        var fallback = "Run 'harness migrate' to move the provider versions harness pinned to the new release's.";
        if (!File.Exists(executable))
        {
            return [fallback];
        }

        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // harness writes UTF-8 to a pipe; the default here would be the console's code page
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "migrate", "--providers", "--json" })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var read = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return ProviderLines(await read) is { } lines ? lines : [fallback];
        }
        catch (Exception exception)
            when (exception
                    is System.ComponentModel.Win32Exception
                        or IOException
                        or InvalidOperationException
                        or OperationCanceledException
            )
        {
            token.ThrowIfCancellationRequested();
            return [fallback];
        }
    }

    /// <summary>The provider items of 'harness migrate --providers --json' as lines; null when it is not that.</summary>
    internal static IReadOnlyList<string>? ProviderLines(string json)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        if (root?["machine"] is not System.Text.Json.Nodes.JsonObject machine)
        {
            return null;
        }

        var groups = new[] { machine }.Concat(
            (root["projects"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>()
        );
        List<string> lines = [];
        foreach (var group in groups)
        {
            foreach (
                var item in (
                    group["items"] as System.Text.Json.Nodes.JsonArray ?? []
                ).OfType<System.Text.Json.Nodes.JsonObject>()
            )
            {
                var state = item["state"]?.GetValue<string>() ?? "";
                var line = $"{item["target"]?.GetValue<string>()}: {item["detail"]?.GetValue<string>()}";
                lines.Add(
                    state switch
                    {
                        "updated" => "Provider moved: " + line,
                        "kept" => "Provider kept: " + line,
                        _ => $"Provider {state}: " + line,
                    }
                );
            }
        }

        return lines.Count > 0 ? lines : ["Provider versions: up to date."];
    }

    /// <summary>Each step of the update as a line, written as it happens.</summary>
    private sealed class Lines(TextWriter output) : IProgress<string>
    {
        public void Report(string value) => output.WriteLine(value);
    }
}
