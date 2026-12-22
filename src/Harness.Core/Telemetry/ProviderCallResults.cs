using System.Text.RegularExpressions;

namespace Harness.Core.Telemetry;

/// <summary>
/// How a provider call turned out, as recorded in <c>provider_calls.result</c> and counted per day (TASK-0265).
/// A call harness makes itself carries a <see cref="Internal"/> query type such as <c>harness:workspace.load</c>.
/// </summary>
public static partial class ProviderCallResults
{
    public const string Items = "items";
    public const string Truncated = "truncated";
    public const string Empty = "empty";
    public const string NotFound = "not_found";
    public const string Error = "error";
    public const string Timeout = "timeout";
    public const string Ok = "ok";

    /// <summary>The prefix of the query types of the calls harness makes itself.</summary>
    public const string Internal = "harness:";

    /// <summary>Every result, in the order the statistics show them.</summary>
    public static IReadOnlyList<string> All { get; } = [Items, Truncated, Ok, Empty, NotFound, Error, Timeout];

    public static bool IsInternal(string kind) => kind.StartsWith(Internal, StringComparison.Ordinal);

    /// <summary>
    /// How a call turned out. A call answered with text and no items (a package's info or a type's definition,
    /// TASK-0276) is <see cref="Ok"/>, as is a call harness makes itself that answers without items.
    /// </summary>
    public static string Classify(string kind, int items, bool truncated, bool timeout, string error, bool text = false)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (timeout)
        {
            return Timeout;
        }

        if (!string.IsNullOrEmpty(error))
        {
            return NotFoundText().IsMatch(error) ? NotFound : Error;
        }

        if (truncated)
        {
            return Truncated;
        }

        if (items > 0)
        {
            return Items;
        }

        return text || IsInternal(kind) ? Ok : Empty;
    }

    [GeneratedRegex(
        @"not found|no symbol|could not find|does not exist|unknown (symbol|package|project)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex NotFoundText();
}
