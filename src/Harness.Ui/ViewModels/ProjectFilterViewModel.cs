using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;

namespace Harness.Ui.ViewModels;

/// <summary>A workspace's member in the projects filter: its check box, in the project's colour.</summary>
public sealed partial class ProjectFilterItem(string id, Action<ProjectFilterItem> changed) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    /// <summary>The project's colour (one of the 16), as on its cards and rows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ColorClass))]
    public partial string Color { get; set; } = "";

    public string ColorClass => "bp-" + Color;

    [ObservableProperty]
    public partial bool Chosen { get; set; }

    partial void OnChosenChanged(bool value) => changed(this);
}

/// <summary>
/// Which of a workspace's projects a view shows: all of them, or a chosen set. No choice means all, so projects added
/// later are included; a chosen set stays as chosen. Chosen projects that left the workspace are ignored, and when
/// none of them is left all are shown. A workspace's Board and Tasks each have their own.
/// </summary>
public sealed partial class ProjectFilterViewModel(Action<IReadOnlyList<string>> picked) : ObservableObject
{
    private IReadOnlyList<string> _chosen = [];
    private bool _applying;

    public ObservableCollection<ProjectFilterItem> Items { get; } = [];

    /// <summary>The ids of the chosen projects that are members, in the workspace's order; empty: all are shown.</summary>
    public IReadOnlyList<string> Shown => [.. Items.Where(i => i.Chosen).Select(i => i.Id)];

    public bool IsAll => !Items.Any(i => i.Chosen);

    /// <summary>What the closed picker says.</summary>
    public string Text
    {
        get
        {
            var names = Names();
            return names.Length switch
            {
                0 => "all projects",
                1 => names[0],
                _ => Shell.Plural(names.Length, "project"),
            };
        }
    }

    /// <summary>The names behind <see cref="Text"/>.</summary>
    public string Tip => IsAll ? "All projects" : string.Join(", ", Names());

    public string AccessibleName
    {
        get
        {
            var names = Names();
            return names.Length > 1 ? $"Projects: {Text}: {Tip}" : "Projects: " + Text;
        }
    }

    /// <summary>
    /// Shows the workspace's <paramref name="projects"/> (their order gives the colours) with
    /// <paramref name="chosen"/> checked, else what was chosen before. Nothing is reported as picked.
    /// </summary>
    public void Show(IReadOnlyList<TaskProject> projects, IReadOnlyList<string>? chosen = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        _chosen = chosen ?? _chosen;
        _applying = true;
        try
        {
            Lists.Sync(
                Items,
                projects.Select((p, i) => (Project: p, Color: ProjectColors.Of(i))),
                p => p.Project.Id,
                i => i.Id,
                p =>
                {
                    var item = new ProjectFilterItem(p.Project.Id, Toggled);
                    Fill(item, p.Project, p.Color);
                    return item;
                },
                (item, p) => Fill(item, p.Project, p.Color)
            );
        }
        finally
        {
            _applying = false;
        }
        Say();
    }

    [RelayCommand]
    private void ChooseAll()
    {
        if (IsAll)
        {
            return;
        }
        _applying = true;
        try
        {
            foreach (var item in Items)
            {
                item.Chosen = false;
            }
        }
        finally
        {
            _applying = false;
        }
        Pick();
    }

    private void Fill(ProjectFilterItem item, TaskProject project, string color)
    {
        item.Name = project.DisplayName;
        item.Color = color;
        item.Chosen = _chosen.Contains(item.Id, StringComparer.Ordinal);
    }

    private void Toggled(ProjectFilterItem item)
    {
        if (!_applying)
        {
            Pick();
        }
    }

    private void Pick()
    {
        _chosen = Shown;
        Say();
        picked(_chosen);
    }

    private void Say()
    {
        OnPropertyChanged(nameof(IsAll));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Tip));
        OnPropertyChanged(nameof(AccessibleName));
    }

    private string[] Names() => [.. Items.Where(i => i.Chosen).Select(i => i.Name)];
}
