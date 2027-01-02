using System.Runtime.InteropServices;
using Harness.Cli;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;

RedirectedStreams.UseUtf8();
try
{
    // This harness can start the brokers of shared provider servers.
    SharedServers.Machine = new(SharedServerFiles.Machine(), SharedServers.Self());
    // It can also start the background measurer syncs leave the C# files to (TASK-0301).
    BackgroundMeasuring.Machine = MeasureCommand.Background(
        ConfigurationPaths.GlobalPath(),
        BuildInformation.Current().Version
    );
}
catch (InvalidOperationException)
{
    // No global configuration directory or process path: shared providers start their own process.
}

using var cancellation = new CancellationTokenSource();
using var terminate = OperatingSystem.IsWindows()
    ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        cancellation.Cancel();
    });
ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += onCancel;
try
{
    return await CliApplication.RunAsync(args, Console.Out, Console.Error, cancellation.Token);
}
finally
{
    Console.CancelKeyPress -= onCancel;
}
