using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Xunit;

namespace Harness.Ui.Tests;

public sealed class MonoFontTests
{
    private const string Embedded = "JetBrains Mono NL";

    /// <summary>
    /// The browser has none of the system families <c>Mono</c> names first; this machine may have some, so they are
    /// swapped for names no machine has.
    /// </summary>
    private static FontFamily AsInTheBrowser()
    {
        Application.Current!.TryFindResource("Mono", out var resource).Should().BeTrue();
        var names = resource.Should().BeOfType<FontFamily>().Which.FamilyNames.ToArray();
        names[^2..].Should().Equal(Embedded, "Inter");
        var absent = Enumerable.Range(1, names.Length - 2).Select(i => $"Absent family {i}");
        return new FontFamily(
            string.Join(", ", [.. absent, "avares://Harness.Ui/Fonts#" + Embedded, "fonts:Inter#Inter"])
        );
    }

    [Theory]
    [InlineData(FontWeight.Normal)]
    [InlineData(FontWeight.SemiBold)]
    public Task WithoutSystemFontsMonoIsTheEmbeddedMonospaceFont(FontWeight weight) =>
        Ui.RunAsync(() =>
        {
            var family = AsInTheBrowser();
            var typeface = new Typeface(family, FontStyle.Normal, weight);
            // the SemiBold face reports its style in the name
            typeface.GlyphTypeface.FamilyName.Should().StartWith(Embedded);
            typeface.GlyphTypeface.Weight.Should().Be(weight);

            double Width(string text)
            {
                var block = new TextBlock
                {
                    Text = text,
                    FontFamily = family,
                    FontWeight = weight,
                };
                block.Measure(Size.Infinity);
                return block.DesiredSize.Width;
            }

            Width(new string('i', 40)).Should().Be(Width(new string('W', 40)));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(FontWeight.Normal)]
    [InlineData(FontWeight.SemiBold)]
    public Task TheEmbeddedFontHasTheCharactersCodeAndIdsShow(FontWeight weight) =>
        Ui.RunAsync(() =>
        {
            var glyphs = new Typeface(AsInTheBrowser(), FontStyle.Normal, weight).GlyphTypeface.CharacterToGlyphMap;
            // Czech, the punctuation and symbols of the UI, arrows, box drawing and blocks, Greek, Cyrillic
            const string Shown =
                "AZaz09áčďéěíňóřšťúůýžÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ·×…–—‘’“”•›−←↑→↓↗▲▼▸▾◇○●⚠✓✕─│┌┐└┘├┤┬┴┼═║╭╮╯╰▁▄█αβγλμабвгджя";
            Shown.Where(c => !glyphs.ContainsGlyph(c)).Should().BeEmpty();
            return Task.CompletedTask;
        });

    [Fact]
    public Task MonoTextAndMarkdownCodeUseTheMonoResource() =>
        Ui.RunAsync(async () =>
        {
            var id = new SelectableTextBlock { Text = "TASK-0334", Classes = { "mono" } };
            var viewer = new HarnessMarkdown
            {
                Markdown = "`inline`\n\n```\ncode block\n```",
                IsLazyRenderingEnabled = false,
            };
            var window = Ui.Show(new StackPanel { Children = { id, viewer } }, 600, 400);
            await Ui.UntilAsync(() => CodeBlock() is not null);
            Application.Current!.TryFindResource("Mono", out var mono).Should().BeTrue();

            id.FontFamily.Should().Be(mono);
            CodeBlock()!.FontFamily.Should().Be(mono);
            viewer
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .SelectMany(text => text.Inlines ?? [])
                .OfType<Run>()
                .Should()
                .ContainSingle(run => run.Text == "inline")
                .Which.FontFamily.Should()
                .Be(mono);
            window.Close();

            TextBlock? CodeBlock() =>
                viewer
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(text =>
                        (text.Text ?? text.Inlines?.Text)?.Contains("code block", StringComparison.Ordinal) is true
                    );
        });
}
