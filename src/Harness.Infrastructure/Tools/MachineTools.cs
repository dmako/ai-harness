using Harness.Core.Providers;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;

namespace Harness.Infrastructure.Tools;

/// <summary>
/// One tool harness works with on this machine: an agent client (Claude Code, Codex) that can have the harness MCP
/// server, a provider (ripwire, codebase-memory, Roslyn-Backed-MCP) that harness can start, or a search tool (rg, fd)
/// the built-in search uses. State is configured (harness uses it), available (found, harness is not set up with it: an option,
/// not a problem), off (configured and switched off), missing (not found; Hint says how to get it) or broken (still
/// configured, but it cannot run: a removed pack; Hint says what replaced it, and setting it up turns it off). Table
/// is a provider's [providers.&lt;table&gt;] in the global config, when it has one; Pin its package and version when
/// it is started through dnx with a pinned package.
/// </summary>
public sealed record MachineTool(
    string Name,
    string Title,
    string Kind,
    string Executable,
    string Path,
    string State,
    string Detail,
    bool CanSetUp,
    string? Hint = null,
    string? Homepage = null,
    string? Table = null,
    ProviderPin? Pin = null
)
{
    /// <summary>
    /// Whether a provider is switched on: set up, or broken (on, but it cannot run); what harness ui's switch shows.
    /// </summary>
    public bool On => State is MachineTools.Configured or MachineTools.Broken;
}

/// <summary>The result of setting a tool up: what changed and where.</summary>
public sealed record MachineToolSetup(string Name, bool Changed, string Path, string Message);

/// <summary>
/// Detects the agent clients and provider tools on this machine and whether harness is set up with each, and sets
/// one up: a provider gets its [providers.&lt;name&gt;] table in the global config with the command found, a client
/// gets the harness MCP server in its user configuration, a switched-off one is switched back on.
/// </summary>
public static class MachineTools
{
    public const string Client = "client";
    public const string Provider = "provider";
    public const string Search = "search";

    public const string Configured = "configured";
    public const string Available = "available";
    public const string Off = "off";
    public const string Missing = "missing";
    public const string Broken = "broken";

    /// <summary>Roslyn-Backed-MCP: its pack's name, which dnx starts at the version the pack pins.</summary>
    public const string Roslyn = "roslyn-backed-mcp";

    private sealed record Definition(
        string Name,
        string Title,
        string Kind,
        string[] Executables,
        string? Hint = null,
        string? Homepage = null
    );

    private static readonly Definition[] Definitions =
    [
        new(
            "claude-code",
            "Claude Code",
            Client,
            ["claude"],
            "npm install -g @anthropic-ai/claude-code",
            "https://docs.claude.com/en/docs/claude-code/overview"
        ),
        new("codex", "Codex", Client, ["codex"], "npm install -g @openai/codex", "https://github.com/openai/codex"),
        new("rg", "ripgrep", Search, ["rg"], null, "https://github.com/BurntSushi/ripgrep"),
        new("fd", "fd", Search, ["fd", "fdfind"], null, "https://github.com/sharkdp/fd"),
        new(
            "ripwire",
            "ripwire",
            Provider,
            ["ripwire"],
            "install ripwire from its releases and put it on PATH",
            "https://github.com/redhat-et/ripwire"
        ),
        new(
            "codebase-memory",
            "codebase-memory-mcp",
            Provider,
            ["codebase-memory-mcp"],
            "install codebase-memory-mcp from its releases and put it on PATH",
            "https://github.com/DeusData/codebase-memory-mcp"
        ),
        new(
            Roslyn,
            "Roslyn-Backed-MCP",
            Provider,
            [ConfigurationLoader.LauncherCommand],
            "install the .NET SDK (10 or later): its dnx starts Roslyn-Backed-MCP",
            "https://github.com/sight-picture/Roslyn-Backed-MCP"
        ),
    ];

    /// <summary>The names of the tools harness detects, in the order they are listed.</summary>
    public static IReadOnlyList<string> Names { get; } = Definitions.Select(d => d.Name).ToArray();

    /// <summary>Where one of these tools (by name: claude-code, codex, rg…) is on PATH; empty when it is not.</summary>
    public static string Locate(string name, ToolLocator? locator = null) =>
        Definitions.FirstOrDefault(d => d.Name == name) is { } definition
            ? (locator ?? new ToolLocator()).Find("", definition.Executables)
            : throw new ArgumentException("unknown tool \"" + name + "\"", nameof(name));

    /// <summary>
    /// Each tool's state against these providers (the global configuration's) and the clients' user
    /// configurations; executables are looked up with <paramref name="locator"/>.
    /// </summary>
    public static IReadOnlyList<MachineTool> Detect(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        ClientConfiguration clients,
        ToolLocator? locator = null,
        string? platform = null
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(clients);
        locator ??= new ToolLocator();
        var search = providers.GetValueOrDefault(SearchTools.ProviderName);
        var tools = new SearchToolset(
            locator.Find(search?.Rg ?? "", "rg"),
            locator.Find(search?.Fd ?? "", "fd", "fdfind")
        );
        var searchStatus = SearchTools.Status(providers, tools, platform);
        return Definitions
            .Select(definition =>
                definition.Kind switch
                {
                    Client => DetectClient(definition, clients, locator),
                    Search => DetectSearch(definition, searchStatus, tools, platform),
                    _ => DetectProvider(definition, providers, locator),
                }
            )
            .Concat(DetectPinned(providers, locator))
            .Concat(DetectRemoved(providers))
            .ToArray();
    }

    /// <summary>
    /// Each other provider of the global config started through dnx with a pinned package: listed by its table, with
    /// its package and version, set up or off. The table a known tool is listed by (<see cref="Entry"/>) is not listed
    /// again, and the built-in NuGet provider starts nothing.
    /// </summary>
    private static IEnumerable<MachineTool> DetectPinned(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        ToolLocator locator
    ) =>
        providers
            .Where(pair =>
                !Definitions.Any(definition =>
                    definition.Kind is Provider && Entry(providers, definition.Name)?.Name == pair.Key
                )
            )
            .Select(pair => (pair.Key, pair.Value, Pin: ProviderPins.Of(pair.Key, pair.Value)))
            .Where(entry => entry.Pin is not null)
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry =>
            {
                var (name, configured, pin) = entry;
                var path = locator.Find(configured.Command, ConfigurationLoader.LauncherCommand);
                var on = configured.IsEnabled();
                var detail = PinnedDetail(name, configured, pin!, path);
                return new MachineTool(
                    name,
                    name,
                    Provider,
                    ConfigurationLoader.LauncherCommand,
                    path,
                    on ? Configured : Off,
                    detail,
                    !on,
                    Table: name,
                    Pin: pin
                );
            });

    /// <summary>What a provider started through dnx runs: its package and version, and whether it is on.</summary>
    private static string PinnedDetail(string name, ProviderConfiguration configured, ProviderPin pin, string path) =>
        $"[providers.{name}] starts {pin.Package} {pin.Version} through "
        + (path.Length > 0 ? path : configured.Command + ", which is not found")
        + (configured.IsEnabled() ? "" : "; enabled = false");

    /// <summary>
    /// Each provider the global config still names with a removed pack: it is there, but it cannot run, so it is
    /// listed as broken with what replaced it, and setting it up turns it off; one turned off is listed off.
    /// </summary>
    private static IEnumerable<MachineTool> DetectRemoved(
        IReadOnlyDictionary<string, ProviderConfiguration> providers
    ) =>
        providers
            .Where(pair => pair.Value.Type is RemovedPacks.ProviderType)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new MachineTool(
                pair.Key,
                pair.Key,
                Provider,
                "",
                "",
                pair.Value.IsEnabled() ? Broken : Off,
                $"[providers.{pair.Key}]: {RemovedPacks.Detail(pair.Value.Pack)}"
                    + (pair.Value.IsEnabled() ? "" : "; enabled = false"),
                true,
                RemovedPacks.Fix(pair.Key, pair.Value.Pack),
                Table: pair.Key
            ));

    private static MachineTool DetectClient(Definition definition, ClientConfiguration clients, ToolLocator locator)
    {
        var path = locator.Find("", definition.Executables);
        var status = clients.Detect(clients.Get(definition.Name), "");
        var user = status.Entries.FirstOrDefault(entry => entry.Scope is "user");
        if (user is not null)
        {
            var detail = "harness MCP server in " + user.ConfigPath;
            if (user.Problem.Length > 0)
            {
                detail += ": " + user.Problem;
            }
            return Tool(definition, path, Configured, detail, false);
        }
        if (path.Length > 0)
        {
            return Tool(definition, path, Available, $"detected at {path}; harness is not set up in it yet", true);
        }
        return Tool(definition, path, Missing, $"{definition.Executables[0]} not found on PATH", false);
    }

    private static MachineTool DetectSearch(
        Definition definition,
        SearchStatus status,
        SearchToolset tools,
        string? platform
    )
    {
        var path = definition.Name is "rg" ? tools.Rg : tools.Fd;
        var hint = SearchTools.InstallHint(platform);
        if (status.State is SearchTools.Off)
        {
            return Tool(definition, path, Off, status.Detail, path.Length > 0, hint);
        }
        if (path.Length is 0)
        {
            var missing = definition.Name is "rg"
                ? "rg not found on PATH: the built-in search has no text search"
                : "fd (or fdfind) not found on PATH: file search falls back to 'rg --files'";
            return Tool(definition, path, Missing, missing, false, hint);
        }
        var detail =
            status.State is SearchTools.Superseded
                ? $"found at {path}; {status.Detail}"
                : $"found at {path}; the built-in search uses it";
        return Tool(definition, path, Configured, detail, false);
    }

    private static MachineTool DetectProvider(
        Definition definition,
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        ToolLocator locator
    )
    {
        var entry = Entry(providers, definition.Name);
        if (entry is not null)
        {
            var (name, configured) = entry.Value;
            var path = locator.Find(configured.Command, definition.Executables);
            var pin = ProviderPins.Of(name, configured);
            var detail = pin is not null
                ? PinnedDetail(name, configured, pin, path)
                : ConfiguredDetail(name, configured, definition, path);
            var state = State(definition, configured, path);
            return Tool(definition, path, state, detail, state is Off) with { Table = name, Pin = pin };
        }
        var found = locator.Find("", definition.Executables);
        return found.Length > 0
            ? Tool(definition, found, Available, $"detected at {found}; not configured as a provider yet", true)
            : Tool(definition, found, Missing, $"{definition.Executables[0]} not found on PATH", false);
    }

    private static string State(Definition definition, ProviderConfiguration configured, string path)
    {
        if (configured.IsEnabled())
        {
            return Configured;
        }
        // one started by dnx that is off and cannot start offers no switch: it would turn on nothing that runs
        return path.Length is 0 && definition.Name is Roslyn ? Missing : Off;
    }

    private static string ConfiguredDetail(
        string name,
        ProviderConfiguration configured,
        Definition definition,
        string path
    )
    {
        if (!configured.IsEnabled())
        {
            return $"[providers.{name}] enabled = false";
        }
        return path.Length > 0
            ? $"[providers.{name}] runs {path}"
            : $"[providers.{name}] runs {Command(configured, definition)}, which is not found";
    }

    private static string Command(ProviderConfiguration configured, Definition definition) =>
        configured.Command.Length > 0 ? configured.Command : definition.Executables[0];

    private static (string Name, ProviderConfiguration Configuration)? Entry(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        string pack
    ) =>
        providers
            .Where(pair => pair.Key == pack || pair.Value.Pack == pack)
            .OrderBy(pair => pair.Key != pack)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => ((string, ProviderConfiguration)?)(pair.Key, pair.Value))
            .FirstOrDefault();

    private static MachineTool Tool(
        Definition definition,
        string path,
        string state,
        string detail,
        bool canSetUp,
        string? hint = null
    ) =>
        new(
            definition.Name,
            definition.Title,
            definition.Kind,
            definition.Executables[0],
            path,
            state,
            detail,
            canSetUp,
            state is Missing ? hint ?? definition.Hint : null,
            definition.Homepage
        );

    /// <summary>
    /// Sets one tool up as <see cref="Detect"/> found it: a client gets the harness MCP server
    /// (<paramref name="server"/>) in its user configuration; a provider its [providers.&lt;name&gt;] table in the
    /// global config with the command found (enabled again when it was off); the built-in search is switched back
    /// on; a broken provider (a removed pack) is turned off. A tool that cannot be set up (missing, already configured) is refused with an
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public static async Task<MachineToolSetup> SetUpAsync(
        MachineTool tool,
        string globalConfigurationPath,
        ClientConfiguration clients,
        ServerSpec server,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(server);
        if (!tool.CanSetUp)
        {
            throw new InvalidOperationException(
                tool.State switch
                {
                    Missing => $"{tool.Title} is not installed: {tool.Hint}",
                    _ => $"{tool.Title} is already set up ({tool.Detail})",
                }
            );
        }
        if (tool.Kind is Client)
        {
            var target = clients.Targets(tool.Name, "user", "").Single();
            var change = clients.Install(target, server);
            return new(
                tool.Name,
                change.Writes,
                target.Path,
                $"{tool.Title}: harness MCP server added to {target.Path}; restart its sessions to pick it up"
            );
        }
        List<(string Key, string Value)> keys = [];
        string table;
        if (tool.Kind is Search)
        {
            table = "providers." + SearchTools.ProviderName;
            keys.Add(("enabled", "true"));
        }
        else
        {
            table = "providers." + (tool.Table ?? tool.Name);
            if (tool.State is Broken)
            {
                keys.Add(("enabled", "false"));
            }
            else if (tool.State is Available && tool.Name is not Roslyn)
            {
                keys.Add(("command", TomlValues.Toml(tool.Path)));
            }
            else
            {
                // Roslyn-Backed-MCP takes its pack's command and args, so the version pinned moves with harness
                keys.Add(("enabled", "true"));
            }
        }
        return await SetGlobalAsync(tool.Name, globalConfigurationPath, table, keys, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Switches a provider on or off, whatever its state: enabled = true or false in its [providers.&lt;table&gt;] in the
    /// global config. One only detected (no table yet) is set up when switched on; one not installed, or a tool that
    /// is not a provider, is refused with an <see cref="InvalidOperationException"/>.
    /// </summary>
    public static async Task<MachineToolSetup> SwitchAsync(
        MachineTool tool,
        bool on,
        string globalConfigurationPath,
        ClientConfiguration clients,
        ServerSpec server,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (tool.Kind is not Provider)
        {
            throw new InvalidOperationException($"{tool.Title} is not a provider: only providers are switched");
        }
        if (tool.State is Missing)
        {
            throw new InvalidOperationException($"{tool.Title} is not installed: {tool.Hint}");
        }
        if (tool.Table is null)
        {
            // only detected: switching it on sets it up, and it is off already
            return on
                ? await SetUpAsync(tool, globalConfigurationPath, clients, server, cancellationToken)
                    .ConfigureAwait(false)
                : new(tool.Name, false, globalConfigurationPath, $"{tool.Title} is not set up: it is off already");
        }
        return await SetGlobalAsync(
                tool.Name,
                globalConfigurationPath,
                "providers." + tool.Table,
                [("enabled", on ? "true" : "false")],
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static async Task<MachineToolSetup> SetGlobalAsync(
        string name,
        string path,
        string table,
        IReadOnlyList<(string Key, string Value)> keys,
        CancellationToken cancellationToken
    )
    {
        var before = File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)
            : "";
        var bom = before.Length > 0 && before[0] == 0xFEFF ? before[..1] : "";
        var text = before[bom.Length..];
        var update = ConfigurationExample.SetTable(
            text.Length is 0 ? ConfigurationExample.GlobalHeader : text,
            table,
            keys
        );
        if (update.Problem.Length > 0)
        {
            throw new InvalidOperationException($"{path} {update.Problem}");
        }
        if (!update.Changed)
        {
            return new(name, false, path, $"{path} already has [{table}]");
        }
        try
        {
            ConfigurationLoader.LoadFiles(path, "", new Dictionary<string, string> { [path] = update.Text });
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException($"[{table}] would not load: {error.Message}", error);
        }
        await ProjectLifecycle
            .WriteConfigurationAsync(path, bom + update.Text, cancellationToken)
            .ConfigureAwait(false);
        return new(name, true, path, $"set [{table}] in {path}");
    }
}
