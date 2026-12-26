using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>A result's colour and words, in the order the statistics show them (TASK-0265).</summary>
public sealed record ResultKey(string Result, string Brush, string Label)
{
    private static readonly ResultKey[] Known =
    [
        new("items", "Good", "with items"),
        new("truncated", "CConvention", "truncated"),
        new("ok", "Accent", "ok"),
        new("empty", "Muted", "empty"),
        new("not_found", "Warning", "not found"),
        new("error", "Critical", "error"),
        new("timeout", "Serious", "timeout"),
        new("skipped", "Skipped", "skipped"),
    ];

    public static ResultKey Of(string result) =>
        Known.FirstOrDefault(k => k.Result == result) ?? new(result, "Axis", result.Replace('_', ' '));

    public static IReadOnlyList<ResultKey> Ordered(IEnumerable<string> results)
    {
        var present = results.ToHashSet(StringComparer.Ordinal);
        return
        [
            .. Known.Where(k => present.Contains(k.Result)),
            .. present.Where(r => Known.All(k => k.Result != r)).Order(StringComparer.Ordinal).Select(Of),
        ];
    }

    public bool Bad => Result is "error" or "timeout" or "not_found";

    /// <summary>Not a call: harness did not ask (TASK-0324).</summary>
    public bool IsSkipped => Result is "skipped";
}

/// <summary>A query type's row: its calls, how they turned out, how long they took and their answers' size.</summary>
public sealed record ProviderKindRow(ProviderKindStat Stat)
{
    public string Name => ProviderStatsViewModel.KindName(Stat.Kind);
    public string CallsText => Shell.Plural(Stat.Calls, "call");

    public string ResultsLine =>
        string.Join(
            " · ",
            ResultKey
                .Ordered(Stat.Results.Keys)
                .Where(k => Stat.Results.GetValueOrDefault(k.Result) > 0)
                .Select(k => $"{Stat.Results[k.Result]} {k.Label}")
        );

    public string Timing =>
        Stat.Sampled > 0
            ? $"median {ProviderStatsViewModel.Ms(Stat.MedianMs)} · p95 {ProviderStatsViewModel.Ms(Stat.P95Ms)}"
            : "durations no longer kept";

    public string Size =>
        $"{Stat.AverageItems.ToString("0.#", CultureInfo.InvariantCulture)} items · {ProviderStatsViewModel.Bytes(Stat.AverageBytes)} on average";

    /// <summary>How long the calls took and how much they answered; only skipped questions have neither.</summary>
    public string Details => Stat.Calls > 0 ? $"{Timing} · {Size}" : "not asked";

    public bool HasSkipReason => Stat.SkipReason is { Length: > 0 };
    public string SkipLine => "Last skipped: " + Stat.SkipReason;

    public string Last => Stat.Last is { } last ? "last " + Shell.Ago(last) : "";
    public bool Failing => Stat.Results.Where(p => ResultKey.Of(p.Key).Bad).Sum(p => p.Value) > 0;
}

/// <summary>A recent call: when, what was asked, how it turned out and how long it took.</summary>
public sealed record ProviderCallRow(ProviderCall Call)
{
    public string When =>
        DateTimeOffset.TryParse(Call.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToLocalTime().ToString("MMM d HH:mm:ss", CultureInfo.InvariantCulture)
            : Call.At;

    public string Kind => ProviderStatsViewModel.KindName(Call.Kind);
    public string Query => Call.Query.Length > 0 ? Call.Query : "—";
    public ResultKey Key => ResultKey.Of(Call.Result);
    public string Outcome =>
        Key.IsSkipped ? Key.Label : $"{Key.Label} · {ProviderStatsViewModel.Ms(Call.DurationMs)}{Answered}";
    private string Answered => Call.Items > 0 ? $" · {Shell.Plural(Call.Items, "item")}" : "";
    public bool Bad => Key.Bad;
    public bool HasError => Call.Error is { Length: > 0 };
    public bool HasReason => Call.Reason is { Length: > 0 };
}

/// <summary>A choice of the chart's query type; "" is all of them.</summary>
public sealed record KindFilter(string Kind, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// A provider's statistics (Tools &amp; providers › a provider's card › Statistics, TASK-0265), in the style of the SCM
/// card: per query type its calls, results, durations and last call; the agents' questions apart from the calls harness
/// makes itself; calls per day stacked by result, for one query type or all; the recent calls. Loaded when opened.
/// </summary>
public sealed partial class ProviderStatsViewModel(UiServices services, string projectId, string provider, int days)
    : ObservableObject
{
    private const string Internal = "harness:";
    private ProviderStatsAnswer? _answer;
    private bool _loading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    public partial string? Note { get; private set; }

    public bool HasNote => Note is not null;

    [ObservableProperty]
    public partial bool Failed { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCalls))]
    public partial IReadOnlyList<ProviderKindRow> AgentKinds { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCalls), nameof(HasHarnessKinds))]
    public partial IReadOnlyList<ProviderKindRow> HarnessKinds { get; private set; } = [];

    public bool HasAgentKinds => AgentKinds.Count > 0;
    public bool HasHarnessKinds => HarnessKinds.Count > 0;
    public bool HasCalls => AgentKinds.Count + HarnessKinds.Count > 0;

    [ObservableProperty]
    public partial IReadOnlyList<KindFilter> Filters { get; private set; } = [];

    [ObservableProperty]
    public partial KindFilter? Filter { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<StackedDay> Bars { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<ResultKey> Legend { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecent))]
    public partial IReadOnlyList<ProviderCallRow> Recent { get; private set; } = [];

    public bool HasRecent => Recent.Count > 0;

    /// <summary>Since when the durations and the recent calls reach, when that is within the window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSampled))]
    public partial string? Sampled { get; private set; }

    public bool HasSampled => Sampled is not null;

    public static string KindName(string kind)
    {
        if (kind.StartsWith(Internal, StringComparison.Ordinal))
        {
            return kind[Internal.Length..];
        }

        return kind.StartsWith("code.", StringComparison.Ordinal) ? kind[5..] : kind;
    }

    public static string Ms(long ms) =>
        ms >= 10_000
            ? (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s"
            : ms.ToString(CultureInfo.InvariantCulture) + " ms";

    public static string Bytes(long bytes) =>
        bytes >= 1024
            ? (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB"
            : bytes.ToString(CultureInfo.InvariantCulture) + " B";

    /// <summary>Asks for the statistics once; a failure says why and is asked again on the next opening.</summary>
    public async Task LoadAsync()
    {
        if (_answer is not null || _loading)
        {
            return;
        }

        _loading = true;
        Failed = false;
        Note = "Loading…";
        try
        {
            Draw(await services.Api.ProviderStatsAsync(projectId, provider, days, CancellationToken.None));
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Failed = true;
            Note = exception.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    internal void Draw(ProviderStatsAnswer answer)
    {
        _answer = answer;
        AgentKinds = [.. answer.Kinds.Where(k => !k.Internal).Select(k => new ProviderKindRow(k))];
        HarnessKinds = [.. answer.Kinds.Where(k => k.Internal).Select(k => new ProviderKindRow(k))];
        OnPropertyChanged(nameof(HasAgentKinds));
        Note = HasCalls ? null : $"Not called in {answer.Days} days.";
        Recent = [.. answer.Recent.Select(c => new ProviderCallRow(c))];
        var start = DateTimeOffset.UtcNow.AddDays(-answer.Days);
        Sampled =
            HasCalls
            && answer.SampledSince is { } since
            && DateTimeOffset.TryParse(
                since,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var oldest
            )
            && oldest > start.AddDays(1)
                ? $"Durations and recent calls come from the calls kept since {oldest.ToLocalTime():MMM d}; the counts cover the whole {answer.Days} days."
                : null;
        Filters =
        [
            new KindFilter("", "All query types"),
            .. answer.Kinds.Select(k => new KindFilter(k.Kind, (k.Internal ? "harness: " : "") + KindName(k.Kind))),
        ];
        Filter = Filters[0];
        Chart();
    }

    partial void OnFilterChanged(KindFilter? value) => Chart();

    private void Chart()
    {
        if (_answer is not { } answer)
        {
            return;
        }

        var kind = Filter?.Kind ?? "";
        var series = answer.Series.Where(s => kind.Length is 0 || s.Kind == kind).ToArray();
        var order = ResultKey.Ordered(answer.Results.Concat(series.Select(s => s.Result)));
        var today = DateTime.UtcNow.Date;
        var byDay = series
            .GroupBy(s => s.Day, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var bars = new List<StackedDay>();
        for (var day = today.AddDays(1 - answer.Days); day <= today; day = day.AddDays(1))
        {
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var counts = byDay.GetValueOrDefault(key) ?? [];
            var segments = order
                .Select(r => new DaySegment(
                    r.Brush,
                    counts.Where(c => c.Result == r.Result).Sum(c => c.Calls),
                    r.IsSkipped
                ))
                .ToArray();
            var label = day.ToString("MMM d", CultureInfo.InvariantCulture);
            bars.Add(new StackedDay(segments, $"{label}: {DayText(order, segments)}"));
        }

        Bars = bars;
        Legend = [.. order.Where(r => series.Any(s => s.Result == r.Result && s.Calls > 0))];
    }

    /// <summary>A day in words: its calls by result, and apart from them what harness did not ask.</summary>
    private static string DayText(IReadOnlyList<ResultKey> order, IReadOnlyList<DaySegment> segments)
    {
        var made = order.Zip(segments).Where(p => !p.First.IsSkipped && p.Second.Calls > 0).ToArray();
        var skipped = segments.Where(s => s.Skipped).Sum(s => s.Calls);
        var calls = made.Length is 0
            ? "no calls"
            : $"{Shell.Plural(made.Sum(p => p.Second.Calls), "call")} ({string.Join(", ", made.Select(p => $"{p.Second.Calls} {p.First.Label}"))})";
        return skipped is 0 ? calls : $"{calls}, {skipped} skipped";
    }
}
