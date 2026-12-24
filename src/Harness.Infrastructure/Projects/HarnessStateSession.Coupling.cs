using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;

namespace Harness.Infrastructure.Projects;

public sealed partial class HarnessStateSession : IChangeCouplingSession
{
    public async Task<ChangeCouplingReport> ChangeCouplingAsync(
        ChangeCouplingRequest request,
        IProviderRegistry? registry,
        CancellationToken token
    )
    {
        var limit = request.Limit <= 0 ? 10 : request.Limit;
        List<string> notes = [];
        // partners are counted from the Git history; a provider offering arch.change_coupling adds to one file's
        var history = location.Repository is null
            ? null
            : await ChangeCoupling.HistoryAsync(location.Repository, token).ConfigureAwait(false);
        if (history is null && !OffersChangeCoupling(registry))
        {
            notes.Add(
                "no Git history and no provider offers arch.change_coupling (ripwire does): partners are unknown"
            );
        }

        ChangeCouplingReport report;
        IReadOnlyList<string> errors;
        if (request.File.Length > 0)
        {
            (report, errors) = await FilePartnersAsync(request.File, registry, history, limit, token)
                .ConfigureAwait(false);
        }
        else if (request.Check)
        {
            (report, errors) = await LeftOutPartnersAsync(request.Files, registry, history, notes, token)
                .ConfigureAwait(false);
        }
        else
        {
            (report, errors) = Hotspots(history, limit, token);
        }

        var note = string.Join("; ", notes.Concat(errors));
        return report with { Note = note.Length is 0 ? null : note };
    }

    private static bool OffersChangeCoupling(IProviderRegistry? registry) =>
        registry is not null
        && registry.Capabilities().Any(capability => capability.Capability == Capabilities.ArchChangeCoupling);

    private static async Task<(ChangeCouplingReport Report, IReadOnlyList<string> Errors)> FilePartnersAsync(
        string named,
        IProviderRegistry? registry,
        ChangeHistory? history,
        int limit,
        CancellationToken token
    )
    {
        var file = named.StartsWith("./", StringComparison.Ordinal) ? named[2..] : named;
        var result = await ChangeCoupling.PartnersAsync(registry, file, limit, token, history).ConfigureAwait(false);
        return (new() { Partners = result.Partners.Count is 0 ? null : result.Partners }, result.Errors);
    }

    /// <summary>The usual partners a change leaves out: of the named files, else of the uncommitted ones.</summary>
    private async Task<(ChangeCouplingReport Report, IReadOnlyList<string> Errors)> LeftOutPartnersAsync(
        IReadOnlyList<string>? named,
        IProviderRegistry? registry,
        ChangeHistory? history,
        List<string> notes,
        CancellationToken token
    )
    {
        var changed = named is { Count: > 0 } ? named : await DirtyFilesAsync(token).ConfigureAwait(false);
        var result = await ChangeCoupling
            .CheckAsync(history, registry, location.Root, changed, token)
            .ConfigureAwait(false);
        if (result.Missing.Count is 0 && changed.Count > 0)
        {
            notes.Add("no usual partner is left out");
        }

        ChangeCouplingReport report = new()
        {
            Changed = changed.Count is 0 ? null : changed,
            Missing = result.Missing.Count is 0 ? null : result.Missing,
        };
        return (report, result.Errors);
    }

    private async Task<IReadOnlyList<string>> DirtyFilesAsync(CancellationToken token) =>
        location.Repository is null
            ? throw new InvalidOperationException("not a Git repository: name the changed files")
            : await location.Repository.DirtyPathsAsync(token).ConfigureAwait(false);

    private (ChangeCouplingReport Report, IReadOnlyList<string> Errors) Hotspots(
        ChangeHistory? history,
        int limit,
        CancellationToken token
    )
    {
        if (history is null)
        {
            throw new InvalidOperationException("hotspots need a Git repository");
        }

        var result = ChangeCoupling.Hotspots(history, location.Root, limit, 3, token);
        ChangeCouplingReport report = new()
        {
            Hotspots = result.Hotspots.Count is 0 ? null : result.Hotspots,
            Commits = result.Commits,
        };
        return (report, result.Errors);
    }
}
