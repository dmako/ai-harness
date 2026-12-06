using System.Collections.ObjectModel;

namespace Harness.Ui.ViewModels;

/// <summary>
/// The few pages or views shown last, kept for a quick return (TASK-0018): found again by key, the oldest disposed once
/// more than <see cref="Capacity"/> are kept. <see cref="Kept"/> lists them for the KeptContent that keeps their controls.
/// </summary>
public sealed class Recent<T>(int capacity) : IDisposable
    where T : class
{
    private readonly List<(string Key, T Item)> _items = [];

    public int Capacity { get; } = capacity;

    /// <summary>What is kept, most recent first.</summary>
    public ObservableCollection<object> Kept { get; } = [];

    /// <summary>The item kept as <paramref name="key"/>, now the most recent; null if none is.</summary>
    public T? Find(string key)
    {
        var index = _items.FindIndex(i => i.Key == key);
        if (index < 0)
        {
            return null;
        }
        var found = _items[index];
        if (index > 0)
        {
            _items.RemoveAt(index);
            _items.Insert(0, found);
            Kept.Move(Kept.IndexOf(found.Item), 0);
        }
        return found.Item;
    }

    /// <summary>Keeps <paramref name="item"/> as <paramref name="key"/>, disposing what it replaces and the oldest beyond capacity.</summary>
    public void Add(string key, T item)
    {
        Remove(key);
        _items.Insert(0, (key, item));
        Kept.Insert(0, item);
        while (_items.Count > Capacity)
        {
            Drop(_items.Count - 1);
        }
    }

    /// <summary>Stops keeping <paramref name="key"/> and disposes it.</summary>
    public void Remove(string key)
    {
        var index = _items.FindIndex(i => i.Key == key);
        if (index >= 0)
        {
            Drop(index);
        }
    }

    private void Drop(int index)
    {
        var item = _items[index].Item;
        _items.RemoveAt(index);
        Kept.Remove(item);
        (item as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        while (_items.Count > 0)
        {
            Drop(0);
        }
    }
}
