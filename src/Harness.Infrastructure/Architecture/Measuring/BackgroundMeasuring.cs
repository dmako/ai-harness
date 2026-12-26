using System.ComponentModel;
using System.Diagnostics;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>
/// Hands projects to the machine's one background measurer, <c>harness providers measure</c>, and starts it when none
/// runs (TASK-0301). A sync, a Git hook, harness ui and harness doctor ask here and go on.
/// </summary>
/// <param name="queue">The projects waiting.</param>
/// <param name="harness">How to start harness: its executable and the arguments before the command.</param>
/// <param name="version">This harness's version: a measurer of another one is relieved.</param>
public sealed class BackgroundMeasuring(MeasureQueue queue, ProviderProcessOptions harness, string version)
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// The machine's; set only when the running program is harness, which can start the measurer. Without it a sync
    /// asks by itself, and a program using harness as a library starts nothing.
    /// </summary>
    public static BackgroundMeasuring? Machine { get; set; }

    public MeasureQueue Queue { get; } = queue;

    /// <summary>
    /// Asks for a project's waiting files and returns once a measurer has taken over the queue. Why none could be
    /// started, else null; the project stays in the queue then.
    /// </summary>
    public async Task<string?> RequestAsync(MeasureRequest request, CancellationToken token)
    {
        try
        {
            Queue.Add(request);
            if (Runs())
            {
                return null;
            }

            // whoever holds it is starting a measurer, which finds this request, unless it has already ended by then
            using var starting = await Queue.Measurer.LockCommandAsync(StartLimit, token).ConfigureAwait(false);
            if (starting is not null && Queue.Any() && !Runs())
            {
                await StartAsync(token).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return error.Message;
        }
    }

    /// <summary>
    /// Asks for whatever waits in a project whose workspace was just loaded, or which the user asks about; the measurer
    /// finds out what that is. Nothing when no provider of the project measures. Why it could not, else null.
    /// </summary>
    public async Task<string?> RequestAsync(ProjectLocation location, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!location.Initialized || !location.Configuration.Value.Providers.Values.Any(Measures))
        {
            return null;
        }

        using var database = HarnessDatabase.OpenReadOnly(location.DatabasePath);
        return ProjectStore.Load(database) is { } project
            ? await RequestAsync(new MeasureRequest(project.Id, location.Root), token).ConfigureAwait(false)
            : null;
    }

    /// <summary>Whether a configured provider answers anything the measurer asks: complexity, side effects, dead code.</summary>
    private static bool Measures(ProviderConfiguration provider) =>
        provider.IsEnabled()
        && (
            provider.Mutations is not null
            || provider.Complexity is not null
            || provider.Capabilities.ContainsKey(Capabilities.ArchDeadCode)
                && (
                    provider.Only.Length is 0
                    || provider.Only.Contains(Capabilities.ArchDeadCode, StringComparer.Ordinal)
                )
        );

    /// <summary>Whether a measurer of this version runs; another version's hands over to one started now.</summary>
    private bool Runs() => Queue.Measurer.IsRunning() && Queue.Measurer.Read()?.Version == version;

    /// <summary>Starts a measurer and waits, for a moment, until it has recorded itself: the next sync then finds it.</summary>
    private async Task StartAsync(CancellationToken token)
    {
        var instance = Guid.NewGuid().ToString("N");
        var process = BackgroundServerProcess.Start(
            harness with
            {
                Arguments = [.. harness.Arguments, "providers", "measure", "--instance", instance],
                WorkingDirectory = Queue.Directory,
                AllowDetachedChildren = true,
            },
            Queue.Measurer.Log
        );
        var since = Stopwatch.GetTimestamp();
        while (
            !process.Completion.IsCompleted
            && Queue.Measurer.Read()?.Instance != instance
            && Stopwatch.GetElapsedTime(since) < StartLimit
        )
        {
            await Task.Delay(Pause, token).ConfigureAwait(false);
        }
    }
}
