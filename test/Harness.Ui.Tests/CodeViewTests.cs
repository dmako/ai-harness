using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Highlighting;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Code outside Markdown (TASK-0333): what is coloured in evidence, the YAML of a deployment and fix previews, and
/// that the text itself is what it was without colours.
/// </summary>
public sealed class CodeViewTests
{
    private const string Root = "/api/projects/prj_fixture";

    [Theory]
    [InlineData("src/A.cs", "csharp")]
    [InlineData("A.CS", "csharp")]
    [InlineData(@"src\App\App.csproj", "xml")]
    [InlineData("Directory.Build.props", "xml")]
    [InlineData("packages.lock.json", "json")]
    [InlineData("deploy/values-dev.yaml", "yaml")]
    [InlineData("deploy/Dockerfile", "docker")]
    [InlineData("deploy/Dockerfile.dev", "docker")]
    [InlineData("web.dockerfile", "docker")]
    [InlineData("Makefile", "make")]
    [InlineData("rules.mk", "make")]
    [InlineData("src/types.d.ts", "typescript")]
    [InlineData(".bashrc", "sh")]
    [InlineData("Cargo.lock", "toml")]
    [InlineData("README.md", null)]
    [InlineData("LICENSE", null)]
    [InlineData("templates/_helpers.tpl", null)]
    [InlineData("src.cs/notes", null)]
    [InlineData("a.", null)]
    [InlineData("", null)]
    public void AFilesLanguageComesFromItsNameOrExtension(string path, string? language) =>
        CodeLanguages.OfFile(path).Should().BeSameAs(CodeLanguages.Find(language));

    [Fact]
    public void LineNumbersAndFocusMarksAreNoCode()
    {
        var code = new CodeTextReader(CodeLanguages.Find("cs")).Read(
            ["/* 1", "2 */ int x = 3;"],
            margin: index => new CodeMargin(index is 1 ? ">    2  " : "     1  ", index is 1)
        );

        code.Text.Should().Be("     1  /* 1\n>    2  2 */ int x = 3;");
        Pieces(code)
            .Should()
            .Equal(
                ("1", TokenKind.LineNumber),
                ("/* 1", TokenKind.Comment),
                (">    2", TokenKind.FocusedLine),
                ("2 */", TokenKind.Comment),
                ("int", TokenKind.Keyword),
                ("3", TokenKind.Number)
            );
    }

    [Fact]
    public void ASnippetThatStartsInsideAStarredCommentKnowsIt()
    {
        string[] starred = [" * the 1st", "", " */", "int x;"];
        Read("ts", starred.Where(line => line.Length > 0)).Should().StartWith([("* the 1st", TokenKind.Comment)]);
        Read("ts", starred).Should().NotContain(piece => piece.Kind == TokenKind.Comment, "an empty line has no star");
        Read("cs", ["*p = 1;", "return 2;"]).Should().NotContain(piece => piece.Kind == TokenKind.Comment);
        Read("cs", ["glob(\"**/*.cs\"); // */", "int x;"]).Should().Contain(("int", TokenKind.Keyword));
        Read("yaml", ["* a", "*/"]).Should().NotContain(piece => piece.Kind == TokenKind.Comment);

        static List<(string, TokenKind Kind)> Read(string language, IEnumerable<string> lines)
        {
            string[] all = [.. lines];
            var reader = new CodeTextReader(CodeLanguages.Find(language));
            reader.StartInside(all);
            var code = reader.Read(all);
            code.Text.Should().Be(string.Join('\n', all));
            return Pieces(code);
        }
    }

    [Fact]
    public void YamlPartsGoOnFromEachOtherAndACutLineIsStillReadToItsEnd()
    {
        var reader = new CodeTextReader(CodeLanguages.Find("yaml"));
        var first = reader.Read(["script: |", "  a: 1"], 6);
        var second = reader.Read(["  b: 2", "text: \"" + new string('x', 20), "  c: 3\"", "d: 4"], 10);

        first.Text.Should().Be("script…\n  a: 1");
        Pieces(first).Should().Equal(("script", TokenKind.Key), ("a: 1", TokenKind.String));
        second.Text.Should().Be("  b: 2\ntext: \"xxx…\n  c: 3\"\nd: 4");
        Pieces(second)
            .Should()
            .Equal(
                ("b: 2", TokenKind.String),
                ("text", TokenKind.Key),
                ("\"xxx", TokenKind.String),
                ("c: 3\"", TokenKind.String),
                ("d", TokenKind.Key),
                ("4", TokenKind.Number)
            );
    }

    [Fact]
    public void ThePanelsPartsGoOnFromEachOther()
    {
        var lines = Enumerable.Range(1, DeployedPanel.YamlLines + 2).Select(i => $"  - {i}");
        var panel = new DeployedPanel();
        panel.Write(
            new() { Resource = null!, Yaml = "script: |\n" + string.Join('\n', lines) + "\npassword: (hidden)\n" }
        );
        panel.MoreYamlCommand.Execute(null);

        panel.Yaml[1].Text.Should().Be("  - 200\n  - 201\n  - 202\npassword: (hidden)");
        Pieces(panel.Yaml[1])
            .Should()
            .Equal(
                ("- 200", TokenKind.String),
                ("- 201", TokenKind.String),
                ("- 202", TokenKind.String),
                ("password", TokenKind.Key)
            );

        // another text starts anew
        panel.Write(new() { Resource = null!, Yaml = "a: 1" });
        Pieces(panel.Yaml.Should().ContainSingle().Subject)
            .Should()
            .Equal(("a", TokenKind.Key), ("1", TokenKind.Number));
    }

    [Fact]
    public void AVeryLongLineStaysPlain()
    {
        var line = "int " + new string('1', MarkdownHighlighter.MaxColouredLine);
        var code = CodeText.Of(line + "\nint", "cs");
        code.Text.Should().Be(line + "\nint");
        Pieces(code).Should().Equal(("int", TokenKind.Keyword));
    }

    [Fact]
    public Task TheColoursAreTheThemesAndFollowASwitch() =>
        Ui.RunAsync(() =>
        {
            var view = new CodeView { Code = CodeText.Of("int x = 1; // é\n\n/* a\nb */ y", "cs") };
            var window = Ui.Show(view, 600, 400);
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark, ThemeVariant.Light })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                var ink = ((ISolidColorBrush)view.Foreground!).Color;
                Drawn(view)
                    .Should()
                    .Equal(
                        ("int", Token("CodeKeyword", theme)),
                        ("x =", ink),
                        ("1", Token("CodeNumber", theme)),
                        (";", ink),
                        ("// é", Token("CodeComment", theme)),
                        ("/* a", Token("CodeComment", theme)),
                        ("b */", Token("CodeComment", theme)),
                        ("y", ink)
                    );

                // what is selected has the colour of the block, which can be read on the selection
                (view.SelectionStart, view.SelectionEnd) = (13, 2);
                Drawn(view)
                    .Take(4)
                    .Should()
                    .Equal(
                        ("in", Token("CodeKeyword", theme)),
                        ("t x = 1; //", ink),
                        ("é", Token("CodeComment", theme)),
                        ("/* a", Token("CodeComment", theme))
                    );
                view.ClearSelection();
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            return Task.CompletedTask;
        });

    /// <summary>The same text in a plain block and in colours: lines, sizes, hits and selection are equal.</summary>
    [Fact]
    public Task ItIsLaidOutSelectedAndCopiedAsPlainTextIs() =>
        Ui.RunAsync(async () =>
        {
            var text = "using System;\r\n\n\tint x = 1; // é 😀 عربى\n" + new string('x', 300) + " \"s\"\n";
            var plain = new SelectableTextBlock { Text = text, Classes = { "mono", "small" } };
            var view = new CodeView { Code = CodeText.Of(text, "cs"), Classes = { "mono", "small" } };
            var window = Ui.Show(new StackPanel { Children = { plain, view } }, 600, 400);
            Ui.Settle();

            view.Code.Pieces.Should().NotBeEmpty();
            view.Text.Should().Be(text);
            view.Bounds.Size.Should().Be(plain.Bounds.Size);
            view.TextLayout.TextLines.Select(line => (line.FirstTextSourceIndex, line.Length))
                .Should()
                .Equal(plain.TextLayout.TextLines.Select(line => (line.FirstTextSourceIndex, line.Length)));
            for (var i = 0; i <= text.Length; i++)
            {
                // the runs are added up in another order, so the last digits may differ
                var (hit, expected) = (view.TextLayout.HitTestTextPosition(i), plain.TextLayout.HitTestTextPosition(i));
                hit.X.Should().BeApproximately(expected.X, 1e-6);
                hit.Y.Should().BeApproximately(expected.Y, 1e-6);
                hit.Width.Should().BeApproximately(expected.Width, 1e-6);
                hit.Height.Should().BeApproximately(expected.Height, 1e-6);
            }

            view.Focus();
            view.SelectAll();
            view.SelectedText.Should().Be(text);
            (view.SelectionStart, view.SelectionEnd) = (2, 28);
            Ui.Settle();
            view.SelectedText.Should().Be(text[2..28]);
            view.Copy();
            (await window.Clipboard!.TryGetTextAsync()).Should().Be(text[2..28]);

            var from = view.TranslatePoint(new Point(1, 5), window)!.Value;
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(40, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(from + new Point(40, 0), MouseButton.Left);
            view.SelectedText.Should().NotBeEmpty().And.Be(text[view.SelectionStart..view.SelectionEnd]);
            window.Close();
        });

    [Fact]
    public Task EvidenceIsColouredByItsFileAndFindFindsIt() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/snippet"] = """
                {"snippet":{"path":"src/A.cs","start":9,"focus":[10,11],"truncated":true,
                 "lines":["/// <summary>","return 1;","int y = 2;",""]}}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture"
            );
            _ = model.ShowEvidenceCommand.ExecuteAsync("src/A.cs:10");
            await Ui.UntilAsync(() =>
                model.Services.Dialogs.Current is EvidenceDialog { Panes: [{ Text.Length: > 20 }] }
            );
            Ui.Settle();

            var view = window.GetVisualDescendants().OfType<CodeView>().Single();
            view.Text.Should()
                .Be("     9  /// <summary>\n>   10  return 1;\n>   11  int y = 2;\n    12  \n… truncated");
            var theme = view.ActualThemeVariant;
            Drawn(view)
                .Take(5)
                .Should()
                .Equal(
                    ("9", Token("Muted", theme)),
                    ("/// <summary>", Token("CodeComment", theme)),
                    (">   10", Token("Ink", theme)),
                    ("return", Token("CodeKeyword", theme)),
                    ("1", Token("CodeNumber", theme))
                );

            // the lines that are meant have a ground of their own, and a selection is seen on it
            Color[] Corners()
            {
                using var frame = window.CaptureRenderedFrame()!;
                return
                [
                    .. Enumerable
                        .Range(0, 5)
                        .Select(index =>
                        {
                            // the first character of each line, up in its corner where no glyph is
                            var line = view.TextLayout.TextLines[index];
                            var at = view.TranslatePoint(new Point(1, (index * line.Height) + 2), window)!.Value;
                            return Ui.Pixel(frame, (int)at.X, (int)at.Y);
                        }),
                ];
            }
            var before = Corners();
            before[1].Should().Be(Token("AccentWash", theme)!.Value);
            before[2].Should().Be(before[1]);
            before[0].Should().Be(before[3]).And.Be(before[4]).And.NotBe(before[1]);
            view.SelectAll();
            Ui.Settle();
            Corners()[1].Should().NotBe(before[1]);
            view.ClearSelection();

            MainView.RequestFind();
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<TextBox>("FindInput")!.Text = "10  return 1;\n";
            Ui.Settle();
            main.FindControl<TextBlock>("FindCount")!.Text.Should().Be("1 of 1");
            view.Classes.Should().Contain("find-current");
            model.Services.Dialogs.Current!.Cancel();
            window.Close();
        });

    [Theory]
    [InlineData("""{"path":"src","start":0,"folder":true,"lines":["int.cs","2.cs"]}""", "int.cs\n2.cs", 0)]
    [InlineData("""{"path":"notes.txt","start":1,"lines":["int 1"]}""", "     1  int 1", 1)]
    [InlineData("""{"path":"src/A.cs"}""", "(No source lines available.)", 0)]
    [InlineData(
        """{"path":"src/A.ts","start":7,"lines":[" * let 1"," */","let x"]}""",
        "     7   * let 1\n     8   */\n     9  let x",
        6
    )]
    public Task FoldersMessagesAndUnknownFilesStayPlain(string snippet, string text, int pieces) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/snippet"] = $$"""{"snippet":{{snippet}}}""";
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture"
            );
            _ = model.ShowEvidenceCommand.ExecuteAsync("src/A:1");
            await Ui.UntilAsync(() =>
                model.Services.Dialogs.Current is EvidenceDialog { Panes: [{ Text: not "Loading…" }] }
            );
            var pane = ((EvidenceDialog)model.Services.Dialogs.Current!).Panes[0];
            pane.Text.Should().Be(text);
            pane.Code.Pieces.Should().HaveCount(pieces);
            model.Services.Dialogs.Current.Cancel();
            window.Close();
        });

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task EvidencePassesTheUiChecks(int panes) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers[Root + "/snippet"] = """
                        {"snippet":{"path":"src/A.cs","start":9,"focus":[10,10],"lines":["// one","return 1;","int y = 2;"]}}
                        """;
                    var (window, _, model) = await Ui.OpenMainAsync(
                        width,
                        height,
                        api: api,
                        address: "#/p/prj_fixture/architecture"
                    );
                    var finding = new FindingRow(
                        new Harness.Ui.Api.Finding
                        {
                            Kind = "duplicate",
                            Level = "warn",
                            Title = "Copies",
                            Evidence = ["src/A.cs:10", "src/B.cs:10", "src/C.cs:10"],
                        },
                        false
                    );
                    _ = panes is 1
                        ? model.ShowEvidenceCommand.ExecuteAsync("src/A.cs:10")
                        : model.CompareThreeEvidenceCommand.ExecuteAsync(finding);
                    await Ui.UntilAsync(() =>
                        model.Services.Dialogs.Current is EvidenceDialog dialog
                        && dialog.Panes.Count == panes
                        && dialog.Panes.All(pane => pane.Text != "Loading…")
                    );
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Fact]
    public Task AFixPreviewColoursWhatIsAddedAndRemoved() =>
        Ui.RunAsync(async () =>
        {
            const string Diff = "@@ -1,2 +1,2 @@\n- command = \"old\"\n+ command = \"harness\"\n  args = 1";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/p/prj_fixture/health");
            var dialog = new FixPreviewDialog("Would update config.toml:", Diff) { Title = "Fix" };
            _ = model.Services.Dialogs.ShowAsync(dialog);
            await Ui.UntilAsync(() => window.GetVisualDescendants().OfType<CodeView>().Any());

            var view = window.GetVisualDescendants().OfType<CodeView>().Single();
            view.Name.Should().Be("FixDiff");
            view.Text.Should().Be(Diff);
            var theme = view.ActualThemeVariant;
            Drawn(view)
                .Should()
                .Equal(
                    ("@@ -1,2 +1,2 @@", Token("CodeKey", theme)),
                    ("- command = \"old\"", Token("CodeRemoved", theme)),
                    ("+ command = \"harness\"", Token("CodeAdded", theme)),
                    ("args = 1", ((ISolidColorBrush)view.Foreground!).Color)
                );
            dialog.Cancel();
            window.Close();
        });

    [Fact]
    public Task AFixPreviewPassesTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, model) = await Ui.OpenMainAsync(width, height, address: "#/p/prj_fixture/health");
                    var diff = "- a = 1\n+ a = " + new string('2', 200);
                    _ = model.Services.Dialogs.ShowAsync(
                        new FixPreviewDialog("Would update a file:", diff) { Title = "Fix" }
                    );
                    await Ui.UntilAsync(() => window.GetVisualDescendants().OfType<CodeView>().Any());
                    Ui.Settle();
                    return window;
                }
            )
        );

    /// <summary>The runs as they are laid out, without blanks around them and without those of blanks only.</summary>
    private static List<(string, Color?)> Drawn(CodeView view) =>
        [
            .. Runs(view)
                .Select(run =>
                    (run.Text.ToString().Trim(), (run.Properties!.ForegroundBrush as ISolidColorBrush)?.Color)
                )
                .Where(run => run.Item1.Length > 0),
        ];

    private static IEnumerable<TextRun> Runs(CodeView view) =>
        view.TextLayout.TextLines.SelectMany(line => line.TextRuns).Where(run => run.Properties is not null);

    private static List<(string, TokenKind Kind)> Pieces(CodeText code) =>
        [.. code.Pieces.Select(piece => (code.Text.Substring(piece.Start, piece.Length).Trim(), piece.Kind))];

    private static Color? Token(string key, ThemeVariant theme) =>
        Application.Current!.TryGetResource(key, theme, out var brush) ? (brush as ISolidColorBrush)?.Color : null;
}
