namespace Harness.Ui.ViewModels;

/// <summary>
/// The sidebar's order (TASK-0262): what the stored order lists comes first, in its order; the rest follows by name,
/// so a new project or member appears at the end and an unordered sidebar is sorted by name. Ids no longer present are
/// skipped, leaving no gap.
/// </summary>
public static class SidebarOrdering
{
    public static T[] Arrange<T>(
        IEnumerable<T> items,
        Func<T, string> key,
        Func<T, string> name,
        IReadOnlyList<string>? order
    )
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(name);
        var all = items.ToArray();
        if (order is not { Count: > 0 })
        {
            return [.. all.OrderBy(name, StringComparer.OrdinalIgnoreCase)];
        }

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in order)
        {
            rank.TryAdd(id, rank.Count);
        }

        return
        [
            .. all.Where(item => rank.ContainsKey(key(item))).OrderBy(item => rank[key(item)]),
            .. all.Where(item => !rank.ContainsKey(key(item))).OrderBy(name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// <paramref name="ids"/> with <paramref name="id"/> taken out and put back before <paramref name="before"/>
    /// (at the end when null or not listed).
    /// </summary>
    public static string[] Place(IEnumerable<string> ids, string id, string? before)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var list = ids.Where(other => other != id).ToList();
        var at = before is null ? -1 : list.IndexOf(before);
        list.Insert(at < 0 ? list.Count : at, id);
        return [.. list];
    }
}
