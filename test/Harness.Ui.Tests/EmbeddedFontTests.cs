using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AwesomeAssertions;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// What harness ui writes itself can be drawn without system fonts, as in the browser (TASK-0344): a character the
/// embedded Inter lacks shows there as an empty box.
/// </summary>
public sealed class EmbeddedFontTests
{
    /// <summary>
    /// The string literals of the compiled assembly: those of the C# code and the texts of the compiled XAML, without
    /// comments. Inter draws every text that names no font, and ends the Mono list.
    /// </summary>
    [Fact]
    public Task EveryCharacterOfTheUisOwnTextsIsInTheEmbeddedFont() =>
        Ui.RunAsync(() =>
        {
            var glyphs = new Typeface("fonts:Inter#Inter").GlyphTypeface.CharacterToGlyphMap;
            var texts = Literals(typeof(MainView).Assembly.Location);
            texts.Should().Contain("● {0}", "the texts of the XAML are read too").And.Contain("✓");

            texts
                .Where(text => !IsTable(text))
                .SelectMany(text =>
                    text.EnumerateRunes()
                        .Where(rune => rune.Value > 127 && !IsInvisible(rune) && !glyphs.ContainsGlyph(rune.Value))
                        .Select(rune => $"U+{rune.Value:X4} {rune} in \"{text}\"")
                )
                .Distinct()
                .Should()
                .BeEmpty("use c:Icon or a character Inter has");
            return Task.CompletedTask;
        });

    [Fact]
    public Task EveryIconKindOfTheGlanceAndTheActivityIsDrawn() =>
        Ui.RunAsync(() =>
        {
            foreach (
                var kind in new[]
                {
                    "theme",
                    "chevron-right",
                    "database",
                    "library",
                    "question",
                    "workspace",
                    "down",
                    "refresh",
                    "edit",
                    "st-ok",
                    "st-warn",
                    "st-fail",
                    "level-info",
                    "type-other",
                    "feature",
                }
            )
            {
                var app = Application.Current!;
                (app.TryFindResource("Icon." + kind, out _) || app.TryFindResource("IconFill." + kind, out _))
                    .Should()
                    .BeTrue(kind);
            }
            return Task.CompletedTask;
        });

    /// <summary>A lookup table the regex generator packs into a string, not a text.</summary>
    private static bool IsTable(string text) =>
        text.Any(c =>
            c is '\0'
            || char.GetUnicodeCategory(c)
                is UnicodeCategory.OtherLetter
                    or UnicodeCategory.OtherNotAssigned
                    or UnicodeCategory.PrivateUse
        );

    private static bool IsInvisible(Rune rune) =>
        Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format;

    private static HashSet<string> Literals(string path)
    {
        using var stream = File.OpenRead(path);
        using var file = new PEReader(stream);
        var metadata = file.GetMetadataReader();
        var texts = new HashSet<string>(StringComparer.Ordinal);
        for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = metadata.GetNextHandle(handle))
        {
            texts.Add(metadata.GetUserString(handle));
        }
        return texts;
    }
}
