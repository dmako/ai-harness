using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Harness.Ui.Highlighting;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>A source location and its loaded snippet or an explanation when it cannot be read.</summary>
public sealed partial class EvidencePane(string location) : ObservableObject
{
    public string Location { get; } = location;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    public partial CodeText Code { get; set; } = CodeText.Plain("Loading…");

    public string Text => Code.Text;
}

/// <summary>Source snippets for one location or a comparison of related locations.</summary>
public sealed class EvidenceDialog : DialogViewModel<bool>
{
    public ObservableCollection<EvidencePane> Panes { get; } = [];

    protected override Task AcceptAsync()
    {
        Close(true);
        return Task.CompletedTask;
    }

    public async Task LoadAsync(UiServices services, string endpoint, IReadOnlyList<string> locations, int span)
    {
        foreach (var location in locations)
        {
            Panes.Add(new EvidencePane(location));
        }
        await Task.WhenAll(Panes.Select(p => LoadPaneAsync(services, endpoint, p, span)));
    }

    private static async Task LoadPaneAsync(UiServices services, string endpoint, EvidencePane pane, int span)
    {
        try
        {
            var path =
                $"{endpoint}?at={Uri.EscapeDataString(pane.Location)}&span={span.ToString(CultureInfo.InvariantCulture)}";
            var answer = await services.Api.ReadAsync(path, CancellationToken.None);
            var snippet = answer.GetProperty("snippet");
            var start = snippet.TryGetProperty("start", out var n) ? n.GetInt32() : 0;
            var folder = snippet.TryGetProperty("folder", out var f) && f.ValueKind is JsonValueKind.True;
            var focus =
                snippet.TryGetProperty("focus", out var range) && range.ValueKind is JsonValueKind.Array
                    ? range
                        .EnumerateArray()
                        .Where(x => x.ValueKind is JsonValueKind.Number)
                        .Select(x => x.GetInt32())
                        .ToArray()
                    : [];
            string[] lines =
                snippet.TryGetProperty("lines", out var ls) && ls.ValueKind is JsonValueKind.Array
                    ? [.. ls.EnumerateArray().Select(line => line.GetString() ?? "")]
                    : [];
            var file = snippet.TryGetProperty("path", out var name) ? name.GetString() ?? "" : "";
            var code = folder ? CodeText.Plain(string.Join("\n", lines)) : Source(file, lines, start, focus);
            if (code.Text.Length is 0)
            {
                code = CodeText.Plain("(No source lines available.)");
            }
            pane.Code =
                snippet.TryGetProperty("truncated", out var cut) && cut.ValueKind is JsonValueKind.True
                    ? code.Then("… truncated")
                    : code;
        }
        catch (Exception e)
            when (e
                    is Harness.Ui.Api.HarnessApiException
                        or HttpRequestException
                        or JsonException
                        or InvalidOperationException
                        or KeyNotFoundException
            )
        {
            pane.Code = CodeText.Plain("Source unavailable: " + e.Message);
        }
    }

    /// <summary>The lines of a file, each after its number and, when it is one of the focus, a mark.</summary>
    private static CodeText Source(string file, string[] lines, int start, int[] focus)
    {
        var reader = new CodeTextReader(CodeLanguages.OfFile(file));
        if (start > 1)
        {
            reader.StartInside(lines);
        }
        return reader.Read(lines, margin: Margin);

        CodeMargin Margin(int index)
        {
            var number = start + index;
            var focused = focus.Length >= 2 && number >= focus[0] && number <= focus[1];
            return new($"{(focused ? '>' : ' ')}{number, 5}  ", focused);
        }
    }
}
