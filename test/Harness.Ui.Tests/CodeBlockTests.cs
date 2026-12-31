using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Highlighting;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>The code blocks of rendered Markdown in the colours of the theme (TASK-0329).</summary>
public sealed class CodeBlockTests
{
    private const string Code = "/* a\nb */ int x = 1; // c";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ACodeBlockHasTheThemesColoursAndFollowsASwitch(bool lazy) =>
        Ui.RunAsync(async () =>
        {
            var viewer = new HarnessMarkdown { Markdown = $"```C#\n{Code}\n```", IsLazyRenderingEnabled = lazy };
            var window = Ui.Show(viewer, 600, 400);
            await Ui.UntilAsync(() => Runs(viewer).Count > 1);

            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark, ThemeVariant.Light })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                var runs = Runs(viewer);
                string.Concat(runs.Select(run => run.Text)).Should().Be(Code);
                runs.Select(run => (run.Text!.Trim(), Color(run.Foreground)))
                    .Where(piece => piece.Item1.Length > 0)
                    .Should()
                    .Equal(
                        ("/* a\nb */", Token("CodeComment", theme)),
                        ("int", Token("CodeKeyword", theme)),
                        ("x =", Token("MarkdownCodeBlockForeground", theme)),
                        ("1", Token("CodeNumber", theme)),
                        (";", Token("MarkdownCodeBlockForeground", theme)),
                        ("// c", Token("CodeComment", theme))
                    );
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        });

    [Theory]
    [InlineData("")]
    [InlineData("text")]
    [InlineData("nosuchlanguage")]
    public Task AnUnknownOrUnlabelledBlockStaysPlain(string label) =>
        Ui.RunAsync(async () =>
        {
            var viewer = new DocsMarkdown { Markdown = $"```{label}\n{Code}\n```", IsLazyRenderingEnabled = false };
            var window = Ui.Show(viewer, 600, 400);
            await Ui.UntilAsync(() => Runs(viewer).Count > 0);

            Runs(viewer).Should().ContainSingle().Which.Text.Should().Be(Code);
            window.Close();
        });

    [Fact]
    public Task AVeryLongLineStaysPlainAndTheNextOneGoesOnFromIt() =>
        Ui.RunAsync(() =>
        {
            var highlighter = new MarkdownHighlighter();
            object? state = null;
            var line = "/* " + new string('1', MarkdownHighlighter.MaxColouredLine);
            highlighter
                .HighlightBoth(line.AsMemory(), "cs", ref state)
                .Should()
                .Equal((line, (IBrush?)null, (IBrush?)null));

            var next = highlighter.HighlightBoth("1 */".AsMemory(), "cs", ref state)!;
            next.Should().ContainSingle().Which.Text.Should().Be("1 */");
            Color(next[0].Dark).Should().Be(Token("CodeComment", ThemeVariant.Dark));
            Color(next[0].Light).Should().Be(Token("CodeComment", ThemeVariant.Light));
            return Task.CompletedTask;
        });

    private static List<Run> Runs(Control viewer) =>
        [
            .. viewer
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(border => border.Classes.Contains("markdown-code-block"))
                .SelectMany(border => border.GetVisualDescendants().OfType<TextBlock>())
                .SelectMany(text => text.Inlines ?? [])
                .OfType<Run>(),
        ];

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static Color? Token(string key, ThemeVariant theme) =>
        Application.Current!.TryGetResource(key, theme, out var brush) ? Color(brush as IBrush) : null;
}
