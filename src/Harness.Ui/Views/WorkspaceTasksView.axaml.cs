using Avalonia.Controls;

namespace Harness.Ui.Views;

/// <summary>A workspace's Tasks (<see cref="ViewModels.WorkspaceTasksViewModel"/>): every member's tasks, each naming its project.</summary>
public sealed partial class WorkspaceTasksView : UserControl
{
    public WorkspaceTasksView() => InitializeComponent();
}
