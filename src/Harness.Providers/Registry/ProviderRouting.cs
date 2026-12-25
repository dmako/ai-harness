using Harness.Core.Providers;

namespace Harness.Providers.Registry;

/// <summary>Adapter-neutral registration settings; Cli translates loaded configuration at composition time.</summary>
public sealed record ProviderRegistration(
    string Name,
    string Type,
    Func<IProvider> Create,
    bool Enabled = true,
    bool Context = true,
    IReadOnlyList<string>? Languages = null,
    IReadOnlyList<string>? Only = null,
    TimeSpan Timeout = default
);

public static class ProviderRouting
{
    public static ProviderRegistry Build(
        IEnumerable<ProviderRegistration> registrations,
        string root,
        bool light = false,
        IReadOnlyList<string>? detectedLanguages = null
    )
    {
        var entries = registrations.ToArray();
        var timeout = entries.Aggregate(
            TimeSpan.FromSeconds(30),
            (current, entry) =>
                entry.Timeout + TimeSpan.FromSeconds(1) > current ? entry.Timeout + TimeSpan.FromSeconds(1) : current
        );
        var registry = new ProviderRegistry(timeout);
        registry.SetPathFilter(new NestedWorktreeFilter(root).Skip);
        var languages = detectedLanguages ?? DetectLanguages(root);
        foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.Ordinal))
        {
            if (!entry.Enabled || light && !entry.Context || entry.Type is not ("mcp" or "harness" or "builtin"))
            {
                continue;
            }
            registry.Register(Route(entry.Create(), entry.Languages ?? [], entry.Only ?? [], languages));
            if (!entry.Context)
            {
                registry.ExcludeFromContext(entry.Name);
            }
        }
        return registry;
    }

    public static string Inactive(IReadOnlyList<string> allowed, IReadOnlyList<string> detected)
    {
        var project = detected.Count is 0 ? "no recognized language" : string.Join(", ", detected);
        return allowed.Count is 0 || allowed.Any(language => detected.Contains(language, StringComparer.Ordinal))
            ? ""
            : $"not used here: serves {string.Join(", ", allowed)}; project: {project}";
    }

    public static IProvider Route(
        IProvider provider,
        IReadOnlyList<string> languages,
        IReadOnlyList<string> only,
        IReadOnlyList<string> detected
    )
    {
        var inactive = Inactive(languages, detected);
        return (inactive.Length, only.Count, provider) switch
        {
            (0, 0, _) => provider,
            (_, _, IProviderRefresher refresher) => new RoutedRefresher(refresher, only.ToArray(), inactive),
            _ => new Routed(provider, only.ToArray(), inactive),
        };
    }

    private static readonly string[] JavaMarkers = ["pom.xml", "build.gradle", "build.gradle.kts"];

    /// <summary>The marker files of each language a project is detected to have.</summary>
    private static readonly (string Language, string[] Patterns)[] Markers =
    [
        ("csharp", ["*.sln", "*.slnx", "*.csproj"]),
        ("typescript", ["tsconfig.json", "package.json"]),
        ("go", ["go.mod"]),
        ("python", ["pyproject.toml", "requirements.txt", "setup.py"]),
        ("java", JavaMarkers),
        ("dart", ["pubspec.yaml"]),
    ];

    /// <summary>How deep below the root a package.json or tsconfig.json still marks TypeScript/JavaScript.</summary>
    private const int NestedDepth = 3;

    /// <summary>The most folders the nested look reads, so a huge tree costs little at start.</summary>
    private const int NestedFolders = 1_000;

    /// <summary>Folders the nested look skips: dependencies, build output, version control and tool state.</summary>
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        "bin",
        "obj",
        "dist",
        "build",
        "out",
        "target",
        "vendor",
        "packages",
        "bower_components",
    };

    /// <summary>
    /// The languages a project has, from marker files in its root and direct subfolders (a folder named like a marker
    /// counts). The Gradle or Maven build in the android folder of a Flutter app is part of that app, not Java. A front
    /// end nested deeper, like src/App/ClientApp/package.json, still marks TypeScript/JavaScript
    /// (TASK-0289): when the first two levels have no marker of it, folders down to <see cref="NestedDepth"/> levels
    /// are looked through, breadth first and stopping at the first, skipping hidden, dependency and build folders,
    /// and at most <see cref="NestedFolders"/> of them.
    /// </summary>
    public static IReadOnlyList<string> DetectLanguages(string root)
    {
        List<string> names = [];
        List<DirectoryInfo> directories = [];
        try
        {
            Read(new DirectoryInfo(root), names, directories, throwing: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        // only the root's subfolders are read, so only a root pubspec.yaml can have an android folder to leave out
        var flutter = names.Contains("pubspec.yaml", StringComparer.Ordinal);
        List<DirectoryInfo> second = [];
        foreach (var directory in directories)
        {
            // the nested look goes on only below folders it would enter itself
            List<DirectoryInfo> below = [];
            List<string> entries = [];
            Read(directory, entries, below);
            var android = flutter && directory.Name is "android";
            names.AddRange(
                android ? entries.Where(name => !JavaMarkers.Contains(name, StringComparer.Ordinal)) : entries
            );
            if (Searched(directory))
            {
                second.AddRange(below);
            }
        }

        var found = Markers
            .Where(marker =>
                names.Any(name =>
                    marker.Patterns.Any(pattern =>
                        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false)
                    )
                )
            )
            .Select(marker => marker.Language)
            .ToList();
        if (!found.Contains("typescript", StringComparer.Ordinal) && Nested(second))
        {
            found.Add("typescript");
        }

        return found.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Adds a folder's entry names (files and folders) to <paramref name="names"/> and its subfolders to
    /// <paramref name="folders"/>, in one listing; a folder that cannot be read adds nothing unless
    /// <paramref name="throwing"/>.
    /// </summary>
    private static void Read(
        DirectoryInfo directory,
        List<string> names,
        List<DirectoryInfo> folders,
        bool throwing = false
    )
    {
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                names.Add(entry.Name);
                if (entry is DirectoryInfo folder)
                {
                    folders.Add(folder);
                }
            }
        }
        catch (Exception error) when (!throwing && error is IOException or UnauthorizedAccessException)
        { /* An unreadable folder marks nothing; the others still do. */
        }
    }

    /// <summary>
    /// Whether a package.json or tsconfig.json lies in <paramref name="level"/> (the folders two levels below the root)
    /// or below them, down to <see cref="NestedDepth"/> levels: each folder is listed once, breadth first.
    /// </summary>
    private static bool Nested(List<DirectoryInfo> level)
    {
        var read = 0;
        for (var depth = 2; depth <= NestedDepth && level.Count > 0; depth++)
        {
            List<DirectoryInfo> next = [];
            foreach (var folder in level.Where(Searched))
            {
                if (++read > NestedFolders)
                {
                    return false;
                }

                List<string> names = [];
                Read(folder, names, next);
                if (names.Any(name => name is "package.json" or "tsconfig.json"))
                {
                    return true;
                }
            }

            level = next;
        }

        return false;
    }

    /// <summary>Whether the nested look enters a folder: not hidden, not dependencies or build output.</summary>
    private static bool Searched(DirectoryInfo directory) =>
        directory.Name.Length > 0
        && directory.Name[0] is not ('.' or '_')
        && !Skipped.Contains(directory.Name)
        && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private class Routed(IProvider provider, string[] only, string inactive)
        : IVersionedProvider,
            IProviderDiscovery,
            IProviderWarmup,
            IProviderWake,
            IProviderCallSource,
            IComplexityProvider,
            IMutationProvider,
            ISharedProvider
    {
        public void SetCallObserver(Action<ProviderResult, ProviderRequest>? observer) =>
            (provider as IProviderCallSource)?.SetCallObserver(observer);

        public bool Wake() => inactive.Length is 0 && provider is IProviderWake wake && wake.Wake();

        public Task Waking => inactive.Length is 0 && provider is IProviderWake wake ? wake.Waking : Task.CompletedTask;

        public Task Started =>
            inactive.Length is 0 && provider is IProviderWake wake ? wake.Started : Task.CompletedTask;

        public string SharedKey => (provider as ISharedProvider)?.SharedKey ?? "";

        protected string InactiveReason => inactive;

        private IComplexityProvider? Measuring => inactive.Length is 0 ? provider as IComplexityProvider : null;

        public string ComplexitySource => Measuring?.ComplexitySource ?? "";

        public int ComplexityBatch => Measuring?.ComplexityBatch ?? 1;

        public Task<IReadOnlyList<Core.Architecture.MeasuredMember>?> ComplexityAsync(
            IReadOnlyList<string> files,
            CancellationToken cancellationToken = default
        ) =>
            Measuring?.ComplexityAsync(files, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<Core.Architecture.MeasuredMember>?>(null);

        private IMutationProvider? Mutating => inactive.Length is 0 ? provider as IMutationProvider : null;

        public string MutationsSource => Mutating?.MutationsSource ?? "";

        public int MutationsBatch => Mutating?.MutationsBatch ?? 1;

        public Task<IReadOnlyList<Core.Architecture.TypeMutations>?> MutationsAsync(
            IReadOnlyList<Core.Architecture.MutationTarget> types,
            CancellationToken cancellationToken = default
        ) =>
            Mutating?.MutationsAsync(types, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<Core.Architecture.TypeMutations>?>(null);

        public Task WarmAsync(CancellationToken cancellationToken = default) =>
            inactive.Length is 0 && provider is IProviderWarmup warmup
                ? warmup.WarmAsync(cancellationToken)
                : Task.CompletedTask;

        public Task DiscoverAsync(CancellationToken cancellationToken = default) =>
            inactive.Length is 0 && provider is IProviderDiscovery discovery
                ? discovery.DiscoverAsync(cancellationToken)
                : Task.CompletedTask;

        public string Name => provider.Name;
        public string ServerVersion => (provider as IVersionedProvider)?.ServerVersion ?? "";

        public IReadOnlyList<CapabilityInfo> Capabilities() =>
            inactive.Length > 0
                ? []
                : provider
                    .Capabilities()
                    .Where(info => only.Contains(info.Capability, StringComparer.Ordinal))
                    .ToArray();

        public ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default) =>
            inactive.Length > 0
                ? ValueTask.FromResult(new ProviderHealth("idle", inactive))
                : provider.HealthAsync(probe, cancellationToken);

        public Task<ProviderResult> ExecuteAsync(
            ProviderRequest request,
            CancellationToken cancellationToken = default
        ) =>
            inactive.Length > 0 || !only.Contains(request.Capability, StringComparer.Ordinal)
                ? Task.FromException<ProviderResult>(new UnsupportedCapabilityException())
                : provider.ExecuteAsync(request, cancellationToken);

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private sealed class RoutedRefresher(IProviderRefresher provider, string[] only, string inactive)
        : Routed(provider, only, inactive),
            IProviderRefresher
    {
        public Task<RefreshResult> RefreshAsync(
            RefreshRequest request,
            CancellationToken cancellationToken = default
        ) =>
            InactiveReason.Length > 0
                ? Task.FromResult(new RefreshResult(true, InactiveReason))
                : provider.RefreshAsync(request, cancellationToken);
    }
}
