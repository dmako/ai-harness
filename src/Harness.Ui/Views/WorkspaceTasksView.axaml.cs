using Avalonia.Controls;

namespace Harness.Ui.Views;

/// <summary>A workspace's Tasks (<see cref="ViewModels.WorkspaceTasksViewModel"/>): every member's tasks, each naming its project.</summary>
public sealed partial class WorkspaceTasksView : UserControl
{
    public WorkspaceTasksView()
    {
        InitializeComponent();
        // narrow, a row's tag and its metadata go on lines of their own, as on Work › Tasks (Work.axaml)
        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 600);
    }
}
