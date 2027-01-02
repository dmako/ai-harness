using System.Text.Json.Serialization;
using Harness.Core.Architecture;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Configuration;

public sealed record HarnessConfiguration
{
    public StorageConfiguration Storage { get; set; } = new();
    public LogConfiguration Log { get; set; } = new();
    public SyncConfiguration Sync { get; set; } = new();

    /// <summary>The release check of harness update and the Machine page ([update], read from the global file).</summary>
    public UpdateConfiguration Update { get; set; } = new();

    /// <summary>How the MCP server shapes tool results ([mcp]).</summary>
    public McpConfiguration Mcp { get; set; } = new();
    public ArchitectureConfiguration Architecture { get; set; } = new();
    public Dictionary<string, ProviderConfiguration> Providers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Model prices that add to or override harness's shipped price table ([pricing.&lt;model&gt;]).</summary>
    public Dictionary<string, PriceConfiguration> Pricing { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The project's SCM chosen by hand ([scm]), when its remotes do not map to one.</summary>
    public ScmProjectConfiguration Scm { get; set; } = new();

    public string ResolveDatabasePath(string stateRoot) => Path.GetFullPath(Storage.DbPath, stateRoot);
}

public sealed record StorageConfiguration
{
    public string DbPath { get; set; } = Path.Combine(".harness", "harness.db");
    public int BusyTimeoutMs { get; set; } = 5000;
}

public sealed record LogConfiguration
{
    public string Level { get; set; } = "info";
}

public sealed record SyncConfiguration
{
    public string[] Ignore { get; set; } = [];
}

/// <summary>
/// Whether harness looks for a newer release on GitHub (the Machine page, at most daily) and whether prereleases
/// count. harness update always asks.
/// </summary>
public sealed record UpdateConfiguration
{
    public bool Check { get; set; } = true;
    public bool Prerelease { get; set; }
}

/// <summary>
/// The MCP server's tool results: a list result (memory_search) stops adding items before its JSON exceeds
/// ResponseBytes and returns a next_cursor for the rest, so it stays under MCP clients' tool-output limits.
/// </summary>
public sealed record McpConfiguration
{
    public const int DefaultResponseBytes = Harness.Core.Projects.HarnessRuntime.DefaultResponseBytes;
    public const int MinimumResponseBytes = 2_000;

    public int ResponseBytes { get; set; } = DefaultResponseBytes;
}

public sealed record ArchitectureConfiguration
{
    public ComplexityConfiguration Complexity { get; set; } = new();
    public PackagesConfiguration Packages { get; set; } = new();
    public MutationsConfiguration Mutations { get; set; } = new();
    public DeploymentConfiguration Deployment { get; set; } = new();
}

/// <summary>
/// Problems of what the repository deploys, its Helm charts (TASK-0307). A sync renders the charts for them, without the
/// network and for at most TimeoutMs altogether. Each kind of finding has its level (off, info, warn or problem).
/// </summary>
public sealed record DeploymentConfiguration
{
    public static IReadOnlyList<string> Levels => MutationsConfiguration.Levels;

    public bool Enabled { get; set; } = true;
    public int TimeoutMs { get; set; } = 10_000;
    public string Template { get; set; } = "problem";
    public string Dependency { get; set; } = "warn";
    public string Package { get; set; } = "warn";
    public string Credential { get; set; } = "warn";
    public string Reference { get; set; } = "warn";
    public string Image { get; set; } = "warn";
    public string Resources { get; set; } = "info";
    public string Probe { get; set; } = "info";
    public string Revision { get; set; } = "warn";

    /// <summary>Each kind's configuration key with its level.</summary>
    public IReadOnlyList<(string Key, string Level)> All() =>
        [
            ("template", Template),
            ("dependency", Dependency),
            ("package", Package),
            ("credential", Credential),
            ("reference", Reference),
            ("image", Image),
            ("resources", Resources),
            ("probe", Probe),
            ("revision", Revision),
        ];
}

/// <summary>
/// Potential side effects (TASK-0283): C# types' mutating members and their mutation scopes, from roslyn-backed-mcp's
/// workspace. Enabled has the types of changed C# files asked after a sync, in the background (TASK-0301); TimeoutMs bounds
/// a sync that cannot hand that over and asks by itself. Each scope's level is what a member writing that way is reported as (off, info, warn or problem), the
/// highest of its scopes winning.
/// </summary>
public sealed record MutationsConfiguration
{
    public static IReadOnlyList<string> Levels { get; } = ["off", "info", "warn", "problem"];

    public bool Enabled { get; set; } = true;
    public int TimeoutMs { get; set; } = 120_000;
    public string Field { get; set; } = "off";
    public string Collection { get; set; } = "off";
    public string Io { get; set; } = "info";
    public string Network { get; set; } = "info";
    public string Process { get; set; } = "info";
    public string Database { get; set; } = "info";

    /// <summary>The level configured for a mutation scope; an unknown scope is not reported.</summary>
    public string LevelOf(string scope) =>
        scope switch
        {
            Harness.Core.Architecture.MutationScopes.Field => Field,
            Harness.Core.Architecture.MutationScopes.Collection => Collection,
            Harness.Core.Architecture.MutationScopes.IO => Io,
            Harness.Core.Architecture.MutationScopes.Network => Network,
            Harness.Core.Architecture.MutationScopes.Process => Process,
            Harness.Core.Architecture.MutationScopes.Database => Database,
            _ => "off",
        };

    /// <summary>The highest level among the scopes, or null when every one is off.</summary>
    public string? LevelOf(IEnumerable<string> scopes) =>
        scopes
            .Select(LevelOf)
            .Where(level => level is "info" or "warn" or "problem")
            .OrderByDescending(level =>
                level switch
                {
                    "problem" => 3,
                    "warn" => 2,
                    _ => 1,
                }
            )
            .FirstOrDefault();
}

/// <summary>
/// NuGet, npm and pub package lookups (TASK-0141, TASK-0287, TASK-0314): newer stable versions and known
/// vulnerabilities from the project's package sources, npm registries and pub.dev, shown in Architecture; vulnerable
/// packages are findings, outdated ones only with Outdated.
/// </summary>
public sealed record PackagesConfiguration
{
    public bool Enabled { get; set; } = true;
    public bool Outdated { get; set; }
}

/// <summary>
/// The lowest cyclomatic complexity reported as a note, a warning and a problem, for the languages listed;
/// a language's own table overrides any of them.
/// </summary>
public sealed record ComplexityConfiguration
{
    public static IReadOnlyList<string> Known { get; } = ["csharp", "go", "typescript", "dart"];

    public string[] Languages { get; set; } = ["csharp", "go", "typescript", "dart"];
    public int Note { get; set; } = 11;
    public int Warn { get; set; } = 21;
    public int Problem { get; set; } = 51;
    public ComplexityLevels? Csharp { get; set; }
    public ComplexityLevels? Go { get; set; }
    public ComplexityLevels? Typescript { get; set; }
    public ComplexityLevels? Dart { get; set; }
    public MetricsConfiguration Metrics { get; set; } = new();

    public IReadOnlyDictionary<string, ComplexityThresholds> Thresholds() =>
        Languages.Distinct(StringComparer.Ordinal).ToDictionary(language => language, For, StringComparer.Ordinal);

    public ComplexityThresholds For(string language)
    {
        var own = language switch
        {
            "csharp" => Csharp,
            "go" => Go,
            "typescript" => Typescript,
            "dart" => Dart,
            _ => null,
        };
        return new(own?.Note ?? Note, own?.Warn ?? Warn, own?.Problem ?? Problem);
    }
}

/// <summary>
/// Exact C# complexity from roslyn-backed-mcp's workspace (TASK-0245): Enabled (the default, since its real-server tests
/// passed ten runs in a row on Windows, Linux and macOS) has changed C# files measured after a sync, in the
/// background (TASK-0301); TimeoutMs bounds a sync that cannot hand that over and measures by itself.
/// </summary>
public sealed record MetricsConfiguration
{
    public bool Enabled { get; set; } = true;
    public int TimeoutMs { get; set; } = 120_000;
}

public sealed record ComplexityLevels
{
    public int? Note { get; set; }
    public int? Warn { get; set; }
    public int? Problem { get; set; }
}

/// <summary>
/// A model's API price in US dollars per million tokens. Left out, a kind keeps the shipped entry's price; for a
/// model harness does not ship, cached input and 5-minute cache writes cost what input costs. The 1-hour cache write
/// left out is the shipped one too, unless the entry sets the input price: then it is twice that, as Anthropic bills it.
/// </summary>
public sealed record PriceConfiguration
{
    public double? Input { get; set; }
    public double? CachedInput { get; set; }
    public double? CacheWrite { get; set; }

    [JsonPropertyName("cache_write_1h")]
    public double? CacheWriteHour { get; set; }
    public double? Output { get; set; }
}

/// <summary>
/// [scm]: an SCM configured on this machine by name, the project's path on it (group/sub/repo, owner/repo) and the
/// remote to match; each is optional and empty fields leave the choice to the remotes.
/// </summary>
public sealed record ScmProjectConfiguration
{
    public string Name { get; set; } = "";
    public string Project { get; set; } = "";
    public string Remote { get; set; } = "";

    public Harness.Scm.ScmProjectOverride ToOverride() => new(Name.Trim(), Project.Trim(), Remote.Trim());
}

public sealed record ConfigurationSources(string Global, string Project);

public sealed record LoadedConfiguration(HarnessConfiguration Value, ConfigurationSources Sources);
