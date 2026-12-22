using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Harness.Ui.ViewModels;

/// <summary>
/// Updating bound lists in place, so a live reload keeps the controls (and with them expanded parts, selection and
/// scroll position) of rows that did not change: a list is never cleared and refilled.
/// </summary>
public static class Lists
{
    /// <summary>
    /// Makes <paramref name="target"/> equal to <paramref name="wanted"/> (same order) touching only what differs:
    /// equal items stay, items no longer wanted are removed, new ones inserted where they go (the items after them
    /// stay), others moved. A changed record is not equal to its old self: its new value replaces it in its place.
    /// </summary>
    public static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> wanted) =>
        Sync(target, wanted, EqualityComparer<T>.Default);

    /// <summary>
    /// Makes <paramref name="target"/> show <paramref name="wanted"/> keeping each item whose key is still wanted (the
    /// same instance, given the new data through <paramref name="update"/>), creating the others with
    /// <paramref name="create"/>, and removing, inserting and moving only what has to.
    /// </summary>
    public static void Sync<TItem, TData, TKey>(
        ObservableCollection<TItem> target,
        IEnumerable<TData> wanted,
        Func<TData, TKey> keyOfData,
        Func<TItem, TKey> keyOfItem,
        Func<TData, TItem> create,
        Action<TItem, TData> update
    )
        where TItem : class
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(keyOfData);
        ArgumentNullException.ThrowIfNull(keyOfItem);
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(update);
        var kept = new Dictionary<TKey, TItem>();
        foreach (var item in target)
        {
            kept.TryAdd(keyOfItem(item), item);
        }
        var items = new List<TItem>();
        foreach (var data in wanted)
        {
            if (kept.Remove(keyOfData(data), out var item))
            {
                update(item, data);
            }
            else
            {
                item = create(data);
            }
            items.Add(item);
        }
        Sync<TItem>(target, items, ReferenceEqualityComparer.Instance);
    }

    /// <summary>
    /// Whether two answers from the API say the same (their JSON is equal): the contract classes compare by reference,
    /// and every reload reads new ones, so a row wrapping one compares through this to stay when nothing changed.
    /// </summary>
    public static bool Same<T>(T? a, T? b, JsonTypeInfo<T> info)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a is null || b is null)
        {
            return false;
        }
        return JsonSerializer
            .SerializeToUtf8Bytes(a, info)
            .AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b, info));
    }

    private static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> wanted, IEqualityComparer<T> comparer)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(wanted);
        var items = wanted.ToList();
        var i = 0;
        while (i < items.Count)
        {
            if (i < target.Count && comparer.Equals(target[i], items[i]))
            {
                i++;
                continue;
            }
            var found = IndexOf(target, items[i], i + 1, comparer);
            if (i < target.Count && IndexOf(items, target[i], i + 1, comparer) < 0)
            {
                // the item here is no longer wanted: it goes (when the one wanted here comes next) or is replaced
                if (found >= 0)
                {
                    target.RemoveAt(i);
                    continue;
                }
                target[i] = items[i];
            }
            else if (found >= 0)
            {
                target.Move(found, i);
            }
            else
            {
                // a new item: inserted, so the ones after it keep their controls
                target.Insert(i, items[i]);
            }
            i++;
        }
        while (target.Count > items.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static int IndexOf<T>(IList<T> list, T item, int from, IEqualityComparer<T> comparer)
    {
        for (var j = from; j < list.Count; j++)
        {
            if (comparer.Equals(list[j], item))
            {
                return j;
            }
        }
        return -1;
    }
}
