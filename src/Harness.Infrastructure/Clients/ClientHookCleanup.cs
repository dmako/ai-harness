using System.Text;
using System.Text.Json.Nodes;
using Harness.Core.Instructions;

namespace Harness.Infrastructure.Clients;

/// <summary>Ownership-aware editing of client hooks.</summary>
public static class ClientHookCleanup
{
    public const string CodexTrustNote =
        "Codex runs new hooks only after you trust them: run /hooks in Codex and approve harness's.";

    /// <summary>The Windows-only command key harness writes; Codex also reads <c>commandWindows</c>.</summary>
    public const string WindowsKey = "command_windows";

    public const string CodexWindowsProblem =
        "no command_windows: Codex runs hooks through PowerShell on Windows, where this command does not start harness;"
        + " run 'harness hooks install', then re-approve it in Codex /hooks";

    public static IReadOnlyList<ClientTarget> Targets(ClientPaths paths, string client, string scope, string root)
    {
        if (client is not ("claude-code" or "codex"))
        {
            throw new ArgumentException("unknown hook client: " + client);
        }
        var scopes = client is "claude-code" ? new[] { "user", "project", "local" } : ["user", "project"];
        if (scope is not "all" && !scopes.Contains(scope, StringComparer.Ordinal))
        {
            throw new ArgumentException(client + " has no " + scope + " scope for hooks");
        }
        return scopes
            .Where(s => scope is "all" || s == scope)
            .Select(s => new ClientTarget(client, s, TargetPath(paths, client, s, root), []))
            .ToArray();
    }

    private static string TargetPath(ClientPaths paths, string client, string scope, string root)
    {
        if (client is "codex")
        {
            var directory = scope is "user" ? Path.GetDirectoryName(paths.CodexFile)! : Path.Combine(root, ".codex");
            return Path.Combine(directory, "hooks.json");
        }
        var claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var user = string.IsNullOrEmpty(claude) ? Path.Combine(paths.Home, ".claude") : claude;
        var folder = scope is "user" ? user : Path.Combine(root, ".claude");
        return Path.Combine(folder, scope is "local" ? "settings.local.json" : "settings.json");
    }

    public static string Command(string executable, string client, bool? windows = null)
    {
        if (client is not ("claude-code" or "codex"))
        {
            throw new ArgumentException("unknown hook client", nameof(client));
        }
        if (
            executable.IndexOfAny(['\r', '\n', '\0']) >= 0
            || (windows ?? OperatingSystem.IsWindows()) && executable.Contains('"', StringComparison.Ordinal)
        )
        {
            throw new ArgumentException("invalid hook executable path", nameof(executable));
        }
        var quoted = executable;
        if (windows ?? OperatingSystem.IsWindows())
        {
            quoted =
                '"'
                + executable.Replace("$", "\\$", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal)
                + '"';
        }
        else if (executable.Any(c => !char.IsLetterOrDigit(c) && c is not ('/' or '_' or '-' or '.')))
        {
            quoted = "'" + executable.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        }
        return quoted + " hook event --client " + client;
    }

    public static string Installed(string path, string subcommand = "event") =>
        File.Exists(path) && InstalledItem(FileEditor.Read(path), subcommand) is { } item ? Text(item["command"]) : "";

    /// <summary>The harness hook item of the subcommand in the settings text, or null.</summary>
    private static JsonObject? InstalledItem(string text, string subcommand)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var root = JsonConfigurationEditor.ParseObject(text);
        if (
            root["hooks"] is not JsonObject hooks
            || hooks[subcommand is "session" ? "SessionStart" : "PostToolUse"] is not JsonArray groups
        )
        {
            return null;
        }
        return HarnessItem(groups, subcommand);
    }

    /// <summary>
    /// The PowerShell form of a hook command for Codex's <c>command_windows</c>: the call operator and the
    /// executable single-quoted (<c>'</c> doubled), the arguments as they are.
    /// </summary>
    public static string WindowsCommand(string command)
    {
        var (exe, rest) = SplitExecutable(command);
        return "& '" + exe.Replace("'", "''", StringComparison.Ordinal) + "' " + rest.TrimStart();
    }

    /// <summary>
    /// What is wrong with the installed tool-event hook in the file, or empty: the command's own problem, a
    /// Codex entry on Windows without <c>command_windows</c>, or a broken <c>command_windows</c>.
    /// </summary>
    public static string Problem(string path, string client, bool? windows = null)
    {
        var item = File.Exists(path) ? InstalledItem(FileEditor.Read(path), "event") : null;
        if (item is null)
        {
            return "";
        }
        if (CommandProblem(Text(item["command"])) is { Length: > 0 } problem)
        {
            return problem;
        }
        if (client is not "codex" || !(windows ?? OperatingSystem.IsWindows()))
        {
            return "";
        }
        var powershell = WindowsText(item);
        if (powershell.Length is 0)
        {
            return CodexWindowsProblem;
        }
        return CommandProblem(powershell) is { Length: > 0 } broken ? WindowsKey + ": " + broken : "";
    }

    public static string CommandProblem(string command)
    {
        if (command.Length is 0)
        {
            return "";
        }
        var (exe, _) = SplitExecutable(command);
        if (command[0] is not ('"' or '\'' or '&') && exe.Contains('\\', StringComparison.Ordinal))
        {
            return "the executable's path is not quoted: Git Bash drops its backslashes; run 'harness hooks install' again";
        }
        return Path.IsPathRooted(exe) && !File.Exists(new ClientConfiguration(ClientPaths.Current()).Expand(exe))
            ? "executable does not exist; run 'harness hooks install' again"
            : "";
    }

    public static FileChange Install(string path, string client, string command, bool dryRun = false) =>
        Edit(path, client, command, dryRun);

    public static FileChange Install(ClientTarget target, string command, bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Edit(target.Path, target.Client, command, dryRun, () => Missing(target));
    }

    public static FileChange Remove(string path, string client, bool dryRun = false) => Edit(path, client, "", dryRun);

    public static FileChange Remove(ClientTarget target, bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Edit(target.Path, target.Client, "", dryRun, () => Missing(target));
    }

    private static string Missing(ClientTarget target) =>
        target.Scope is "user" && !Directory.Exists(Path.GetDirectoryName(target.Path))
            ? target.Client + " does not appear to be installed (client directory missing)"
            : "";

    public static bool IsHarness(string command, string subcommand)
    {
        var (exe, rest) = SplitExecutable(command);
        var words = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Both separators on every OS: a Windows entry (C:\...\harness.exe) is read on POSIX hosts too.
        var name = exe[(exe.LastIndexOfAny(['/', '\\']) + 1)..];
        return name is "harness" or "harness.exe" && words.Length >= 2 && words[0] is "hook" && words[1] == subcommand;
    }

    public static (string Executable, string Remainder) SplitExecutable(string command)
    {
        command = command.Trim();
        if (command.Length is 0)
        {
            return ("", "");
        }
        if (command[0] is '&' && command.Length > 1 && char.IsWhiteSpace(command[1]))
        {
            return SplitPowerShell(command[1..].TrimStart());
        }

        if (command[0] is not ('\'' or '"'))
        {
            var space = command.IndexOf(' ', StringComparison.Ordinal);
            return space < 0 ? (command, "") : (command[..space], command[(space + 1)..]);
        }
        var quote = command[0];
        var result = new StringBuilder();
        var i = 1;
        while (i < command.Length)
        {
            if (quote is '"' && command[i] is '\\' && i + 1 < command.Length && command[i + 1] is '$' or '`')
            {
                result.Append(command[i + 1]);
                i += 2;
                continue;
            }
            if (quote is '\'' && command.AsSpan(i).StartsWith("'\\''", StringComparison.Ordinal))
            {
                result.Append('\'');
                i += 4;
                continue;
            }
            if (command[i] == quote)
            {
                return (result.ToString(), command[(i + 1)..]);
            }

            result.Append(command[i]);
            i++;
        }
        return (result.ToString(), "");
    }

    /// <summary>The executable after PowerShell's call operator: single-quoted with <c>''</c>, or as a shell would.</summary>
    private static (string Executable, string Remainder) SplitPowerShell(string command)
    {
        if (command.Length is 0 || command[0] is not '\'')
        {
            return SplitExecutable(command);
        }
        var result = new StringBuilder();
        var i = 1;
        while (i < command.Length)
        {
            if (command[i] is not '\'')
            {
                result.Append(command[i]);
                i++;
            }
            else if (i + 1 < command.Length && command[i + 1] is '\'')
            {
                result.Append('\'');
                i += 2;
            }
            else
            {
                return (result.ToString(), command[(i + 1)..]);
            }
        }
        return (result.ToString(), "");
    }

    private static FileChange Edit(
        string path,
        string client,
        string command,
        bool dryRun,
        Func<string>? skipMissing = null
    ) =>
        FileEditor.Apply(
            path,
            (source, exists) =>
            {
                if ((!exists || string.IsNullOrWhiteSpace(source)) && command.Length is 0)
                {
                    return new(source, "absent");
                }
                var output = string.IsNullOrWhiteSpace(source) ? "{}\n" : source;
                HashSet<string> actions = [];
                foreach (
                    var (eventName, subcommand) in client is "claude-code"
                        ? new[] { ("PostToolUse", "event"), ("SessionStart", "session") }
                        : [("PostToolUse", "event")]
                )
                {
                    var result = EditEvent(
                        output,
                        client,
                        eventName,
                        subcommand,
                        command.Replace(" hook event ", " hook " + subcommand + " ", StringComparison.Ordinal)
                    );
                    output = result.Text;
                    actions.Add(result.Action);
                }
                var action = actions switch
                {
                    _ when actions.Contains("update") => "update",
                    _ when actions.Contains("add") && actions.Contains("unchanged") => "update",
                    _ when actions.Contains("add") => "add",
                    _ when actions.Contains("remove") => "remove",
                    _ when actions.Contains("unchanged") => "unchanged",
                    _ => "absent",
                };
                return new(output, action);
            },
            dryRun,
            backup: true,
            skipMissing: skipMissing
        );

    private static TextEdit EditEvent(string source, string client, string eventName, string subcommand, string wanted)
    {
        var root = JsonConfigurationEditor.ParseObject(source);
        var groups = EventGroups(root, eventName);
        var item = HarnessItem(groups, subcommand);
        var current = item is null ? "" : Text(item["command"]);
        var rest = WithoutHarness(groups, subcommand);
        if (wanted.Length is 0 && item is null)
        {
            return new(source, "absent");
        }
        if (
            wanted.Length > 0
            && current == wanted
            && WindowsText(item!) == WantedWindows(client, wanted)
            && rest.Count == groups.Count - 1
        )
        {
            return new(source, "unchanged");
        }
        if (wanted.Length > 0)
        {
            rest.Add((JsonNode?)HookGroup(client, wanted));
        }
        var output = WithGroups(source, root["hooks"] is null, eventName, rest);
        EnsureOnlyHarnessChanged(root, output, eventName, subcommand);
        var action = wanted.Length is 0 ? "remove" : "add";
        return new(output, item is not null && wanted.Length > 0 ? "update" : action);
    }

    /// <summary>The event's hook groups; hooks must be an object and the event an array.</summary>
    private static JsonArray EventGroups(JsonObject root, string eventName)
    {
        var node = root["hooks"];
        if (root.ContainsKey("hooks") && node is not JsonObject)
        {
            throw new InvalidDataException("hooks is not an object");
        }
        var raw = (node as JsonObject)?[eventName];
        if (raw is not null && raw is not JsonArray)
        {
            throw new InvalidDataException("hooks." + eventName + " is not an array");
        }
        return raw as JsonArray ?? [];
    }

    /// <summary>The first harness command hook of the subcommand in the groups; null when there is none.</summary>
    private static JsonObject? HarnessItem(JsonArray groups, string subcommand) =>
        groups
            .OfType<JsonObject>()
            .SelectMany(g => g["hooks"] is JsonArray items ? items : [])
            .OfType<JsonObject>()
            .FirstOrDefault(h => IsHarnessItem(h, subcommand));

    /// <summary>A command hook running harness's subcommand, in its command or its Windows command.</summary>
    private static bool IsHarnessItem(JsonObject hook, string subcommand) =>
        Text(hook["type"]) is "command"
        && (IsHarness(Text(hook["command"]), subcommand) || IsHarness(WindowsText(hook), subcommand));

    /// <summary>The item's Windows-only command (<c>command_windows</c> or <c>commandWindows</c>); empty when none.</summary>
    private static string WindowsText(JsonObject hook) =>
        Text(hook[WindowsKey]) is { Length: > 0 } text ? text : Text(hook["commandWindows"]);

    /// <summary>
    /// The <c>command_windows</c> harness writes: for Codex when the command is the Windows form (a double-quoted
    /// executable, as <see cref="Command"/> writes on Windows); otherwise none.
    /// </summary>
    private static string WantedWindows(string client, string command) =>
        client is "codex" && command.StartsWith('"', StringComparison.Ordinal) ? WindowsCommand(command) : "";

    private static JsonObject HookGroup(string client, string command)
    {
        JsonObject item = new()
        {
            ["type"] = "command",
            ["command"] = command,
            ["timeout"] = 10,
        };
        if (WantedWindows(client, command) is { Length: > 0 } windows)
        {
            item[WindowsKey] = windows;
        }
        if (client is "codex")
        {
            // Codex runs async command hooks in the background (TASK-0280); the event needs no answer.
            item["async"] = true;
        }
        return new JsonObject { ["matcher"] = "", ["hooks"] = new JsonArray(item) };
    }

    /// <summary>The source with the event set to the groups, or removed when none are left; no empty hooks.</summary>
    private static string WithGroups(string source, bool noHooks, string eventName, JsonArray groups)
    {
        string output;
        if (noHooks)
        {
            output = JsonConfigurationEditor.Set(source, [], "hooks", new JsonObject { [eventName] = groups }).Text;
        }
        else if (groups.Count > 0)
        {
            output = JsonConfigurationEditor.Set(source, ["hooks"], eventName, groups).Text;
        }
        else
        {
            output = JsonConfigurationEditor.Delete(source, ["hooks"], eventName).Text;
        }
        if (JsonConfigurationEditor.ParseObject(output)["hooks"] is JsonObject { Count: 0 })
        {
            output = JsonConfigurationEditor.Delete(output, [], "hooks").Text;
        }
        return output;
    }

    private static void EnsureOnlyHarnessChanged(JsonObject root, string output, string eventName, string subcommand)
    {
        if (
            !JsonNode.DeepEquals(
                Strip(root, eventName, subcommand),
                Strip(JsonConfigurationEditor.ParseObject(output), eventName, subcommand)
            )
        )
        {
            throw new InvalidDataException("hook edit would change unrelated configuration; nothing written");
        }
    }

    private static JsonObject Strip(JsonObject root, string eventName, string subcommand)
    {
        var copy = (JsonObject)root.DeepClone();
        if (copy["hooks"] is JsonObject hooks)
        {
            var rest = WithoutHarness(hooks[eventName] as JsonArray ?? [], subcommand);
            hooks.Remove(eventName);
            if (rest.Count > 0)
            {
                hooks[eventName] = rest;
            }
            if (hooks.Count is 0)
            {
                copy.Remove("hooks");
            }
        }
        return copy;
    }

    private static JsonArray WithoutHarness(JsonArray groups, string subcommand)
    {
        JsonArray result = [];
        foreach (var group in groups)
        {
            if (group is not JsonObject obj || obj["hooks"] is not JsonArray items)
            {
                result.Add(group?.DeepClone());
                continue;
            }
            var rest = items
                .Where(item => item is not JsonObject hook || !IsHarnessItem(hook, subcommand))
                .Select(item => item?.DeepClone())
                .ToArray();
            if (rest.Length == items.Count)
            {
                result.Add(group.DeepClone());
            }
            else if (rest.Length > 0)
            {
                var copy = (JsonObject)group.DeepClone();
                copy["hooks"] = new JsonArray(rest);
                result.Add((System.Text.Json.Nodes.JsonNode?)copy);
            }
        }
        return result;
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
