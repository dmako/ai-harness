using System.Globalization;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Sync;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>A project's providers, for as long as it is measured.</summary>
public interface IMeasuringProviders : IAsyncDisposable
{
    IProviderRegistry Registry { get; }
}

/// <summary>
/// Measures what waits in one project (TASK-0301): starts its C# server when none runs, asks at the pace that leaves
/// room for agents, takes the findings again, and stops the server a measurer started, this one or one that was killed
/// (TASK-0348), unless someone else has used it by then.
/// </summary>
/// <param name="lifecycle">The machine's projects.</param>
/// <param name="open">The project's providers.</param>
/// <param name="servers">The machine's shared servers.</param>
/// <param name="clock">Tells and waits for the time.</param>
/// <param name="log">What was asked, and how it ended.</param>
public sealed class ProjectMeasurer(
    ProjectLifecycle lifecycle,
    Func<ProjectLocation, IMeasuringProviders> open,
    SharedServerFiles servers,
    TimeProvider clock,
    TextWriter log
)
{
    /// <summary>How long the measurer's own connection, just closed, may still count as a use of the server.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <summary>How long stopping a server may take when the measurer itself is asked to stop.</summary>
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(20);

    public async Task MeasureAsync(MeasureRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var location = await lifecycle.LocateAsync(request.Root, cancellationToken: token).ConfigureAwait(false);
        if (!location.Initialized)
        {
            return;
        }

        try
        {
            await using var providers = open(location);
            await MeasureAsync(location, providers.Registry, token).ConfigureAwait(false);
        }
        finally
        {
            // the providers are closed by now: what is still connected is an agent, harness ui or another sync. Only one
            // measurer runs, so every server a measurer started is this one's to stop: its broker knows, not this process
            foreach (var server in servers.Running().Where(server => server.Measuring))
            {
                await StopAsync(server.Key).ConfigureAwait(false);
            }
        }
    }

    private async Task StopAsync(string key)
    {
        using CancellationTokenSource limit = new(StopLimit);
        try
        {
            _ = await SharedServers.StopMeasuredAsync(servers, key, Patience, limit.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException)
        {
            // it stops by itself once left alone
        }
    }

    private async Task MeasureAsync(ProjectLocation location, IProviderRegistry registry, CancellationToken token)
    {
        var parts = await PartsAsync(location, registry, token).ConfigureAwait(false);
        var answered = false;
        foreach (var group in parts.GroupBy(part => part.Provider))
        {
            answered |= await AskAsync(location, group.Key, [.. group], token).ConfigureAwait(false);
        }

        if (answered)
        {
            var taken = await new ProjectSynchronizer(lifecycle, clock, registry, inBackground: true)
                .TakeFindingsAsync(location.Root, token)
                .ConfigureAwait(false);
            foreach (var failed in taken.Where(sync => sync.Error.Length > 0))
            {
                await LogAsync(location, $"{failed.Where} findings not taken: {failed.Error}").ConfigureAwait(false);
            }
        }
    }

    private async Task<IReadOnlyList<MeasurePart>> PartsAsync(
        ProjectLocation location,
        IProviderRegistry registry,
        CancellationToken token
    )
    {
        using var database = HarnessDatabase.OpenReadOnly(location.DatabasePath);
        if (ProjectStore.Load(database) is not { } project)
        {
            return [];
        }

        var sets = new FindingSets(
            location.Root,
            project.Id,
            database,
            lifecycle.GlobalConfigurationPath,
            lifecycle.Registry
        );
        return await sets.PartsAsync(registry, token).ConfigureAwait(false);
    }

    /// <summary>Asks one provider for its parts; true when it answered something.</summary>
    private async Task<bool> AskAsync(
        ProjectLocation location,
        IProvider provider,
        IReadOnlyList<MeasurePart> parts,
        CancellationToken token
    )
    {
        foreach (var part in parts)
        {
            part.Save(MeasureQuestions.UnderWay, false);
        }

        var key = (provider as ISharedProvider)?.SharedKey ?? "";
        if (await LoadAsync(location, provider, token).ConfigureAwait(false) is { } failure)
        {
            foreach (var part in parts)
            {
                part.Save(failure, true);
            }

            await LogAsync(location, failure).ConfigureAwait(false);
            return false;
        }

        var pace = Pace(location, provider.Name);
        var since = clock.GetTimestamp();
        try
        {
            foreach (var part in parts)
            {
                await AskPartAsync(part, pace, Running, token).ConfigureAwait(false);
            }
        }
        finally
        {
            var took = clock.GetElapsedTime(since).TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
            var what = string.Join(", ", parts.Select(part => $"{part.Questions.Count} {part.What}"));
            await LogAsync(location, $"{what}: {pace.Calls} calls in {took} s, {pace.Refusals} refused")
                .ConfigureAwait(false);
        }

        return pace.Calls > pace.Refusals;

        bool Running() => key.Length is 0 || servers.IsRunning(key);
    }

    private async Task AskPartAsync(MeasurePart part, MeasurePace pace, Func<bool> running, CancellationToken token)
    {
        using var questions = new MeasureQuestions(part, pace, running, clock);
        await questions.AskAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Has the provider start its server, if none runs, and load the workspace: why that failed, or null.
    /// </summary>
    private async Task<string?> LoadAsync(ProjectLocation location, IProvider provider, CancellationToken token)
    {
        if (provider is not IProviderWarmup warmup)
        {
            return null;
        }

        var since = DateTimeOffset.UtcNow;
        await warmup.WarmAsync(token).ConfigureAwait(false);
        var recorded = new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath)).Read(
            provider.Name,
            location.Root
        );
        // refused by the rate limit, the load is asked again with the first question
        return
            recorded is { State: "failed" }
            && recorded.At >= since.AddSeconds(-1)
            && !recorded.Detail.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            ? "the workspace did not load: " + recorded.Detail.Split('\n')[0].Trim()
            : null;
    }

    private MeasurePace Pace(ProjectLocation location, string provider)
    {
        var configured = location.Configuration.Value.Providers.GetValueOrDefault(provider) ?? new();
        return new(
            Number(configured, RoslynProviderCheck.RateLimit),
            TimeSpan.FromSeconds(Number(configured, RoslynProviderCheck.RateWindow)),
            clock
        );
    }

    /// <summary>A setting of the server, or its default when it is not a number the server would take.</summary>
    private static int Number(ProviderConfiguration provider, string setting) =>
        int.TryParse(
            RoslynProviderCheck.Value(provider, setting),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var value
        )
        && value > 0
            ? value
            : int.Parse(RoslynProviderCheck.Value(new(), setting), CultureInfo.InvariantCulture);

    private Task LogAsync(ProjectLocation location, string text) =>
        log.WriteLineAsync($"{DateTimeOffset.UtcNow:O} {location.Root}: {text}".AsMemory(), CancellationToken.None);
}
