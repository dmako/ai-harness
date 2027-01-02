using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Configuration;

internal static class ConfigurationValidation
{
    private static readonly string[] Capabilities =
    [
        "code.symbol_search",
        "code.text_search",
        "code.file_search",
        "project.overview",
        "code.callers",
        "code.references",
        "code.context",
        "code.impact",
        "code.flow",
        "package.search",
        "package.info",
        "package.types",
        "package.type_definition",
        "package.skills",
        "arch.dependencies",
        "arch.cycles",
        "arch.change_coupling",
        "arch.duplicates",
        "arch.dead_code",
        "arch.complexity",
    ];
    private static readonly string[] Fields =
    [
        "name",
        "qualified_name",
        "label",
        "path",
        "start_line",
        "end_line",
        "snippet",
        "score",
        "depth",
        "related_name",
        "related_path",
        "related_line",
        "members",
        "count",
        "confidence",
    ];
    private static readonly string[] Languages = ["csharp", "typescript", "go", "python", "java", "dart"];

    internal static void Validate(HarnessConfiguration configuration)
    {
        Require(!string.IsNullOrWhiteSpace(configuration.Storage.DbPath), "storage.db_path must not be empty");
        Require(configuration.Storage.BusyTimeoutMs >= 0, "storage.busy_timeout_ms must be >= 0");
        Require(
            configuration.Mcp.ResponseBytes >= McpConfiguration.MinimumResponseBytes,
            $"mcp.response_bytes must be >= {McpConfiguration.MinimumResponseBytes}"
        );
        Require(
            configuration.Log.Level is "debug" or "info" or "warn" or "error",
            "log.level must be debug, info, warn or error"
        );
        ValidateComplexity(configuration.Architecture.Complexity);
        ValidateMutations(configuration.Architecture.Mutations);
        ValidateDeployment(configuration.Architecture.Deployment);
        ValidateScm(configuration.Scm);
        foreach (var (name, provider) in configuration.Providers.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ValidateProvider($"providers.{name}", provider);
        }
        foreach (var (model, price) in configuration.Pricing.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Require(
                new[] { price.Input, price.CachedInput, price.CacheWrite, price.CacheWriteHour, price.Output }.All(v =>
                    v is null or >= 0
                ),
                $"pricing.{model}: prices must be >= 0"
            );
        }
    }

    private static void ValidateComplexity(ComplexityConfiguration complexity)
    {
        foreach (var language in complexity.Languages)
        {
            Require(
                ComplexityConfiguration.Known.Contains(language, StringComparer.Ordinal),
                "architecture.complexity.languages: unknown language (csharp, go, typescript or dart)"
            );
        }
        Require(complexity.Metrics.TimeoutMs > 0, "architecture.complexity.metrics.timeout_ms must be > 0");
        foreach (var language in ComplexityConfiguration.Known)
        {
            var levels = complexity.For(language);
            Require(
                levels.Note >= 1 && levels.Note <= levels.Warn && levels.Warn <= levels.Problem,
                $"architecture.complexity ({language}) must satisfy 1 <= note <= warn <= problem"
            );
        }
    }

    private static void ValidateMutations(MutationsConfiguration mutations)
    {
        Require(mutations.TimeoutMs > 0, "architecture.mutations.timeout_ms must be > 0");
        foreach (
            var (key, level) in new[]
            {
                ("field", mutations.Field),
                ("collection", mutations.Collection),
                ("io", mutations.Io),
                ("network", mutations.Network),
                ("process", mutations.Process),
                ("database", mutations.Database),
            }
        )
        {
            Require(
                MutationsConfiguration.Levels.Contains(level, StringComparer.Ordinal),
                $"architecture.mutations.{key} must be off, info, warn or problem"
            );
        }
    }

    private static void ValidateDeployment(DeploymentConfiguration deployment)
    {
        Require(deployment.TimeoutMs > 0, "architecture.deployment.timeout_ms must be > 0");
        foreach (var (key, level) in deployment.All())
        {
            Require(
                DeploymentConfiguration.Levels.Contains(level, StringComparer.Ordinal),
                $"architecture.deployment.{key} must be off, info, warn or problem"
            );
        }
    }

    /// <summary>The [scm] fields' shape; whether the named SCM exists is told when the project is resolved.</summary>
    private static void ValidateScm(ScmProjectConfiguration scm)
    {
        Require(
            scm.Name.Trim().Length is 0 || Harness.Scm.ScmEntryRules.IsValidName(scm.Name.Trim()),
            "scm.name: " + Harness.Scm.ScmEntryRules.NameRule
        );
        var project = scm.Project.Trim().Trim('/');
        Require(
            project.Length is 0
                || project.Split('/') is { Length: >= 2 } parts
                    && parts.All(part => part.Length > 0 && !part.Any(char.IsWhiteSpace)),
            "scm.project must be the project's full path, e.g. group/repo or owner/repo"
        );
        Require(
            scm.Project.Trim().Length is 0 || scm.Name.Trim().Length > 0,
            "scm.project needs scm.name: the SCM the project is on"
        );
        Require(!scm.Remote.Any(char.IsWhiteSpace), "scm.remote must be a remote's name");
    }

    private static void ValidateProvider(string key, ProviderConfiguration provider)
    {
        if (provider.Type is RemovedPacks.ProviderType)
        {
            // a removed pack still in use: nothing to start or check, it is named unavailable instead
            return;
        }

        Require(
            provider.Type is "mcp" or "harness" or SearchTools.ProviderType,
            $"{key}: set pack, type = \"mcp\" or type = \"harness\""
        );
        Require(provider.Dir is "" or "project", $"{key}.dir must be project or empty");
        Require(provider.TimeoutMs >= 0, $"{key}.timeout_ms must be >= 0");
        if (provider.Type is SearchTools.ProviderType)
        {
            ValidateBuiltIn(key, provider);
            return;
        }

        Require(
            provider.Rg.Length == 0 && provider.Fd.Length == 0,
            $"{key}: rg and fd are [providers.search] settings"
        );
        Require(!provider.IsEnabled() || !string.IsNullOrWhiteSpace(provider.Command), $"{key}.command is required");
        Require(
            provider.Only.All(capability => Capabilities.Contains(capability, StringComparer.Ordinal)),
            $"{key}.only: unknown capability"
        );
        Require(
            provider.Languages.All(language => Languages.Contains(language, StringComparer.Ordinal)),
            $"{key}.languages: unknown language"
        );
        if (provider.Type == "harness")
        {
            Require(
                provider.Capabilities.Count == 0
                    && provider.Freshness.Length == 0
                    && provider.Refresh is null
                    && provider.Resolve is null
                    && !provider.IndexWorktrees
                    && provider.Env.Count == 0
                    && provider.Load is null
                    && !provider.Shared
                    && provider.IdleMinutes == 0
                    && provider.MemoryMb == 0,
                $"{key}: harness providers report capabilities, freshness and refresh themselves"
            );
            return;
        }

        ValidateMcpProvider(key, provider);
    }

    /// <summary>
    /// The built-in search ([providers.search]): enabled, rg, fd and the routing keys; the built-in package
    /// providers ([providers.nuget], [providers.npm], [providers.pub]): enabled and the routing keys. Nothing to start.
    /// </summary>
    private static void ValidateBuiltIn(string key, ProviderConfiguration provider)
    {
        if (PackageTools.All.FirstOrDefault(builtIn => key == "providers." + builtIn.Name) is { } package)
        {
            Require(
                provider.Rg.Length == 0 && provider.Fd.Length == 0,
                $"{key}: rg and fd are [providers.search] settings"
            );
            Require(
                provider.Only.All(capability => package.Offered.Contains(capability, StringComparer.Ordinal)),
                $"{key}.only: the built-in {package.Display} provider serves " + string.Join(", ", package.Offered)
            );
            Require(
                provider.Languages.All(language => Languages.Contains(language, StringComparer.Ordinal)),
                $"{key}.languages: unknown language"
            );
            return;
        }

        Require(
            key == "providers." + SearchTools.ProviderName,
            $"{key}: type = \"{SearchTools.ProviderType}\" is the built-in search, [providers.{SearchTools.ProviderName}], or a built-in package provider, [providers.{PackageTools.ProviderName}], [providers.{PackageTools.NpmProviderName}] or [providers.{PackageTools.PubProviderName}]"
        );
        Require(
            provider.Command.Length == 0
                && provider.Args.Length == 0
                && provider.Dir.Length == 0
                && provider.Capabilities.Count == 0
                && provider.Freshness.Length == 0
                && provider.Refresh is null
                && provider.Resolve is null
                && !provider.IndexWorktrees
                && provider.Env.Count == 0
                && provider.Load is null
                && !provider.Shared
                && provider.IdleMinutes == 0
                && provider.MemoryMb == 0,
            $"{key}: the built-in search takes enabled, rg, fd, timeout_ms, only, languages and context"
        );
        Require(
            provider.Only.All(capability => capability is "code.text_search" or "code.file_search"),
            $"{key}.only: the built-in search serves code.text_search and code.file_search"
        );
    }

    private static void ValidateMcpProvider(string key, ProviderConfiguration provider)
    {
        Require(provider.Capabilities.Count > 0, $"{key}.capabilities: map at least one capability to a tool");
        Require(provider.Freshness is "" or "live" or "indexed", $"{key}.freshness must be live or indexed");
        Require(
            !provider.IndexWorktrees || provider.Refresh is not null && provider.Resolve is not null,
            $"{key}.index_worktrees needs refresh and resolve"
        );
        if (provider.Resolve is { } resolve)
        {
            Require(
                !string.IsNullOrWhiteSpace(resolve.Tool)
                    && !string.IsNullOrWhiteSpace(resolve.Match)
                    && !string.IsNullOrWhiteSpace(resolve.Value),
                $"{key}.resolve: tool, match and value are required"
            );
            Require(
                resolve.IndexNames is "" or ResolveMapping.NamedByRoot,
                $"{key}.resolve.index_names must be \"{ResolveMapping.NamedByRoot}\" or left out"
            );
            Require(
                resolve.Check is null
                    || !string.IsNullOrWhiteSpace(resolve.Check.Tool)
                        && !string.IsNullOrWhiteSpace(resolve.Check.Match),
                $"{key}.resolve.check: tool and match are required"
            );
            CheckRegex(resolve.Unknown, $"{key}.resolve.unknown");
        }

        if (provider.Refresh is { } refresh)
        {
            Require(!string.IsNullOrWhiteSpace(refresh.Tool), $"{key}.refresh.tool is required");
            CheckRegex(refresh.Skip, $"{key}.refresh.skip");
            CheckRegex(refresh.Busy, $"{key}.refresh.busy");
            CheckRegex(refresh.Retry, $"{key}.refresh.retry");
        }

        Require(
            provider.Env.Keys.All(name =>
                name.Length > 0 && !name.Contains('=', StringComparison.Ordinal) && !name.Any(char.IsWhiteSpace)
            ),
            $"{key}.env: a variable name must not be empty or contain '=' or spaces"
        );
        if (provider.Load is { } load)
        {
            Require(
                !string.IsNullOrWhiteSpace(load.Tool) && !string.IsNullOrWhiteSpace(load.Value),
                $"{key}.load: tool and value are required"
            );
            CheckArguments(load.Args, $"{key}.load.args");
        }

        ValidateSymbols(key + ".symbols", provider.Symbols);
        Require(
            provider.IdleMinutes is >= 0 and <= 10080 && provider.MemoryMb >= 0,
            $"{key}: idle_minutes must be between 0 and 10080 (a week) and memory_mb not negative"
        );
        Require(
            provider.Shared || provider.IdleMinutes == 0 && provider.MemoryMb == 0,
            $"{key}: idle_minutes and memory_mb apply to a shared server (shared = true)"
        );
        foreach (var (capability, mapping) in provider.Capabilities.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ValidateMapping($"{key}.capabilities.{capability}", capability, mapping, provider.Capabilities);
        }
    }

    private static void ValidateSymbols(string key, SymbolsMapping? symbols)
    {
        if (symbols is null)
        {
            return;
        }

        Require(
            !string.IsNullOrWhiteSpace(symbols.Tool)
                && symbols.Items.Length > 0
                && symbols.Qualified.Length > 0
                && symbols.Value.Length > 0,
            $"{key} needs tool, items, qualified and value"
        );
        Require(symbols.More.Length > 0 == symbols.Page.Length > 0, $"{key}.more and page go together");
        CheckArguments(symbols.Args, $"{key}.args");
        CheckArguments(symbols.KnownArgs, $"{key}.known_args");
    }

    private static void ValidateMapping(
        string key,
        string capability,
        CapabilityMapping mapping,
        IReadOnlyDictionary<string, CapabilityMapping> mapped
    )
    {
        Require(Capabilities.Contains(capability, StringComparer.Ordinal), $"{key}: unknown capability");
        if (mapping.Walk.Length > 0)
        {
            ValidateWalk(key, mapping, mapped);
            return;
        }

        Require(mapping.Depth == 0, $"{key}.depth needs walk");
        CheckCall(mapping, key, capability);
        if (mapping.Overloads is { } overloads)
        {
            Require(
                !string.IsNullOrWhiteSpace(overloads.Tool)
                    && overloads.Items.Length > 0
                    && overloads.Value.Length > 0
                    && overloads.Arg.Length > 0,
                $"{key}.overloads needs tool, items, value and arg"
            );
            Require(
                overloads.Next.Length > 0 == overloads.Page.Length > 0,
                $"{key}.overloads.next and page go together"
            );
            CheckArguments(overloads.Args, $"{key}.overloads.args");
        }

        Require(mapping.Combine is "" or "first" or "all", $"{key}.combine must be first or all");
        foreach (var call in mapping.Chain)
        {
            Require(
                call.Chain.Length == 0
                    && call.Combine.Length == 0
                    && call.Walk.Length == 0
                    && call.Depth == 0
                    && call.Overloads is null,
                $"{key}.chain: nested chain/combine/walk/overloads is not allowed"
            );
            CheckCall(call, $"{key}.chain", capability);
        }
    }

    /// <summary>A walk names another capability of the provider that has a tool, and nothing a call has.</summary>
    private static void ValidateWalk(
        string key,
        CapabilityMapping mapping,
        IReadOnlyDictionary<string, CapabilityMapping> mapped
    )
    {
        Require(
            mapped.TryGetValue(mapping.Walk, out var walked) && walked.Walk.Length == 0,
            $"{key}.walk must name another capability of this provider that has a tool"
        );
        Require(mapping.Depth is >= 0 and <= 8, $"{key}.depth must be between 1 and 8 (0 means 4)");
        Require(
            mapping.Tool.Length == 0
                && mapping.Args.Count == 0
                && mapping.Items.Length == 0
                && mapping.Fields.Count == 0
                && mapping.Pattern.Length == 0
                && mapping.Chain.Length == 0
                && mapping.Combine.Length == 0
                && mapping.Overloads is null,
            $"{key}: a walk takes walk, depth and evidence only; the walked capability's mapping makes the calls"
        );
    }

    private static void CheckArguments(Dictionary<string, JsonElement> args, string key) =>
        Require(
            args.Values.All(value =>
                value.ValueKind
                    is JsonValueKind.String
                        or JsonValueKind.Number
                        or JsonValueKind.True
                        or JsonValueKind.False
            ),
            $"{key}: only strings, numbers and booleans are supported"
        );

    private static void CheckCall(CapabilityMapping mapping, string key, string capability)
    {
        Require(!string.IsNullOrWhiteSpace(mapping.Tool), $"{key}.tool is required");
        Require(
            mapping.Fields.All(field =>
                Fields.Contains(field.Key, StringComparer.Ordinal) && !string.IsNullOrWhiteSpace(field.Value)
            ),
            $"{key}.fields: unknown field or empty path"
        );
        Require(mapping.Evidence is "" or "exact" or "inferred", $"{key}.evidence must be exact or inferred");
        Require(
            mapping.Kind is "" or "symbol" or "match" or "file" or "package" or "relation",
            $"{key}.kind is invalid"
        );
        CheckArguments(mapping.Args, $"{key}.args");
        if (capability is "package.info" or "package.type_definition")
        {
            Require(
                mapping.Pattern.Length == 0 && mapping.Items.Length == 0 && mapping.Fields.Count == 0,
                $"{key}: text capability cannot have items, fields or pattern"
            );
        }

        CheckRegex(mapping.Miss, $"{key}.miss");
        if (mapping.Pattern.Length > 0)
        {
            Require(
                mapping.Items.Length == 0 && mapping.Fields.Count == 0,
                $"{key}: use pattern or items/fields, not both"
            );
            var expression = CheckRegex(mapping.Pattern, $"{key}.pattern")!;
            var groups = expression.GetGroupNames().Where(group => !int.TryParse(group, out _)).ToArray();
            Require(
                groups.Length > 0 && groups.All(group => Fields.Contains(group, StringComparer.Ordinal)),
                $"{key}.pattern: named item-field groups required"
            );
            CheckRegex(mapping.Truncated, $"{key}.truncated");
        }
    }

    private static Regex? CheckRegex(string pattern, string key)
    {
        if (pattern.Length == 0)
        {
            return null;
        }

        try
        {
            return new Regex(
                pattern.Replace("(?P<", "(?<", StringComparison.Ordinal),
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1)
            );
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"{key}: invalid regular expression", exception);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
