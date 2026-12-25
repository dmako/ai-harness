using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Harness.Ui.ViewModels;

/// <summary>
/// A list that shows its first few rows and the rest when asked, so that a long one neither buries what is under it nor
/// is built before anyone wants it.
/// </summary>
public sealed partial class Capped<T>(int few) : ObservableObject
{
    private IReadOnlyList<T> _all = [];
    private bool _open;

    public ObservableCollection<T> Rows { get; } = [];
    public bool HasRows => _all.Count > 0;
    public bool HasMore => _all.Count > Rows.Count;
    public string MoreLabel => $"Show all {_all.Count.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Shows the rows; a list opened in full stays so unless this is a <paramref name="fresh"/> one.</summary>
    public void Show(IReadOnlyList<T> rows, bool fresh = false)
    {
        _all = rows;
        _open &= !fresh;
        Fill();
    }

    [RelayCommand]
    private void ShowAll()
    {
        _open = true;
        Fill();
    }

    private void Fill()
    {
        // one more than the few is not worth a button
        Lists.Sync(Rows, _open || _all.Count <= few + 1 ? _all : _all.Take(few));
        foreach (var name in new[] { nameof(HasRows), nameof(HasMore), nameof(MoreLabel) })
        {
            OnPropertyChanged(name);
        }
    }
}
