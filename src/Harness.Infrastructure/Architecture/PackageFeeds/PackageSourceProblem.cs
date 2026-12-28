using System.Security;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// Why a package source could not be read and how to fix it (TASK-0292), the one wording harness doctor, harness ui
/// and package_api show. Kind is tls (its certificate or the handshake was refused), unreachable, unauthorized,
/// invalid (it does not speak the ecosystem's protocol) or mapping (no source failed: NuGet's package source mapping
/// gives packages none, TASK-0316). No text holds a credential: a URL is shown without its user,
/// its query and a token in its path.
/// </summary>
public sealed record PackageSourceProblem(string Source, string Location, string Kind, string Detail)
{
    /// <summary>The source's name and URL as it is shown: feed (https://…), or https://… (registry) for npm.</summary>
    public required string Label { get; init; }

    /// <summary>What to do about it.</summary>
    public required string Fix { get; init; }

    private const string MappingKind = "mapping";

    /// <summary>Whether this is about package source mapping rather than a source that could not be read.</summary>
    public bool IsMapping => Kind is MappingKind;

    /// <summary>The kind with its detail: "unreachable, feed.test:443 refused the connection".</summary>
    public string Reason => IsMapping ? Detail : ReasonOf(Kind, Detail);

    /// <summary>The source with the reason, in one line.</summary>
    public string Text => Label + ": " + Reason;

    /// <summary>The source, the reason and the fix, in one line (package_api's errors).</summary>
    public string Explanation => Text + ". Fix: " + Fix;

    internal static string ReasonOf(string kind, string detail) =>
        (kind is "tls" ? "TLS failed" : kind) + ", " + detail;

    /// <summary>A NuGet source's failed request.</summary>
    internal static PackageSourceProblem NuGet(
        NuGetSource source,
        NuGetCredential? credential,
        PackageSourceException error
    )
    {
        var name = Shown(source.Key);
        var location = Shown(source.Location);
        var disable = "dotnet nuget disable source " + Quote(name);
        return new(name, location, error.Kind, error.Message)
        {
            Label = $"{name} ({location})",
            Fix = error.Kind switch
            {
                "unauthorized" => $"give '{name}' credentials in packageSourceCredentials of nuget.config or "
                    + "the user-level NuGet.Config (Username and ClearTextPassword, which may name an environment "
                    + "variable such as %FEED_TOKEN%): dotnet nuget update source "
                    + Quote(name)
                    + " --username <user> --password <token> --store-password-in-clear-text"
                    + (
                        credential is { Problem.Length: > 0 }
                            ? " (its credentials now: " + credential.Problem + ")"
                            : ""
                    ),
                "invalid" => $"point '{name}' at the feed's NuGet V3 service index (…/v3/index.json); "
                    + "V2 feeds are not read",
                "tls" when error.Fix.Length > 0 => error.Fix,
                _ => (error.Fix.Length > 0 ? error.Fix : $"check the URL of '{name}' and the network or proxy")
                    + (source.File.Length > 0 ? $"; '{name}' is set in {source.File}" : "")
                    + "; to stop reading it: "
                    + disable,
            },
        };
    }

    /// <summary>
    /// The packages of <paramref name="ids"/> that package source mapping leaves without a source (dotnet restore fails
    /// for them with NU1100), in one problem; null when there are none, or no source is enabled at all. Without any id,
    /// it is a problem when the mapping names no enabled source.
    /// </summary>
    internal static PackageSourceProblem? Unmapped(NuGetSettings settings, IEnumerable<string> ids)
    {
        var enabled = settings.Sources.Where(source => source.Enabled).ToArray();
        if (settings.Mapping.Count is 0 || enabled.Length is 0)
        {
            return null;
        }

        var packages = ids.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var lost = packages.Where(id => settings.SourcesFor(id).Count is 0).ToArray();
        var everything = packages.Length is 0 && !enabled.Any(source => settings.Mapping.ContainsKey(source.Key));
        if (lost.Length is 0 && !everything)
        {
            return null;
        }

        var absent = (everything ? settings.Mapping.Keys : lost.SelectMany(id => settings.MappedKeys(id)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(key =>
                (
                    Key: Shown(key),
                    Disabled: settings.Sources.Any(source => source.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                )
            )
            .ToArray();
        var label = lost.Length switch
        {
            0 => "No package has a source",
            1 => "1 package has no source",
            _ => $"{lost.Length} packages have no source",
        };
        var files = string.Join(", ", settings.MappingFiles);
        var reason =
            $"package source mapping in {files} gives {Named(lost)} no source"
            + (
                absent.Length is 0
                    ? "; no pattern there matches"
                    : "; it names "
                        + string.Join(
                            ", ",
                            absent.Select(one => one.Key + (one.Disabled ? " (disabled)" : " (not a source here)"))
                        )
            );
        return new(label, MappingKind + ": " + files, MappingKind, reason)
        {
            Label = label,
            Fix =
                MappingFix(settings, enabled)
                + string.Concat(
                    absent
                        .Where(one => one.Disabled)
                        .Select(one => $"; or enable it: dotnet nuget enable source {Quote(one.Key)}")
                ),
        };
    }

    /// <summary>The first three ids, and how many more there are.</summary>
    private static string Named(string[] ids) =>
        ids.Length switch
        {
            0 => "any package",
            <= 3 => string.Join(", ", ids),
            _ => $"{string.Join(", ", ids.Take(3))} and {ids.Length - 3} more",
        };

    /// <summary>
    /// Map the packages to a source where the repository's own nuget.config has the mapping; else clear the mapping
    /// another file brings, or map them there.
    /// </summary>
    private static string MappingFix(NuGetSettings settings, NuGetSource[] enabled)
    {
        var keys = string.Join(", ", enabled.Select(source => Shown(source.Key)));
        var first = enabled.FirstOrDefault(PackageMetadata.Http) ?? enabled[0];
        var key = SecurityElement.Escape(Shown(first.Key));
        var entry = $"<packageSource key=\"{key}\"><package pattern=\"*\" /></packageSource>";
        var own = settings.Files.FirstOrDefault(file =>
            string.Equals(Path.GetDirectoryName(file), settings.Folder, StringComparison.OrdinalIgnoreCase)
        );
        return own is not null && settings.MappingFiles.Contains(own)
            ? $"in {own}, map the packages to one of the sources ({keys}), for example inside <packageSourceMapping>: "
                + entry
            : "add <packageSourceMapping><clear /></packageSourceMapping> to "
                + (own ?? "a nuget.config in " + settings.Folder)
                + $", or map the packages to one of the sources ({keys}) there: <packageSourceMapping>{entry}"
                + "</packageSourceMapping>";
    }

    /// <summary>An npm registry's failed request.</summary>
    internal static PackageSourceProblem Npm(
        NpmRegistryEntry registry,
        NpmSettings settings,
        PackageSourceException error
    )
    {
        var url = Shown(registry.Location);
        return new(registry.Key, url, error.Kind, error.Message)
        {
            Label = $"{url} ({registry.Key})",
            Fix = error.Kind switch
            {
                "unauthorized" => Credential(registry, settings, url),
                "invalid" => $"point {registry.Key} ({registry.Origin}) at an npm registry",
                "tls" when error.Fix.Length > 0 => error.Fix,
                _ => (error.Fix.Length > 0 ? error.Fix : "check the network or proxy")
                    + (
                        registry.Origin is "default"
                            ? $"; {url} is npm's default registry"
                            : $"; {registry.Key} is set in {registry.Origin}"
                    ),
            },
        };
    }

    /// <summary>pub.dev's failed request; it needs no login and no setting names it.</summary>
    internal static PackageSourceProblem Pub(string location, PackageSourceException error) =>
        new("pub", location, error.Kind, error.Message)
        {
            Label = location + " (pub)",
            Fix =
                error.Fix.Length > 0
                    ? error.Fix
                    : "try again later, and check that no proxy or captive portal answers in place of " + location,
        };

    private static string Credential(NpmRegistryEntry registry, NpmSettings settings, string url)
    {
        var prefix = Uri.TryCreate(registry.Location, UriKind.Absolute, out var uri)
            ? Shown(NpmSettings.NerfDart(uri))
            : url;
        var now = (uri is null ? null : settings.CredentialFor(uri)) switch
        {
            { Problem.Length: > 0 } credential => " (its credential now: " + credential.Problem + ")",
            { } credential => " (its " + credential.Kind + " credential from " + credential.Origin + " was refused)",
            _ => "",
        };
        return $"give {url} a credential: add '{prefix}:_authToken=${{NPM_TOKEN}}' to the project's "
            + ".npmrc and set NPM_TOKEN, or run npm login --registry="
            + url
            + " (which stores it in the user's .npmrc)"
            + now;
    }

    /// <summary>
    /// A URL to show: without its user, query and fragment, and with the token of a pre-authenticated feed's path
    /// (…/auth/{token}/…, as MyGet writes it) left out. Any other text (a source's name) is returned as it is.
    /// </summary>
    internal static string Shown(string location)
    {
        ArgumentNullException.ThrowIfNull(location);
        var shown =
            Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                ? NpmSettings.Display(location)
                : location;
        var parts = shown.Split('/');
        for (var i = 1; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("auth", StringComparison.OrdinalIgnoreCase) && parts[i + 1].Length > 0)
            {
                parts[i + 1] = "…";
            }
        }

        return string.Join('/', parts);
    }

    private static string Quote(string key) => key.Contains(' ', StringComparison.Ordinal) ? "\"" + key + "\"" : key;
}

/// <summary>A source request that failed in a way that says something about the source.</summary>
public sealed class PackageSourceException : Exception
{
    public PackageSourceException() { }

    public PackageSourceException(string message)
        : base(message) { }

    public PackageSourceException(string message, Exception innerException)
        : base(message, innerException) { }

    public PackageSourceException(string kind, string message, string fix = "", Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        Fix = fix;
    }

    /// <summary>The failure with the source it happened on.</summary>
    internal PackageSourceException(PackageSourceProblem problem, PackageSourceException error)
        : this(error.Kind, error.Message, error.Fix, error)
    {
        Problem = problem;
        TimedOut = error.TimedOut;
    }

    /// <summary>tls, unreachable, unauthorized or invalid.</summary>
    public string Kind { get; } = "unreachable";

    /// <summary>Whether the source gave no connection or answer in time.</summary>
    public bool TimedOut { get; init; }

    /// <summary>What to do about a failed connection, whichever source it was for; empty when the source decides it.</summary>
    public string Fix { get; } = "";

    /// <summary>The failure as shown, once the source it happened on is known.</summary>
    public PackageSourceProblem? Problem { get; }

    /// <summary>What to show of it: the source, reason and fix when known, else the reason.</summary>
    public string Explanation => Problem?.Explanation ?? PackageSourceProblem.ReasonOf(Kind, Message);

    /// <summary>Runs a read of one source, naming the source in its failure.</summary>
    internal static async Task<T> NamingAsync<T>(
        Func<Task<T>> read,
        Func<PackageSourceException, PackageSourceProblem> problem
    )
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (PackageSourceException error) when (error.Problem is null)
        {
            throw new PackageSourceException(problem(error), error);
        }
    }
}
