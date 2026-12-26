using Avalonia.Controls;
using Avalonia.Controls.Templates;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// <see cref="OnDemand"/> (TASK-0013): a part gets its content, and its template builds, only while it is shown; an
/// Expander that does not use it keeps the content written inside it.
/// </summary>
public sealed class OnDemandTests
{
    private static readonly FuncDataTemplate<string> Words = new((text, _) => new TextBlock { Text = text });

    [Fact]
    public Task APartIsBuiltOnlyWhileShown() =>
        Ui.RunAsync(() =>
        {
            var part = new ContentControl();
            OnDemand.SetTemplate(part, Words);
            OnDemand.SetContent(part, "history");
            var window = Ui.Show(part, 400, 200);

            part.Content.Should().BeNull("a hidden part has nothing to build");
            OnDemandChecks.Body(part).Should().BeNull();

            OnDemand.SetShown(part, true);
            Ui.Settle();
            OnDemandChecks.Body(part).Should().BeOfType<TextBlock>().Which.Text.Should().Be("history");

            OnDemand.SetContent(part, "changed");
            Ui.Settle();
            OnDemandChecks
                .Body(part)
                .Should()
                .BeOfType<TextBlock>()
                .Which.DataContext.Should()
                .Be("changed", "a shown part keeps its controls and follows its data");

            OnDemand.SetShown(part, false);
            Ui.Settle();
            part.Content.Should().BeNull();
            OnDemandChecks.Body(part).Should().BeNull("hiding the part drops what it built");
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task AFoldIsBuiltWhileOpenAndAnOrdinaryOneKeepsItsContent() =>
        Ui.RunAsync(() =>
        {
            var fold = new Expander { Header = "Fold" };
            OnDemand.SetTemplate(fold, Words);
            OnDemand.SetContent(fold, "body");
            var inline = new TextBlock { Text = "inline" };
            var ordinary = new Expander { Header = "Ordinary", Content = inline };
            var window = Ui.Show(new StackPanel { Children = { fold, ordinary } }, 400, 300);

            OnDemandChecks.Body(fold).Should().BeNull("a closed fold builds nothing");
            fold.IsExpanded = true;
            Ui.Settle();
            OnDemandChecks.Body(fold).Should().BeOfType<TextBlock>().Which.Text.Should().Be("body");
            fold.IsExpanded = false;
            Ui.Settle();
            OnDemandChecks.Body(fold).Should().BeNull("closing the fold drops its body");

            ordinary.IsExpanded = true;
            Ui.Settle();
            ordinary.IsExpanded = false;
            Ui.Settle();
            ordinary
                .Content.Should()
                .BeSameAs(inline, "an Expander without OnDemand.Content keeps what is written inside it");
            window.Close();
            return Task.CompletedTask;
        });
}
