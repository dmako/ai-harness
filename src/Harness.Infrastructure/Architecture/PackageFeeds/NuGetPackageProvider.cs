using System.Globalization;
using System.Text;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>Where the built-in NuGet provider reads from: the machine's settings it shares with package checks.</summary>
/// <param name="GlobalConfigurationPath">The machine's config.toml: the NuGet cache is beside it.</param>
/// <param name="UserNuGetFile">The user-level NuGet.Config: null for this system's, empty for none.</param>
/// <param name="Enabled">False when [architecture.packages] enabled = false: no package source is read.</param>
/// <param name="Offline">True with HARNESS_NUGET_OFFLINE: the cache alone.</param>
/// <param name="GlobalPackages">The global packages folder whose restored copies are read; empty for none.</param>
public sealed record NuGetProviderOptions(
    string GlobalConfigurationPath,
    string? UserNuGetFile = null,
    bool Enabled = true,
    bool Offline = false,
    string GlobalPackages = "",
    HttpClient? Http = null
);

/// <summary>
/// The built-in NuGet provider (TASK-0268; provider type builtin, registered as 'nuget'): package_api's search, info,
/// types and type_definition answered by harness itself over NuGet V3, with no process to start. Sources, &lt;clear/&gt;,
/// disabled sources, package source mapping and credentials come from the repository's nuget.config chain and the
/// user-level file (<see cref="NuGetSettings"/>), read again for each call; answers and downloads go through the NuGet
/// cache package checks use. A package's API is read from its assemblies' metadata (<see cref="AssemblyApi"/>), never
/// loaded, from the lib/ (else ref/) folder of the target framework that best fits the repository's projects. Its
/// skills (TASK-0270) are the agent skills a package ships (<see cref="PackageSkills"/>), at the version the repository
/// references unless one is asked for.
/// </summary>
public sealed class NuGetPackageProvider(string name, string root, NuGetProviderOptions options) : IProvider
{
    /// <summary>The most characters of a description a search result or info shows.</summary>
    private const int DescriptionLength = 300;

    public string Name => name;

    public IReadOnlyList<CapabilityInfo> Capabilities() =>
        [
            .. PackageTools.Offered.Select(capability => new CapabilityInfo(
                capability,
                Name,
                "low",
                "medium",
                "live",
                "package"
            )),
        ];

    public ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return ValueTask.FromResult(
                new ProviderHealth(
                    "unavailable",
                    "built-in: package lookups are off ([architecture.packages] enabled = false)",
                    "set [architecture.packages] enabled = true, or [providers.nuget] enabled = false to stop offering it"
                )
            );
        }

        var settings = NuGetSettings.Load(root, options.UserNuGetFile);
        var sources = settings.Sources.Where(source => source.Enabled).Select(source => source.Key).ToArray();
        var detail =
            "built-in: NuGet V3 from "
            + (sources.Length > 0 ? string.Join(", ", sources) : "no enabled source")
            + (settings.Mapping.Count > 0 ? ", with package source mapping" : "")
            + (options.Offline ? "; HARNESS_NUGET_OFFLINE: the cache only" : "");
        return ValueTask.FromResult(
            settings.Errors.Count > 0
                ? new ProviderHealth(
                    "degraded",
                    detail + "; unreadable: " + settings.Errors[0],
                    "fix that nuget.config"
                )
                : new ProviderHealth("ready", detail)
        );
    }

    public async Task<ProviderResult> ExecuteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PackageTools.Offered.Contains(request.Capability, StringComparer.Ordinal))
        {
            throw new UnsupportedCapabilityException();
        }

        if (!options.Enabled)
        {
            return Failed(request.Capability, "package lookups are off ([architecture.packages] enabled = false)");
        }

        var catalog = new NuGetCatalog(
            PackageMetadata.For(options.GlobalConfigurationPath, options.Http ?? NuGetFeed.Downloads),
            NuGetSettings.Load(root, options.UserNuGetFile),
            options.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
            options.GlobalPackages
        );
        try
        {
            return Sized(
                request.Capability switch
                {
                    Core.Providers.Capabilities.PackageSearch => await SearchAsync(catalog, request, cancellationToken)
                        .ConfigureAwait(false),
                    Core.Providers.Capabilities.PackageInfo => await InfoAsync(catalog, request, cancellationToken)
                        .ConfigureAwait(false),
                    Core.Providers.Capabilities.PackageTypes => await TypesAsync(catalog, request, cancellationToken)
                        .ConfigureAwait(false),
                    Core.Providers.Capabilities.PackageSkills => await SkillsAsync(catalog, request, cancellationToken)
                        .ConfigureAwait(false),
                    _ => await DefinitionAsync(catalog, request, cancellationToken).ConfigureAwait(false),
                }
            );
        }
        catch (Exception error) when (error is PackageNotFoundException or PackageSourceException)
        {
            return Failed(
                request.Capability,
                error is PackageSourceException source ? source.Kind + ": " + source.Message : error.Message
            );
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// The answer with its size, the UTF-8 bytes of its text and items, which the provider statistics show as an MCP
    /// provider's response size (TASK-0276).
    /// </summary>
    private static ProviderResult Sized(ProviderResult result) =>
        result with
        {
            Bytes =
                Size(result.Text)
                + result.Items.Sum(item =>
                    Size(item.Name) + Size(item.QualifiedName) + Size(item.Label) + Size(item.Snippet) + Size(item.Path)
                ),
        };

    private static int Size(string? text) => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

    private ProviderResult Failed(string capability, string message) =>
        new()
        {
            Provider = Name,
            Capability = capability,
            Error = new ProviderException(Name, message, Tool(capability)),
        };

    private static string Tool(string capability) =>
        capability switch
        {
            Core.Providers.Capabilities.PackageSearch => "search",
            Core.Providers.Capabilities.PackageInfo => "registration",
            Core.Providers.Capabilities.PackageSkills => "skills",
            _ => "metadata",
        };

    private async Task<ProviderResult> SearchAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var limit = request.Limit > 0 ? request.Limit : 20;
        var (hits, problems) = await catalog.SearchAsync(request.Query, limit + 1, token).ConfigureAwait(false);
        if (hits.Count is 0 && problems.Count > 0)
        {
            return Failed(request.Capability, string.Join("; ", problems));
        }

        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Items =
            [
                .. hits.Take(limit)
                    .Select(hit => new ProviderItem
                    {
                        Kind = "package",
                        Name = hit.Id,
                        Label = hit.Version,
                        Snippet = Shorten(hit.Description),
                        Score = hit.Downloads,
                        Provider = Name,
                        Tool = "search",
                        Path = hit.Source,
                    }),
            ],
            Truncated = hits.Count > limit,
        };
    }

    private async Task<ProviderResult> InfoAsync(NuGetCatalog catalog, ProviderRequest request, CancellationToken token)
    {
        var found = await catalog.FindAsync(request.Package, request.Version, token).ConfigureAwait(false);
        var details = await catalog.DetailsAsync(request.Package, found, token).ConfigureAwait(false);
        var status = await catalog.StatusAsync(request.Package, found.Version, token).ConfigureAwait(false);
        var text = new StringBuilder();
        var id = details?.Id is { Length: > 0 } named ? named : request.Package;
        text.Append(id).Append(' ').Append(found.Version).Append(" (source: ").Append(found.Source.Key);
        if (status?.Latest is { } latest)
        {
            text.Append("; newer stable: ").Append(latest);
        }

        text.Append(")\n");
        if (details is not null)
        {
            Line(text, "Description", Shorten(details.Description, 1000));
            Line(text, "Authors", details.Authors);
            Line(text, "License", details.License);
            Line(text, "Project", details.ProjectUrl);
            Line(text, "Published", details.Published.Length > 0 ? PackageDocuments.Day(details.Published) : "");
            if (!details.Listed)
            {
                text.Append("Listed: no (unlisted)\n");
            }

            if (details.Deprecation is { } deprecation)
            {
                text.Append("Deprecated: ")
                    .Append(string.Join(", ", deprecation.Reasons))
                    .Append(deprecation.Message.Length > 0 ? ": " + deprecation.Message : "")
                    .Append(deprecation.Alternate.Length > 0 ? "; use " + deprecation.Alternate + " instead" : "")
                    .Append('\n');
            }
        }
        else
        {
            text.Append("(the source offers no metadata for this version)\n");
        }

        var vulnerabilities = status?.Vulnerabilities ?? [];
        text.Append("Vulnerabilities:").Append(vulnerabilities.Count is 0 ? " none known" : "").Append('\n');
        foreach (var vulnerability in vulnerabilities)
        {
            text.Append("  - ")
                .Append(vulnerability.Severity)
                .Append(' ')
                .Append(vulnerability.Link)
                .Append(" (affects ")
                .Append(vulnerability.Versions)
                .Append(vulnerability.Fixed is { } fixedIn ? "; fixed in " + fixedIn : "")
                .Append(")\n");
        }

        if (details is not null)
        {
            text.Append("Dependencies:").Append(details.Dependencies.Count is 0 ? " none" : "").Append('\n');
            foreach (var group in details.Dependencies)
            {
                text.Append("  ")
                    .Append(group.Framework.Length > 0 ? group.Framework : "any framework")
                    .Append(": ")
                    .Append(
                        group.Dependencies.Count is 0
                            ? "none"
                            : string.Join(", ", group.Dependencies.Select(d => (d.Id + " " + d.Range).Trim()))
                    )
                    .Append('\n');
            }
        }

        var versions = found.Versions;
        text.Append("Versions (")
            .Append(versions.Count.ToString(CultureInfo.InvariantCulture))
            .Append(versions.Count > 30 ? ", the newest 30" : "")
            .Append("): ")
            .Append(string.Join(", ", versions.Skip(Math.Max(0, versions.Count - 30))))
            .Append('\n');
        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Text = text.ToString(),
        };
    }

    private async Task<ProviderResult> TypesAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var (found, folder, assemblies) = await AssembliesAsync(catalog, request, token).ConfigureAwait(false);
        try
        {
            var limit = request.Limit > 0 ? request.Limit : 50;
            var types = assemblies
                .SelectMany(assembly => assembly.Types())
                .Where(type =>
                    request.Query.Length is 0
                    || type.QualifiedName.Contains(request.Query, StringComparison.OrdinalIgnoreCase)
                )
                .ToArray();
            return new()
            {
                Provider = Name,
                Capability = request.Capability,
                Items =
                [
                    .. types
                        .Take(limit)
                        .Select(type => new ProviderItem
                        {
                            Kind = "type",
                            Name = type.Name,
                            QualifiedName = type.QualifiedName,
                            Label = type.Kind,
                            Snippet = type.Summary.Length > 0 ? Shorten(type.Summary) : null,
                            Path = folder + "/" + type.Assembly,
                            Provider = Name,
                            Tool = "metadata",
                        }),
                ],
                Truncated = types.Length > limit,
                Text = types.Length is 0 ? NoType(request, found, folder) : "",
            };
        }
        finally
        {
            foreach (var assembly in assemblies)
            {
                assembly.Dispose();
            }
        }
    }

    private async Task<ProviderResult> DefinitionAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var (found, folder, assemblies) = await AssembliesAsync(catalog, request, token).ConfigureAwait(false);
        try
        {
            var wanted = request.Type.Trim();
            var all = assemblies
                .SelectMany(assembly => assembly.Types().Select(type => (Assembly: assembly, Type: type)))
                .ToArray();
            var matches = all.Where(pair => Matches(pair.Type, wanted)).ToArray();
            if (matches.Length is 0)
            {
                var plain = Plain(wanted);
                var similar = all.Select(pair => pair.Type.QualifiedName)
                    .Where(name =>
                        name.Contains(
                            plain[(plain.LastIndexOf('.', StringComparison.Ordinal) + 1)..],
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    .Take(5)
                    .ToArray();
                return Failed(
                    request.Capability,
                    $"type {wanted} not found in {request.Package} {found.Version} ({folder})"
                        + (similar.Length > 0 ? "; similar: " + string.Join(", ", similar) : "")
                );
            }

            var text = new StringBuilder()
                .Append("// ")
                .Append(request.Package)
                .Append(' ')
                .Append(found.Version)
                .Append(", ")
                .Append(folder)
                .Append('\n');
            foreach (var (assembly, type) in matches.Take(3))
            {
                text.Append(assembly.Definition(type)).Append('\n');
            }

            if (matches.Length > 3)
            {
                text.Append("// and ").Append(matches.Length - 3).Append(" more types of that name\n");
            }

            return new()
            {
                Provider = Name,
                Capability = request.Capability,
                Text = text.ToString(),
            };
        }
        finally
        {
            foreach (var assembly in assemblies)
            {
                assembly.Dispose();
            }
        }
    }

    /// <summary>
    /// package.skills: without a package, the skills of every package the repository references directly (read from
    /// restored or cached copies only, never downloaded in bulk); with one, its skills at the version asked for, else
    /// the one the repository references, else the newest stable; with a skill name (Query), that skill's SKILL.md, or
    /// a file of its folder (Path), as untrusted text.
    /// </summary>
    private async Task<ProviderResult> SkillsAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        CancellationToken token
    )
    {
        if (request.Package.Length is 0)
        {
            return await ProjectSkillsAsync(catalog, request, PackageReferences.Direct(root), token)
                .ConfigureAwait(false);
        }

        var version =
            request.Version.Length > 0
                ? request.Version
                : PackageReferences.VersionOf(PackageReferences.Direct(root), request.Package);
        var (files, resolved) = await SkillFilesAsync(catalog, request.Package, version, token).ConfigureAwait(false);
        var skills = PackageSkills.Find(files);
        if (request.Query.Length is 0)
        {
            return new()
            {
                Provider = Name,
                Capability = request.Capability,
                Items = [.. skills.Select(skill => SkillItem(request.Package, resolved, skill))],
                Text = skills.Count is 0
                    ? $"{request.Package} {resolved} ships no agent skill (no skills/<name>/SKILL.md)"
                    : "",
            };
        }

        if (PackageSkills.Named(skills, request.Query) is not { } chosen)
        {
            return Failed(
                request.Capability,
                $"{request.Package} {resolved} has no skill named {request.Query}"
                    + (
                        skills.Count > 0
                            ? "; its skills: " + string.Join(", ", skills.Select(skill => skill.Name))
                            : "; it ships none"
                    )
            );
        }

        var path = request.Path.Length is 0 ? chosen.Path : PackageSkills.Within(chosen, request.Path);
        if (path is null || !files.Has(path))
        {
            var available = files
                .Paths.Where(file => file.StartsWith(chosen.Folder + "/", StringComparison.OrdinalIgnoreCase))
                .Select(file => file[(chosen.Folder.Length + 1)..])
                .Order(StringComparer.OrdinalIgnoreCase);
            return Failed(
                request.Capability,
                $"skill {chosen.Name} of {request.Package} {resolved} has no file {request.Path} in its folder"
                    + $" {chosen.Folder}; its files: {string.Join(", ", available)}"
            );
        }

        if (PackageSkills.TextOf(files.Read(path)) is not { } text)
        {
            return Failed(request.Capability, $"{path} of {request.Package} {resolved} is not a text file");
        }

        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Text =
                (chosen.Problem.Length > 0 ? $"malformed SKILL.md header: {chosen.Problem}\n" : "")
                + PackageSkills.Wrap(request.Package, resolved, path, text),
        };
    }

    /// <summary>
    /// The skills of the repository's directly referenced packages, from their restored or cached copies; a package
    /// that is neither, or whose version the projects do not give, is named in the text instead.
    /// </summary>
    private async Task<ProviderResult> ProjectSkillsAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        IReadOnlyList<PackageReferenceInUse> references,
        CancellationToken token
    )
    {
        List<ProviderItem> items = [];
        List<string> unknown = [];
        List<string> missing = [];
        foreach (var reference in references)
        {
            if (reference.Version.Length is 0)
            {
                unknown.Add($"{reference.Id} ({(reference.Declared.Length > 0 ? reference.Declared : "no version")})");
                continue;
            }

            if (
                await catalog.LocalFilesAsync(reference.Id, reference.Version, token).ConfigureAwait(false)
                is not { } files
            )
            {
                missing.Add(reference.Id + " " + reference.Version);
                continue;
            }

            items.AddRange(
                PackageSkills.Find(files).Select(skill => SkillItem(reference.Id, reference.Version, skill))
            );
        }

        var text = new StringBuilder()
            .Append(references.Count)
            .Append(" directly referenced packages, ")
            .Append(items.Select(item => item.QualifiedName).Distinct(StringComparer.OrdinalIgnoreCase).Count())
            .Append(" with agent skills");
        if (missing.Count > 0)
        {
            text.Append("; not restored or cached, so not read (restore the repository, or ask for one by package): ")
                .Append(string.Join(", ", missing));
        }

        if (unknown.Count > 0)
        {
            text.Append("; version not known statically: ").Append(string.Join(", ", unknown));
        }

        var limit = request.Limit > 0 ? request.Limit : 50;
        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Items = [.. items.Take(limit)],
            Truncated = items.Count > limit,
            Text = text.ToString(),
        };
    }

    /// <summary>
    /// A version's files for its skills: the restored or cached copy when the version is known, else (or when neither
    /// has it) through the sources, which also picks the newest stable version when none is given.
    /// </summary>
    private static async Task<(PackageFiles Files, string Version)> SkillFilesAsync(
        NuGetCatalog catalog,
        string package,
        string version,
        CancellationToken token
    )
    {
        if (
            version.Length > 0
            && await catalog.LocalFilesAsync(package, version, token).ConfigureAwait(false) is { } local
        )
        {
            return (local, version);
        }

        var found = await catalog.FindAsync(package, version, token).ConfigureAwait(false);
        return (await catalog.FilesAsync(package, found, token).ConfigureAwait(false), found.Version);
    }

    /// <summary>A skill as a result: its name, the package and version, its path and description (or problem).</summary>
    private ProviderItem SkillItem(string package, string version, PackageSkill skill) =>
        new()
        {
            Kind = "skill",
            Name = skill.Name,
            QualifiedName = package,
            Label = package + " " + version,
            Snippet =
                skill.Problem.Length > 0
                    ? "malformed SKILL.md header: " + skill.Problem
                    : Shorten(skill.Description, 1000),
            Path = skill.Path,
            Provider = Name,
            Tool = "skills",
        };

    private static string NoType(ProviderRequest request, PackageVersionFound found, string folder) =>
        $"{request.Package} {found.Version} ({folder}) has no public type"
        + (request.Query.Length > 0 ? $" matching '{request.Query}'" : "");

    /// <summary>
    /// The assemblies of the package version's framework folder that fits the repository best (lib/, else ref/),
    /// each with its XML documentation when the package has it.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Each assembly passes to the returned list, which the callers dispose."
    )]
    private async Task<(PackageVersionFound Found, string Folder, List<AssemblyApi> Assemblies)> AssembliesAsync(
        NuGetCatalog catalog,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var found = await catalog.FindAsync(request.Package, request.Version, token).ConfigureAwait(false);
        var files = await catalog.FilesAsync(request.Package, found, token).ConfigureAwait(false);
        string? chosen = null;
        foreach (var kind in new[] { "lib", "ref" })
        {
            var folders = files
                .Paths.Where(path =>
                    path.StartsWith(kind + "/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && path.Count(c => c is '/') is 2
                )
                .Select(path => path.Split('/')[1])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (PackageFrameworks.Choose(folders, PackageFrameworks.OfRepository(root)) is { } folder)
            {
                chosen = kind + "/" + folder;
                break;
            }
        }

        if (chosen is null)
        {
            throw new PackageNotFoundException(
                $"{request.Package} {found.Version} has no assemblies under lib/ or ref/ (a tool, analyzer or meta package)"
            );
        }

        List<AssemblyApi> assemblies = [];
        foreach (
            var path in files
                .Paths.Where(path =>
                    path.StartsWith(chosen + "/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && path.Count(c => c is '/') is 2
                )
                .Order(StringComparer.OrdinalIgnoreCase)
        )
        {
            var xml = path[..^4] + ".xml";
            var documentation = files.Has(xml) ? Encoding.UTF8.GetString(files.Read(xml)) : null;
            var api = AssemblyApi.Read(
                path[(path.LastIndexOf('/', StringComparison.Ordinal) + 1)..],
                files.Read(path),
                documentation
            );
            if (api is not null)
            {
                assemblies.Add(api);
            }
        }

        return (found, chosen, assemblies);
    }

    /// <summary>
    /// Whether a type is the one asked for: by qualified or short name, with or without generic parameters
    /// (List, List&lt;T&gt;, List`1), ignoring case.
    /// </summary>
    private static bool Matches(PublicType type, string wanted)
    {
        var plain = Plain(wanted);
        return type.QualifiedName.Equals(wanted, StringComparison.OrdinalIgnoreCase)
            || type.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)
            || Plain(type.QualifiedName).Equals(plain, StringComparison.OrdinalIgnoreCase)
            || Plain(type.Name).Equals(plain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A type name without generic parameters or arity.</summary>
    private static string Plain(string name)
    {
        var cut = name.IndexOfAny(['<', '`']);
        return cut > 0 ? name[..cut] : name;
    }

    private static void Line(StringBuilder text, string label, string value)
    {
        if (value.Length > 0)
        {
            text.Append(label).Append(": ").Append(value).Append('\n');
        }
    }

    private static string Shorten(string text, int length = DescriptionLength)
    {
        var line = string.Join(' ', text.Split((char[])['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return line.Length > length ? line[..(length - 1)].TrimEnd() + "…" : line;
    }
}
