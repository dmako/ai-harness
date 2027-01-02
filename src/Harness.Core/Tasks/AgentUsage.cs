using System.Text.RegularExpressions;

namespace Harness.Core.Tasks;

/// <summary>
/// Tokens an agent used, by kind: input not read from the cache, input read from the cache, input written to the
/// cache, output (reasoning included, as the APIs bill it) and the reasoning part of the output. CacheWriteHour is the
/// part of CacheWrite known to be written for one hour; the rest is a 5-minute write, or one whose time is not known.
/// </summary>
public sealed record TokenCounts(
    long Input = 0,
    long CachedInput = 0,
    long CacheWrite = 0,
    long Output = 0,
    long Reasoning = 0,
    long CacheWriteHour = 0
)
{
    public static TokenCounts Zero { get; } = new();

    public long Total => Input + CachedInput + CacheWrite + Output;

    public TokenCounts Add(TokenCounts other) =>
        new(
            Input + other.Input,
            CachedInput + other.CachedInput,
            CacheWrite + other.CacheWrite,
            Output + other.Output,
            Reasoning + other.Reasoning,
            CacheWriteHour + other.CacheWriteHour
        );
}

/// <summary>
/// A model's API price in US dollars per million tokens of each kind; CacheWrite is the 5-minute rate, CacheWriteHour
/// the 1-hour one.
/// </summary>
public sealed record ModelPrice(
    double Input,
    double CachedInput,
    double CacheWrite,
    double CacheWriteHour,
    double Output
)
{
    public double Cost(TokenCounts tokens) =>
        (
            tokens.Input * Input
            + tokens.CachedInput * CachedInput
            + (tokens.CacheWrite - tokens.CacheWriteHour) * CacheWrite
            + tokens.CacheWriteHour * CacheWriteHour
            + tokens.Output * Output
        ) / 1_000_000d;
}

/// <summary>The price a model takes: whose entry it is, and whether that is only a guess (another model's).</summary>
public sealed record PriceMatch(ModelPrice Price, string Entry, bool Estimated);

/// <summary>A model without a price of its own, and the entry whose price it took.</summary>
public sealed record PriceEstimate(string Model, string PricedAs);

/// <summary>
/// Model prices by model id. A model matches its own entry, else the longest entry it starts with (any case). The same
/// model under a dated or alias id ("claude-haiku-5-5-20261001" for "claude-haiku-5-5") has that entry's price;
/// anything else after the entry's name is another model, whose price is an estimate.
/// </summary>
public sealed partial class PriceTable(IReadOnlyDictionary<string, ModelPrice> prices)
{
    public IReadOnlyDictionary<string, ModelPrice> Prices { get; } = prices;

    public PriceMatch? Find(string model)
    {
        PriceMatch? found = null;
        var length = -1;
        foreach (var (name, price) in Prices)
        {
            if (name.Length > length && model.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                (found, length) = (new(price, name, !SameModel().IsMatch(model[name.Length..])), name.Length);
            }
        }
        return found;
    }

    // What may follow a model's name without naming another model: a snapshot date (-20261001, @20261001, -2026-10-01)
    // or -latest, then Claude Code's mark of the 1M context window, which the current models have at standard prices.
    [GeneratedRegex(
        @"^([-@]20\d\d(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])|-20\d\d-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])|-latest)?(\[1m\])?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex SameModel();
}
