using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>A long docs section is built in parts and ends as if it were built at once (TASK-0344).</summary>
public sealed class DocsPartsTests
{
    private const string Last = "the very last words";

    /// <summary>Every kind of block the docs use, far longer than the first part.</summary>
    private static string Long()
    {
        var text = new StringBuilder("# A long section\n\n");
        for (var i = 1; i <= 60; i++)
        {
            text.Append(
                $"""
                ## Step {i}

                Paragraph {i} with `code`, **bold** and [a link](#commands), long enough to wrap in the article.

                - one of {i}

                  a second paragraph of it
                - two of {i}

                  ```toml
                  [table.{i}]
                  key = "value" # comment
                  ```

                | Name | What |
                | --- | --- |
                | `n{i}` | cell {i} |

                ```cs
                int x{i} = {i}; // number {i}
                ```


                """.ReplaceLineEndings("\n")
            );
        }
        return text.Append(Last).Append('\n').ToString();
    }

    [Fact]
    public Task ALongSectionIsBuiltInPartsAndEndsAsIfBuiltAtOnce() =>
        Ui.RunAsync(async () =>
        {
            var body = Long();
            var docs = new DocsMarkdown { IsLazyRenderingEnabled = false, Body = body };
            var atOnce = new DocsMarkdown { IsLazyRenderingEnabled = false, Markdown = body };
            docs.IsWhole.Should().BeFalse();
            docs.Markdown!.Length.Should().BeInRange(1, DocsMarkdown.FirstPart);
            body.Should().StartWith(docs.Markdown);

            var window = Ui.Show(new StackPanel { Children = { docs } }, 700, 600);
            var first = docs.GetVisualDescendants().OfType<TextBlock>().First();
            await Ui.UntilAsync(() => docs.IsWhole);
            docs.Markdown.Should().Be(body);
            docs.GetVisualDescendants().OfType<TextBlock>().First().Should().BeSameAs(first, "shown blocks stay");
            Ui.Settle();

            var other = Ui.Show(new StackPanel { Children = { atOnce } }, 700, 600);
            Ui.Settle();
            Drawn(docs).Should().Equal(Drawn(atOnce));
            docs.Bounds.Height.Should().Be(atOnce.Bounds.Height).And.BeGreaterThan(5000);
            other.Close();
            window.Close();
        });

    [Fact]
    public Task SelectAllTakesTheWholeSectionWhileItIsStillBuilt() =>
        Ui.RunAsync(() =>
        {
            var docs = new DocsMarkdown { Body = Long() };
            var window = Ui.Show(new StackPanel(), 700, 600);
            window.Content = docs;
            docs.IsWhole.Should().BeFalse();

            docs.RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.A,
                    KeyModifiers = Application.Current!.PlatformSettings!.HotkeyConfiguration.CommandModifiers,
                }
            );

            docs.IsWhole.Should().BeTrue();
            docs.SelectedText.Should().Contain("Step 1\n").And.EndWith(Last);
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task FindReachesWhatIsNotBuiltYet() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/docs/guide");
            await Ui.UntilAsync(() => ((DocsPage)model.Page!).Doc is not null);
            Ui.Settle();
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            var view = window.GetVisualDescendants().OfType<DocsView>().Single();
            var docs = view.FindControl<DocsMarkdown>("DocText")!;
            MainView.RequestFind();
            docs.Body = Long();
            docs.IsWhole.Should().BeFalse();
            view.FindControl<Border>("NavigationSeparator")!
                .IsVisible.Should()
                .BeFalse("it would move with every part");

            main.FindControl<TextBox>("FindInput")!.Text = Last;
            // the box tells of its text in a job; no frame passes that would add a part
            Dispatcher.UIThread.RunJobs();

            docs.IsWhole.Should().BeTrue();
            main.FindControl<TextBlock>("FindCount")!.Text.Should().Be("1 of 1");
            view.FindControl<Border>("NavigationSeparator")!.IsVisible.Should().BeTrue();
            Ui.Settle();
            var scroller = main.FindControl<ScrollViewer>("PageScroller")!;
            scroller.Offset.Y.Should().BeGreaterThan(5000, "the match is scrolled to");

            docs.Body = Long() + "another section";
            scroller.Offset.Y.Should().Be(0, "another section starts at its beginning");
            await Ui.UntilAsync(() => docs.IsWhole);
            scroller.Offset.Y.Should().Be(0);
            window.Close();
        });

    [Fact]
    public Task AnotherSectionMovesTheListsMarkAndKeepsItsLinks() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/docs/guide");
            var page = (DocsPage)model.Page!;
            await Ui.UntilAsync(() => page.Groups.Count > 0);
            Ui.Settle();
            var list = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "DocList");
            AppLink[] Links() => [.. list.GetVisualDescendants().OfType<AppLink>().Where(l => l.IsVisible)];
            var before = Links();
            Current(before).Should().Be("#/docs/guide");

            model.Navigation.Go("#/docs/commands");
            await Ui.UntilAsync(() => Current(Links()) == "#/docs/commands");

            Links().Should().Equal(before);
            window.Close();

            static string Current(AppLink[] links) => links.Single(l => l.Classes.Contains("current")).Href!;
        });

    /// <summary>The texts as drawn, in order, with their colours and places.</summary>
    private static List<(string Text, string Colours, Rect Bounds)> Drawn(Control viewer) =>
        [
            .. viewer
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(text =>
                    (
                        text.Inlines?.Text ?? text.Text ?? "",
                        string.Join(
                            ",",
                            (text.Inlines ?? [])
                                .OfType<Run>()
                                .Select(run => (run.Foreground as ISolidColorBrush)?.Color.ToString())
                        ),
                        text.Bounds
                    )
                ),
        ];
}
