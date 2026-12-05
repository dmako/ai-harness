using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;

namespace Harness.Ui.Tests;

/// <summary>
/// Checks that the folds of a page built with <see cref="OnDemand"/> (TASK-0013) build their body only once opened: each
/// shown, closed one has no body, opening it builds the body, and closing it drops the body again.
/// </summary>
internal static class OnDemandChecks
{
    /// <summary>
    /// Checks every closed fold in <paramref name="root"/> that builds on demand, and the folds inside each opened body;
    /// returns how many it checked.
    /// </summary>
    public static int AssertFoldsBuildWhenOpened(Control root)
    {
        var folds = root.GetVisualDescendants()
            .OfType<Expander>()
            .Where(e => e.IsEffectivelyVisible && !e.IsExpanded && OnDemand.GetTemplate(e) is not null)
            .ToList();
        var checkedFolds = folds.Count;
        foreach (var fold in folds)
        {
            var name = fold.GetValue(Avalonia.Automation.AutomationProperties.NameProperty);
            Body(fold).Should().BeNull($"the closed fold \"{name}\" has no body yet");
            fold.GetVisualDescendants().OfType<Expander>().Should().BeEmpty($"nothing inside \"{name}\" is built yet");

            fold.IsExpanded = true;
            Ui.Settle();
            var body = Body(fold);
            body.Should().NotBeNull($"opening \"{name}\" builds its body");
            body.IsEffectivelyVisible.Should().BeTrue();
            body.GetVisualDescendants().Should().NotBeEmpty();
            checkedFolds += AssertFoldsBuildWhenOpened(body);

            fold.IsExpanded = false;
            Ui.Settle();
            Body(fold).Should().BeNull($"closing \"{name}\" drops its body");
        }
        return checkedFolds;
    }

    /// <summary>The control built for a fold's body, or null while it has none.</summary>
    public static Control? Body(ContentControl fold) => fold.Presenter?.Child;
}
