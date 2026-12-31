using System.ComponentModel;
using System.Diagnostics;
using Harness.Cli.Memory;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Web;
using Microsoft.Extensions.Hosting;

namespace Harness.Cli.Ui;

internal sealed class UiSettings
{
    public string Address { get; init; } = UiHost.ConfiguredAddress;
    public bool NoOpen { get; init; }
    public bool Detach { get; init; }
    public bool Stop { get; init; }

    /// <summary>Set for a server --detach starts: the name of its run (--background, hidden).</summary>
    public string Background { get; init; } = "";
}

internal sealed class UiCommand(
    ProjectLifecycle lifecycle,
    UiProjectCatalog catalog,
    Harness.Infrastructure.Updates.UpdateOptions updates,
    TextWriter output,
    CliErrorOutput error
)
{
    public Task<int> ExecuteAsync(UiSettings settings, CancellationToken cancellationToken) =>
        (settings.Detach, settings.Stop) switch
        {
            (true, true) => throw new ArgumentException("use --detach or --stop, not both"),
            (true, _) => Background().DetachAsync(settings, cancellationToken),
            (_, true) => Background().StopAsync(settings, cancellationToken),
            _ when settings.Background.Length > 0 => ServeInBackgroundAsync(settings, cancellationToken),
            _ => ServeAsync(settings, null, cancellationToken),
        };

    private UiBackground Background() =>
        new(ServersDirectory(), ServerCommand, output, error.Writer, TryOpenBrowser)
        {
            BeforeKill = () =>
                Harness
                    .Infrastructure.Scm.ScmConfigurationFile.ForGlobal(lifecycle.GlobalConfigurationPath)
                    .UnlockedAsync(TimeSpan.FromMinutes(3)),
        };

    private string ServersDirectory() =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!, "ui-servers");

    /// <summary>This harness as a background server of <paramref name="address"/>.</summary>
    private static ProviderProcessOptions ServerCommand(string address, string instance)
    {
        var self = SharedServers.Self();
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        // the server runs in another folder: a relative configuration folder stays the same one
        if (Environment.GetEnvironmentVariable("HARNESS_CONFIG_DIR") is { Length: > 0 } configured)
        {
            environment["HARNESS_CONFIG_DIR"] = Path.GetFullPath(configured);
        }
        return self with
        {
            Arguments = [.. self.Arguments, "ui", "--no-open", "--addr", address, "--background", instance],
            Environment = environment,
        };
    }

    /// <summary>Serves as --detach's server: it holds the address's lock and ends when --stop asks.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
        Justification = "The watch is awaited in the finally block, before what it uses is disposed."
    )]
    private async Task<int> ServeInBackgroundAsync(UiSettings settings, CancellationToken cancellationToken)
    {
        var files = Background().Files(settings.Address);
        using var run = BackgroundServerRun.TryStart(files, settings.Background, BuildInformation.Current().Version);
        if (run is null)
        {
            await error.Writer.WriteLineAsync(
                "harness ui: another background server holds this address",
                CancellationToken.None
            );
            return 1;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watching = run.WatchStopAsync(stop);
        try
        {
            return await ServeAsync(settings, run, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            await stop.CancelAsync();
            await watching;
        }
    }

    private async Task<int> ServeAsync(
        UiSettings settings,
        BackgroundServerRun? background,
        CancellationToken cancellationToken
    )
    {
        // one view cache for the process: the read services are made per request
        using var views = new ViewCache(lifecycle);
        // the agent hosts this harness ui started or found: they outlive it
        await using var agents = new UiAgents(
            Harness.Infrastructure.Agents.AgentModelStore.PathFor(lifecycle.GlobalConfigurationPath)
        );
        await using var app = UiHost.Create(
            settings.Address,
            _ => new UiReadService(lifecycle, catalog, views, agents, updates),
            _ => new UiReadService(lifecycle, catalog, views, agents, updates),
            () => new UiChangeSource(lifecycle, catalog, agents),
            version: BuildInformation.Current().Version
        );
        await app.StartAsync(cancellationToken);
        await AnnounceAsync(UiHost.Address(app), settings, background);
        try
        {
            await app.WaitForShutdownAsync(cancellationToken);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await app.StopAsync(deadline.Token);
            // a new token exists only in this process until it is saved
            await Harness.Cli.Scm.ScmRenewals.SettledAsync();
        }
        return 0;
    }

    private async Task AnnounceAsync(string address, UiSettings settings, BackgroundServerRun? background)
    {
        if (background is not null)
        {
            background.Listening();
            // its standard output is nowhere: the log is its standard error
            await error.Writer.WriteLineAsync(
                $"harness ui on {address} in the background (process {Environment.ProcessId})",
                CancellationToken.None
            );
            return;
        }
        await output.WriteLineAsync("harness ui on " + address + " (Ctrl-C to stop)", CancellationToken.None);
        await output.FlushAsync(CancellationToken.None);
        if (!settings.NoOpen)
        {
            TryOpenBrowser(address);
        }
    }

    private void TryOpenBrowser(string address)
    {
        try
        {
            OpenBrowser(address);
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException)
        {
            error.Writer.WriteLine("harness ui: cannot open browser: " + exception.Message);
        }
    }

    private static void OpenBrowser(string address)
    {
        var command = (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()) switch
        {
            (true, _) => "rundll32",
            (_, true) => "open",
            _ => "xdg-open",
        };
        var start = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("url.dll,FileProtocolHandler");
        }
        start.ArgumentList.Add(address);
        using var process = Process.Start(start);
    }
}
