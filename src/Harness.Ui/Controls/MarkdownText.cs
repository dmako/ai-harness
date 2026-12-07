using Markdig;
using MarkView.Avalonia;

namespace Harness.Ui.Controls;

/// <summary>
/// Markdown read as one line of plain text, for the compact places that show an excerpt of a goal or notes (a
/// blueprint's line above its tasks): its words without the markup characters, its lines and list items joined.
/// </summary>
public static class MarkdownText
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseGitHubExtensions().Build();

    /// <summary>The text of <paramref name="markdown"/> on one line; empty for none.</summary>
    public static string Plain(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "";
        }

        var text = Markdown.ToPlainText(markdown, Pipeline);
        return string.Join(' ', text.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
    }
}
