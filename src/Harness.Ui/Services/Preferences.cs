using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Ui.Services;

/// <summary>
/// What this page keeps for the person using it: in the browser its localStorage under "harness.", so every tab on
/// one address shares them; on the desktop a JSON file in the user's local application data, so they survive
/// restarts (<see cref="FilePreferences"/>); in memory in tests and previews. Never shared between browsers.
/// </summary>
public interface IPreferences
{
    string? Get(string key);

    void Set(string key, string value);
}

/// <summary>Preferences kept for as long as the page lives.</summary>
public sealed class InMemoryPreferences : IPreferences
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public string? Get(string key) => _values.GetValueOrDefault(key);

    public void Set(string key, string value) => _values[key] = value;
}

/// <summary>
/// Preferences kept in a JSON file (an object of string values). A missing, empty or malformed file reads as no
/// preferences and is replaced by the next write; every write goes to a temporary file beside it that then
/// replaces it, so a crash leaves the old file or the new one, never half of one. A write merges with what the file
/// holds then, so another app window's choices stay.
/// </summary>
public sealed class FilePreferences(string path) : IPreferences
{
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _values;

    /// <summary>The desktop app's file: harness/ui-app/preferences.json in the user's local application data.</summary>
    public static string DefaultPath() =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify
            ),
            "harness",
            "ui-app",
            "preferences.json"
        );

    public string Path { get; } = path;

    public string? Get(string key)
    {
        lock (_gate)
        {
            return (_values ??= Read()).GetValueOrDefault(key);
        }
    }

    public void Set(string key, string value)
    {
        lock (_gate)
        {
            var values = Read();
            values[key] = value;
            _values = values;
            try
            {
                Write(values);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { /* The choice still holds for this run; it is written again with the next one. */
            }
        }
    }

    private Dictionary<string, string> Read()
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path)) is JsonObject all)
            {
                foreach (var (key, node) in all)
                {
                    if (node is JsonValue v && v.TryGetValue<string>(out var text))
                    {
                        values[key] = text;
                    }
                }
            }
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { /* No file or an unreadable one: no preferences. */
        }
        return values;
    }

    private void Write(Dictionary<string, string> values)
    {
        var all = new JsonObject();
        foreach (var (key, value) in values.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            all[key] = value;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var temporary =
            Path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            File.WriteAllText(temporary, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, Path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
