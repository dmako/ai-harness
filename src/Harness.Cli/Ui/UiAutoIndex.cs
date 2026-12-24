using Harness.Core.Providers;
using Harness.Infrastructure.Projects;

namespace Harness.Cli.Ui;

/// <summary>
/// codebase-memory's per-user auto_index setting for harness ui, which only its executable can tell (about 0.7 s a
/// call): read once per command, whatever the number of projects, and shared by them (TASK-0294). The project list
/// takes what is <see cref="Known"/> and never waits; a setting read later that changes a project's warning is
/// noted for the live updates.
/// </summary>
internal sealed class UiAutoIndex(
    Func<ProviderConfiguration, CancellationToken, Task<AutoIndexState>>? read = null,
    TimeProvider? clock = null
)
{
    /// <summary>How long a setting is taken as read; after it, the next list reads it again behind its answer.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private sealed class Setting
    {
        internal AutoIndexState State { get; set; } = AutoIndexState.Unknown;
        internal DateTimeOffset? ReadAt { get; set; }
        internal Task<AutoIndexState>? Reading { get; set; }

        /// <summary>The read whose answer counts; one started before <see cref="UiAutoIndex.Forget"/> does not.</summary>
        internal int Run { get; set; }
        internal HashSet<string> Projects { get; } = new(StringComparer.Ordinal);
    }

    private readonly Func<ProviderConfiguration, CancellationToken, Task<AutoIndexState>> _read =
        read ?? CodebaseMemoryAutoIndex.ReadAsync;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Setting> _settings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private int _runs;
    private int _version;

    /// <summary>Changes with every setting whose warning came or went.</summary>
    internal int Version => Volatile.Read(ref _version);

    /// <summary>
    /// The setting as last read, for project <paramref name="project"/>: Unknown until the first read ends. Starts a
    /// read when it is due, without waiting for it.
    /// </summary>
    internal AutoIndexState Known(ProviderConfiguration provider, string project)
    {
        lock (_gate)
        {
            var setting = Of(provider);
            setting.Projects.Add(project);
            if (
                setting.Reading is null
                && (setting.ReadAt is not { } at || _clock.GetUtcNow() - at >= Lifetime)
            )
            {
                Start(setting, provider);
            }

            return setting.State;
        }
    }

    /// <summary>
    /// The setting read now, or by the read already running; a caller that stops waiting leaves it running.
    /// </summary>
    internal async Task<AutoIndexState> ReadAsync(ProviderConfiguration provider, CancellationToken token)
    {
        Task<AutoIndexState> reading;
        lock (_gate)
        {
            var setting = Of(provider);
            reading = setting.Reading ?? Start(setting, provider);
        }

        return await reading.WaitAsync(token);
    }

    /// <summary>After a write that may have changed the setting: a running read no longer counts, the next is due.</summary>
    internal void Forget()
    {
        lock (_gate)
        {
            foreach (var setting in _settings.Values)
            {
                setting.Reading = null;
                setting.ReadAt = null;
                setting.Run = 0;
            }
        }
    }

    /// <summary>The projects whose warning came or went since the last call.</summary>
    internal IReadOnlyList<string> Drain()
    {
        lock (_gate)
        {
            string[] changed = [.. _changed];
            _changed.Clear();
            return changed;
        }
    }

    private Setting Of(ProviderConfiguration provider)
    {
        if (!_settings.TryGetValue(provider.Command, out var setting))
        {
            _settings[provider.Command] = setting = new();
        }

        return setting;
    }

    private Task<AutoIndexState> Start(Setting setting, ProviderConfiguration provider)
    {
        var run = ++_runs;
        setting.Run = run;
        // no request's token: the answer is everyone's (the executable gets ten seconds)
        return setting.Reading = Task.Run(() => RunAsync(setting, provider, run), CancellationToken.None);
    }

    private async Task<AutoIndexState> RunAsync(Setting setting, ProviderConfiguration provider, int run)
    {
        AutoIndexState state;
        try
        {
            state = await _read(provider, CancellationToken.None);
        }
        catch (Exception)
        {
            state = AutoIndexState.Unknown; // as for an executable that cannot be run: nothing to warn about
        }

        lock (_gate)
        {
            if (setting.Run == run)
            {
                if (setting.State is AutoIndexState.Off != state is AutoIndexState.Off)
                {
                    _version++;
                    _changed.UnionWith(setting.Projects);
                }

                setting.State = state;
                setting.ReadAt = _clock.GetUtcNow();
                setting.Reading = null;
            }
        }

        return state;
    }
}
