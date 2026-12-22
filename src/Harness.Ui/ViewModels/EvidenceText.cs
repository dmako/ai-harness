namespace Harness.Ui.ViewModels;

/// <summary>Finding and link evidence entries: `A → B` pairs are two places, a `(x → y)` label is not.</summary>
public static class EvidenceText
{
    private const string Arrow = " → ";

    /// <summary>The places of the entries, split on ` → ` only outside parentheses.</summary>
    public static IReadOnlyList<string> Places(IEnumerable<string> evidence) => [.. evidence.SelectMany(Split)];

    public static IReadOnlyList<string> Split(string entry)
    {
        List<string> places = [];
        var depth = 0;
        var start = 0;
        for (var i = 0; i < entry.Length; i++)
        {
            switch (entry[i])
            {
                case '(':
                    depth++;
                    break;
                case ')' when depth > 0:
                    depth--;
                    break;
                case ' ' when depth is 0 && string.CompareOrdinal(entry, i, Arrow, 0, Arrow.Length) is 0:
                    Add(places, entry[start..i]);
                    start = i + Arrow.Length;
                    break;
                default:
                    break;
            }
        }
        Add(places, entry[start..]);
        return places;
    }

    private static void Add(List<string> places, string place)
    {
        if (place.Length > 0)
        {
            places.Add(place);
        }
    }
}
