using System.ComponentModel;
using System.Diagnostics;
using Harness.Cli.Memory;
using Harness.Infrastructure.Projects;
using Harness.Web;
using Microsoft.Extensions.Hosting;

namespace Harness.Cli.Ui;

internal sealed class UiSettings
{
    public string Address { get; init; } = UiHost.ConfiguredAddress;
    public bool NoOpen { get; init; }
}

internal sealed class UiCommand(
    ProjectLifecycle lifecycle,
    UiProjectCatalog catalog,
    Harness.Infrastructure.Updates.UpdateOptions updates,
    TextWriter output,
    CliErrorOutput error
)
{
    public async Task<int> ExecuteAsync(UiSettings settings, CancellationToken cancellationToken)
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
        var address = UiHost.Address(app);
        await output.WriteLineAsync("harness ui on " + address + " (Ctrl-C to stop)", CancellationToken.None);
        await output.FlushAsync(cancellationToken);
        if (!settings.NoOpen)
        {
            try
            {
                OpenBrowser(address);
            }
            catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException)
            {
                await error.Writer.WriteLineAsync(
                    "harness ui: cannot open browser: " + exception.Message,
                    CancellationToken.None
                );
            }
        }
        try
        {
            await app.WaitForShutdownAsync(cancellationToken);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await app.StopAsync(deadline.Token);
        }
        return 0;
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
