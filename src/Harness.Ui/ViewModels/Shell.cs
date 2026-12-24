using System.Globalization;
using Harness.Ui.Api;
using Harness.Ui.Navigation;

namespace Harness.Ui.ViewModels;

/// <summary>Small helpers the shell's pages share (app.js plural, ago, stateIcon, workspace cards).</summary>
public static class Shell
{
    /// <summary>"1 project", "3 projects".</summary>
    public static string Plural(int n, string word) =>
        n.ToString(CultureInfo.InvariantCulture) + " " + (n is 1 ? word : word + "s");

    /// <summary>How long ago an ISO time was (app.js ago()): just now, 5 min ago, 3 h ago, 2 days ago.</summary>
    public static string Ago(string? iso, DateTimeOffset? now = null)
    {
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var then))
        {
            return "";
        }
        var seconds = ((now ?? DateTimeOffset.UtcNow) - then).TotalSeconds;
        return seconds switch
        {
            < 60 => "just now",
            < 3600 => $"{Math.Floor(seconds / 60).ToString(CultureInfo.InvariantCulture)} min ago",
            < 48 * 3600 => $"{Math.Floor(seconds / 3600).ToString(CultureInfo.InvariantCulture)} h ago",
            _ => $"{Math.Floor(seconds / 86400).ToString(CultureInfo.InvariantCulture)} days ago",
        };
    }

    /// <summary>"3 projects still being read": what a page says of the projects whose state is not known yet.</summary>
    public static string BeingRead(int n) => Plural(n, "project") + " still being read";

    /// <summary>A state kind in words (app.js STATE_WORD).</summary>
    public static string StateWord(string kind) =>
        kind switch
        {
            "ok" => "ok",
            "stale" => "stale index",
            "warn" => "needs a fix",
            "checking" => "still being read",
            _ => "unreadable",
        };

    /// <summary>The icon of a state kind (app.js STATE_ICON): a shape per state, never colour alone.</summary>
    public static string StateIcon(string kind) =>
        kind switch
        {
            "ok" => "st-ok",
            "stale" => "refresh",
            "warn" => "st-warn",
            "checking" => "st-checking",
            _ => "st-fail",
        };
}
