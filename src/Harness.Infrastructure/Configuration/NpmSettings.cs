using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Configuration;

/// <summary>
/// A registry credential of an npm configuration, scoped to the URL prefix its key names ("//host[:port]/path/"):
/// a bearer token (_authToken), Basic authentication (_auth, or username with a base64 _password) and/or a client
/// certificate (certfile with keyfile). The secret is never part of its text; Problem says why it cannot be used
/// (an unset variable, a missing file), naming the key and the variable but never a value.
/// </summary>
public sealed class NpmCredential
{
    internal NpmCredential(string scope, string origin)
    {
        Scope = scope;
        Origin = origin;
    }

    /// <summary>The URL prefix without the scheme the credential is scoped to: //host[:port]/path/.</summary>
    public string Scope { get; }

    /// <summary>Where it was set: a file, or the environment.</summary>
    public string Origin { get; }

    /// <summary>token, basic or none (a certificate alone).</summary>
    public string Kind =>
        (Token.Length, Basic.Length) switch
        {
            (> 0, _) => "token",
            (_, > 0) => "basic",
            _ => "none",
        };

    /// <summary>Why it cannot be used, empty when it can.</summary>
    public string Problem { get; internal set; } = "";

    /// <summary>The client certificate's PEM file, empty for none.</summary>
    public string CertificateFile { get; internal set; } = "";

    /// <summary>The client certificate's private key PEM file, empty for none.</summary>
    public string KeyFile { get; internal set; } = "";

    internal string Token { get; set; } = "";

    /// <summary>The Basic authentication parameter: base64 of user:password.</summary>
    internal string Basic { get; set; } = "";

    public bool HasCertificate => CertificateFile.Length > 0 && KeyFile.Length > 0;

    public override string ToString() =>
        $"{Kind}{(HasCertificate ? " with a client certificate" : "")} for {Scope} (secret hidden)";
}

/// <summary>A registry the configuration names: the key that set it (registry, @scope:registry) and its URL.</summary>
public sealed record NpmRegistryEntry(string Key, string Location, string Origin);

/// <summary>
/// The npm configuration a command started in a package folder sees (TASK-0287): <c>npm_config_*</c> environment
/// variables, then the project's .npmrc (beside the nearest package.json or node_modules), the user's (~/.npmrc or
/// <c>npm_config_userconfig</c>) and the global one (<c>npm_config_globalconfig</c>, else {prefix}/etc/npmrc), the
/// first that sets a key winning. <c>${VAR}</c> and <c>${VAR?}</c> are expanded in keys and values, in the
/// repository's own file too. Only the registry settings are read: <c>registry</c>, <c>@scope:registry</c>, the
/// credentials keyed by a URL prefix, and the CA certificates of <c>ca</c> and <c>cafile</c> (TASK-0293). npm's own
/// cache is never read.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "npm configuration keys and host names are lower case."
)]
public sealed partial class NpmSettings
{
    /// <summary>The public registry, used when no file names another.</summary>
    public const string DefaultRegistry = "https://registry.npmjs.org/";

    private const string EnvironmentOrigin = "environment";

    private const string Authority = "ca";

    /// <summary>Marks a ${VAR} left as written because VAR is not set (a value never holds it otherwise).</summary>
    private const string Unset = "\u0001";

    private static readonly string[] CredentialKeys =
    [
        "_authToken",
        "_auth",
        "username",
        "_password",
        "certfile",
        "keyfile",
    ];

    private const string AuthorityFile = "cafile";

    private readonly Dictionary<string, NpmCredential> _credentials;
    private readonly NpmAuthorities? _authorities;
    private readonly Dictionary<string, NpmAuthorities?> _scopedAuthorities;

    private NpmSettings(
        IReadOnlyList<string> files,
        NpmRegistryEntry registry,
        IReadOnlyDictionary<string, NpmRegistryEntry> scopes,
        Dictionary<string, NpmCredential> credentials,
        NpmAuthorities? authorities,
        Dictionary<string, NpmAuthorities?> scopedAuthorities,
        IReadOnlyList<string> errors
    )
    {
        Files = files;
        Registry = registry;
        Scopes = scopes;
        _credentials = credentials;
        _authorities = authorities;
        _scopedAuthorities = scopedAuthorities;
        Errors = errors;
        Registries =
        [
            registry,
            .. scopes
                .Values.Where(scope => !Same(scope.Location, registry.Location))
                .DistinctBy(scope => scope.Location, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>The files read, the highest precedence first (project, user, global).</summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>The registry of unscoped packages and of scopes without their own.</summary>
    public NpmRegistryEntry Registry { get; }

    /// <summary>The registries of scopes (@scope:registry), by scope with its '@'.</summary>
    public IReadOnlyDictionary<string, NpmRegistryEntry> Scopes { get; }

    /// <summary>What could not be read or used: a file, an unset variable, a malformed URL (never a value).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The credentials by URL prefix (//host/path/).</summary>
    public IReadOnlyCollection<NpmCredential> Credentials => _credentials.Values;

    /// <summary>Every registry the configuration routes packages to: the default one, then each scope's.</summary>
    public IReadOnlyList<NpmRegistryEntry> Registries { get; }

    /// <summary>The registry a package is read from: its scope's when set, else the default.</summary>
    public NpmRegistryEntry RegistryFor(string package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return
            package.StartsWith("@", StringComparison.Ordinal)
            && package.IndexOf('/', StringComparison.Ordinal) is > 1 and var slash
            && Scopes.TryGetValue(package[..slash].ToLowerInvariant(), out var scoped)
            ? scoped
            : Registry;
    }

    /// <summary>
    /// The credential for a request URL, as npm finds it: the URL's prefix //host[:port]/path is shortened a segment
    /// at a time until a key holds a token, _auth, username with _password, or certfile with keyfile. A credential
    /// is keyed by host, so it never goes to another one.
    /// </summary>
    public NpmCredential? CredentialFor(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            return null;
        }

        for (var key = NerfDart(url); key.Length > 2; key = Shorter(key))
        {
            if (_credentials.TryGetValue(key, out var credential))
            {
                return credential;
            }
        }

        return null;
    }

    /// <summary>
    /// The CA certificates trusted beside the system's store for a request URL, null for none: those of the longest
    /// prefix of the URL with a cafile of its own (//host/path/:cafile), which replaces ca and cafile without a prefix
    /// even when it cannot be read, else those two.
    /// </summary>
    public NpmAuthorities? AuthoritiesFor(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme is not "https")
        {
            return null;
        }

        for (var key = NerfDart(url); key.Length > 2; key = Shorter(key))
        {
            if (_scopedAuthorities.TryGetValue(key, out var scoped))
            {
                return scoped;
            }
        }

        return _authorities;
    }

    /// <summary>
    /// A URL's credential prefix as npm writes it: "//" + host (with a port that is not the scheme's) + the path up
    /// to its last '/'; no scheme, query or user.
    /// </summary>
    public static string NerfDart(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var path = url.AbsolutePath;
        return "//" + url.Authority.ToLowerInvariant() + path[..(path.LastIndexOf("/", StringComparison.Ordinal) + 1)];
    }

    /// <summary>npm's walk up: "//h/a/b/" → "//h/a/b" → "//h/a/" → … → "//h".</summary>
    private static string Shorter(string key) =>
        key.EndsWith("/", StringComparison.Ordinal)
            ? key[..^1]
            : key[..(key.LastIndexOf("/", StringComparison.Ordinal) + 1)];

    /// <summary>A URL to show: without a user, password or query.</summary>
    public static string Display(string location) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : location;

    /// <summary>
    /// The project folder npm would use from a package folder: the nearest with package.json or node_modules, or
    /// the folder above it whose package.json lists it among its workspaces.
    /// </summary>
    public static string ProjectFolder(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var start = Path.GetFullPath(directory);
        for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
        {
            if (
                File.Exists(Path.Combine(folder.FullName, "package.json"))
                || Directory.Exists(Path.Combine(folder.FullName, "node_modules"))
            )
            {
                return WorkspaceRoot(folder) ?? folder.FullName;
            }
        }

        return start;
    }

    /// <summary>The folder above a package whose package.json names it in "workspaces", or null.</summary>
    private static string? WorkspaceRoot(DirectoryInfo package)
    {
        for (var folder = package.Parent; folder is not null; folder = folder.Parent)
        {
            var manifest = Path.Combine(folder.FullName, "package.json");
            if (!File.Exists(manifest))
            {
                continue;
            }

            try
            {
                var root = System.Text.Json.JsonElement.Parse(File.ReadAllText(manifest));
                var list =
                    root.ValueKind is System.Text.Json.JsonValueKind.Object
                    && root.TryGetProperty("workspaces", out var workspaces)
                        ? workspaces
                        : default;
                if (list.ValueKind is System.Text.Json.JsonValueKind.Object)
                {
                    list = list.TryGetProperty("packages", out var packages) ? packages : default;
                }

                var relative = Path.GetRelativePath(folder.FullName, package.FullName).Replace('\\', '/');
                if (
                    list.ValueKind is System.Text.Json.JsonValueKind.Array
                    && list.EnumerateArray()
                        .Where(item => item.ValueKind is System.Text.Json.JsonValueKind.String)
                        .Any(item => Matches(item.GetString()!.Trim().TrimStart('.', '/').TrimEnd('/'), relative))
                )
                {
                    return folder.FullName;
                }
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // a package.json that cannot be read names no workspaces
            }
        }

        return null;
    }

    /// <summary>A workspace glob against a relative folder: '*' is one segment's text, '**' any segments.</summary>
    private static bool Matches(string pattern, string relative)
    {
        var parts = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Match(0, 0);

        bool Match(int p, int s)
        {
            if (p == parts.Length)
            {
                return s == segments.Length;
            }

            if (parts[p] is "**")
            {
                return Enumerable.Range(s, segments.Length - s + 1).Any(next => Match(p + 1, next));
            }

            return s < segments.Length
                && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    parts[p],
                    segments[s],
                    ignoreCase: false
                )
                && Match(p + 1, s + 1);
        }
    }

    /// <summary>The user's .npmrc: npm_config_userconfig, else ~/.npmrc.</summary>
    public static string DefaultUserFile(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        return Setting(environment, "userconfig") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".npmrc");
    }

    /// <summary>
    /// The global npmrc: npm_config_globalconfig, else {prefix}/etc/npmrc with npm_config_prefix, %APPDATA%\npm on
    /// Windows, or the folder above the one holding node on PATH.
    /// </summary>
    public static string DefaultGlobalFile(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (Setting(environment, "globalconfig") is { Length: > 0 } file)
        {
            return file;
        }

        if (Setting(environment, "prefix") is { Length: > 0 } prefix)
        {
            return Path.Combine(prefix, "etc", "npmrc");
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "npm",
                "etc",
                "npmrc"
            );
        }

        foreach (var folder in (environment.GetValueOrDefault("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var node = Path.Combine(folder, "node");
                if (folder.Length > 0 && File.Exists(node))
                {
                    var target = File.ResolveLinkTarget(node, returnFinalTarget: true)?.FullName ?? node;
                    return Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(target))!, "etc", "npmrc");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // a PATH entry that cannot be read is skipped
            }
        }

        return "/usr/local/etc/npmrc";
    }

    /// <summary>The process's environment, names compared as the system does.</summary>
    public static IReadOnlyDictionary<string, string> ProcessEnvironment()
    {
        Dictionary<string, string> values = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                values[name] = value;
            }
        }

        return values;
    }

    /// <summary>Reads the configuration a command started in <paramref name="directory"/> sees.</summary>
    /// <param name="userFile">The user's .npmrc: null for this system's, empty for none.</param>
    /// <param name="globalFile">The global npmrc: null for this system's, empty for none.</param>
    /// <param name="environment">The environment: null for this process's.</param>
    public static NpmSettings Load(
        string directory,
        string? userFile = null,
        string? globalFile = null,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        ArgumentNullException.ThrowIfNull(directory);
        environment ??= ProcessEnvironment();
        userFile ??= DefaultUserFile(environment);
        globalFile ??= DefaultGlobalFile(environment);
        var project = Path.Combine(ProjectFolder(directory), ".npmrc");
        List<string> errors = [];
        Dictionary<string, (string Value, string Origin)> values = new(StringComparer.Ordinal);
        List<string> files = [];

        // the highest precedence first: a key already set is kept
        Apply(values, EnvironmentKeys(environment));
        foreach (var file in new[] { project, userFile, globalFile }.Where(file => file.Length > 0))
        {
            if (!File.Exists(file) || files.Contains(file, StringComparer.Ordinal))
            {
                continue;
            }

            files.Add(file);
            try
            {
                Apply(values, Parse(File.ReadAllText(file), environment, file, errors));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{file} cannot be read: {error.Message}");
            }
        }

        return Build(files, values, Path.GetDirectoryName(project)!, Home(environment), errors);
    }

    /// <summary>Reads settings from .npmrc text alone (tests, one file): the default registry unless it names one.</summary>
    public static NpmSettings Parse(
        string text,
        IReadOnlyDictionary<string, string> environment,
        string origin = ".npmrc"
    )
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(environment);
        List<string> errors = [];
        Dictionary<string, (string Value, string Origin)> values = new(StringComparer.Ordinal);
        Apply(values, Parse(text, environment, origin, errors));
        return Build([], values, Directory.GetCurrentDirectory(), Home(environment), errors);
    }

    /// <summary>The user's folder as npm takes it for ~/: USERPROFILE on Windows, HOME elsewhere.</summary>
    private static string Home(IReadOnlyDictionary<string, string> environment)
    {
        var name = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
        return environment.GetValueOrDefault(name) is { Length: > 0 } home && Path.IsPathFullyQualified(home)
            ? home
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static void Apply(
        Dictionary<string, (string Value, string Origin)> values,
        IEnumerable<(string Key, string Value, string Origin)> entries
    )
    {
        foreach (var (key, value, origin) in entries)
        {
            values.TryAdd(key, (value, origin));
        }
    }

    /// <summary>
    /// npm_config_* variables as settings: the name after the prefix in lower case with '_' as '-' (not the first),
    /// except a URL-prefixed key (//host/:_authToken), which keeps its spelling; empty values are skipped.
    /// </summary>
    private static IEnumerable<(string Key, string Value, string Origin)> EnvironmentKeys(
        IReadOnlyDictionary<string, string> environment
    )
    {
        foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!name.StartsWith("npm_config_", StringComparison.OrdinalIgnoreCase) || value.Length is 0)
            {
                continue;
            }

            var key = name["npm_config_".Length..];
            if (!key.StartsWith("//", StringComparison.Ordinal))
            {
                key = key[..1] + key[1..].Replace('_', '-');
                key = key.ToLowerInvariant();
            }

            yield return (key, value, EnvironmentOrigin + " (" + name + ")");
        }
    }

    private static string? Setting(IReadOnlyDictionary<string, string> environment, string key) =>
        environment
            .Where(pair =>
                pair.Key.Equals("npm_config_" + key, StringComparison.OrdinalIgnoreCase) && pair.Value.Length > 0
            )
            .Select(pair => pair.Value)
            .FirstOrDefault();

    /// <summary>
    /// An .npmrc as npm's ini reader takes it: "key = value" lines, ';' and '#' comments, a quoted value as written
    /// (JSON for double quotes), an unquoted one cut at an unescaped ';' or '#'; keys in a [section] and array keys
    /// (key[]) are skipped, except ca[], whose values are joined. ${VAR} and ${VAR?} are expanded in keys and values.
    /// </summary>
    private static IEnumerable<(string Key, string Value, string Origin)> Parse(
        string text,
        IReadOnlyDictionary<string, string> environment,
        string origin,
        List<string> errors
    )
    {
        var section = false;
        List<string>? authorities = null;
        var several = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length is 0 || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] is '[' && line.EndsWith("]", StringComparison.Ordinal))
            {
                section = true;
                continue;
            }

            if (section)
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var key = Unquote(equals < 0 ? line : line[..equals]);
            var value = equals < 0 ? "true" : Unquote(line[(equals + 1)..]);
            if (key is Authority or Authority + "[]")
            {
                // as npm's ini reader: a ca[] line makes a list every later line adds to, else the last line counts
                several = several || key is not Authority;
                authorities = several && authorities is not null ? authorities : [];
                authorities.Add(Expand(value, environment, origin, errors));
                continue;
            }

            if (key.Length is 0 || key.EndsWith("[]", StringComparison.Ordinal))
            {
                continue;
            }

            key = Expand(key, environment, origin, errors);
            yield return (key, Expand(value, environment, origin, errors), origin);
        }

        if (authorities is not null)
        {
            yield return (Authority, string.Join('\n', authorities), origin);
        }
    }

    /// <summary>A value as npm's ini reader leaves it: quotes removed, or cut at an unescaped comment.</summary>
    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'')
        {
            if (value[0] is '\'')
            {
                return value[1..^1];
            }

            try
            {
                return System.Text.Json.JsonElement.Parse(value).GetString() ?? "";
            }
            catch (System.Text.Json.JsonException)
            {
                return value[1..^1];
            }
        }

        StringBuilder result = new();
        var escaped = false;
        foreach (var c in value)
        {
            if (escaped)
            {
                result.Append(c is '\\' or ';' or '#' ? c : "\\" + c);
                escaped = false;
            }
            else if (c is ';' or '#')
            {
                break;
            }
            else if (c is '\\')
            {
                escaped = true;
            }
            else
            {
                result.Append(c);
            }
        }

        if (escaped)
        {
            result.Append('\\');
        }

        return result.ToString().Trim();
    }

    [GeneratedRegex(@"(?<!\\)(\\*)\$\{([^${}?]+)(\?)?\}")]
    private static partial Regex Variable();

    /// <summary>
    /// npm's ${VAR} expansion: a set variable is replaced; ${VAR?} of an unset one becomes empty, ${VAR} of an unset
    /// one stays as written; an odd number of backslashes before it keeps it literal.
    /// </summary>
    internal static string Expand(
        string value,
        IReadOnlyDictionary<string, string> environment,
        string origin,
        List<string> errors
    ) =>
        Variable()
            .Replace(
                value,
                match =>
                {
                    var escapes = match.Groups[1].Value;
                    if (escapes.Length % 2 is 1)
                    {
                        return match.Value[((escapes.Length + 1) / 2)..];
                    }

                    var name = match.Groups[2].Value;
                    var optional = match.Groups[3].Success;
                    if (environment.TryGetValue(name, out var set))
                    {
                        return escapes[..(escapes.Length / 2)] + set;
                    }

                    if (!optional)
                    {
                        lock (errors)
                        {
                            var error = $"{name} is not set (named in {origin})";
                            if (!errors.Contains(error))
                            {
                                errors.Add(error);
                            }
                        }
                    }

                    return escapes[..(escapes.Length / 2)] + (optional ? "" : Unset + "${" + name + "}");
                }
            );

    private static NpmSettings Build(
        IReadOnlyList<string> files,
        Dictionary<string, (string Value, string Origin)> values,
        string projectFolder,
        string home,
        List<string> errors
    )
    {
        var registry = values.TryGetValue("registry", out var set)
            ? Entry("registry", set.Value, set.Origin, errors) ?? new("registry", DefaultRegistry, "default")
            : new NpmRegistryEntry("registry", DefaultRegistry, "default");
        Dictionary<string, NpmRegistryEntry> scopes = new(StringComparer.Ordinal);
        foreach (var (key, (value, origin)) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (
                key.StartsWith("@", StringComparison.Ordinal)
                && key.EndsWith(":registry", StringComparison.Ordinal)
                && key[..^":registry".Length].ToLowerInvariant() is { Length: > 1 } scope
                && Entry(key, value, origin, errors) is { } entry
            )
            {
                scopes[scope] = entry;
            }
        }

        Dictionary<string, NpmCredential> credentials = new(StringComparer.Ordinal);
        foreach (
            var group in values
                .Where(pair => pair.Key.StartsWith("//", StringComparison.Ordinal))
                .Select(pair => (Pair: pair, Colon: pair.Key.LastIndexOf(":", StringComparison.Ordinal)))
                .Where(item =>
                    item.Colon > 2 && CredentialKeys.Contains(item.Pair.Key[(item.Colon + 1)..], StringComparer.Ordinal)
                )
                .GroupBy(item => NormalScope(item.Pair.Key[..item.Colon]), StringComparer.Ordinal)
        )
        {
            var settings = group.ToDictionary(
                item => item.Pair.Key[(item.Colon + 1)..],
                item => item.Pair.Value.Value,
                StringComparer.Ordinal
            );
            if (Credential(group.Key, group.First().Pair.Value.Origin, settings, projectFolder) is { } credential)
            {
                credentials[group.Key] = credential;
            }
        }

        foreach (var (key, (_, origin)) in values)
        {
            if (CredentialKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{key} in {origin} names no registry: npm only uses it as //host/:{key}");
            }
        }

        var authorities = NpmAuthorities.Read(TopAuthorities(files, values), projectFolder, home, errors);
        var scopedAuthorities = values
            .Where(pair =>
                pair.Key.StartsWith("//", StringComparison.Ordinal)
                && pair.Key.EndsWith(":" + AuthorityFile, StringComparison.Ordinal)
            )
            .GroupBy(pair => NormalScope(pair.Key[..^(AuthorityFile.Length + 1)]), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                    NpmAuthorities.Read(
                        Set(group.Select(pair => (pair.Key, pair.Value.Value, pair.Value.Origin)).Take(1)),
                        projectFolder,
                        home,
                        errors
                    ),
                StringComparer.Ordinal
            );
        return new(
            files,
            registry,
            scopes,
            credentials,
            authorities,
            scopedAuthorities,
            [.. errors.Distinct(StringComparer.Ordinal)]
        );
    }

    /// <summary>
    /// ca and cafile from the source with the highest precedence that sets either of them, as in npm, where the one
    /// replaces the other: a project's cafile is not joined by the user's ca. Both of one source count.
    /// </summary>
    private static IEnumerable<(string Key, string Value, string Origin)> TopAuthorities(
        IReadOnlyList<string> files,
        Dictionary<string, (string Value, string Origin)> values
    )
    {
        // the environment is no file, so its -1 comes first
        var order = files.ToList();
        return Set(
            new[] { Authority, AuthorityFile }
                .Where(values.ContainsKey)
                .Select(key => (Key: key, values[key].Value, values[key].Origin))
                .GroupBy(item => order.IndexOf(item.Origin))
                .MinBy(group => group.Key)
                ?? Enumerable.Empty<(string, string, string)>()
        );
    }

    /// <summary>The settings without one still naming an unset ${VAR}, which is already an error.</summary>
    private static IEnumerable<(string Key, string Value, string Origin)> Set(
        IEnumerable<(string Key, string Value, string Origin)> settings
    ) => settings.Where(item => !item.Value.Contains(Unset, StringComparison.Ordinal));

    /// <summary>The host part of a credential key in lower case, its path as written.</summary>
    private static string NormalScope(string key)
    {
        var slash = key.IndexOf("/", 2, StringComparison.Ordinal);
        return slash < 0 ? key.ToLowerInvariant() : key[..slash].ToLowerInvariant() + key[slash..];
    }

    private static NpmRegistryEntry? Entry(string key, string value, string origin, List<string> errors)
    {
        if (
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0
        )
        {
            errors.Add(
                $"{key} in {origin} is not an http(s) registry URL without a user"
                    + (value.Contains(Unset, StringComparison.Ordinal) ? " (a variable in it is not set)" : "")
            );
            return null;
        }

        var url = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return new(key, url.EndsWith("/", StringComparison.Ordinal) ? url : url + "/", origin);
    }

    /// <summary>
    /// One prefix's credential: a token wins over _auth, which wins over username with _password; a certificate
    /// may come with either. A value still naming an unset ${VAR} is a problem, never sent.
    /// </summary>
    private static NpmCredential? Credential(
        string scope,
        string origin,
        IReadOnlyDictionary<string, string> settings,
        string projectFolder
    )
    {
        NpmCredential credential = new(scope, origin);
        List<string> problems = [];
        // every key is read before any is judged, so the problems of unset variables come first
        var token = CredentialValue(scope, settings, "_authToken", problems);
        var auth = CredentialValue(scope, settings, "_auth", problems);
        var user = CredentialValue(scope, settings, "username", problems);
        var password = CredentialValue(scope, settings, "_password", problems);
        var certificate = CredentialValue(scope, settings, "certfile", problems);
        var key = CredentialValue(scope, settings, "keyfile", problems);
        if (token.Length > 0)
        {
            credential.Token = token;
        }
        else
        {
            credential.Basic = auth.Length > 0 ? auth : Basic(scope, user, password, problems);
        }

        UseCertificate(credential, certificate, key, projectFolder, problems);
        credential.Problem = string.Join("; ", problems);
        return
            credential.Token.Length > 0
            || credential.Basic.Length > 0
            || credential.HasCertificate
            || credential.Problem.Length > 0
            ? credential
            : null;
    }

    /// <summary>A key's value trimmed; empty, with a problem, when it still names an unset ${VAR}.</summary>
    private static string CredentialValue(
        string scope,
        IReadOnlyDictionary<string, string> settings,
        string key,
        List<string> problems
    )
    {
        var value = settings.GetValueOrDefault(key) ?? "";
        if (value.IndexOf(Unset, StringComparison.Ordinal) is >= 0 and var at)
        {
            var name = value[(at + 3)..];
            problems.Add(
                $"{name[..Math.Max(0, name.IndexOf('}', StringComparison.Ordinal))]} in {scope}:{key} is not set"
            );
            return "";
        }

        return value.Trim();
    }

    /// <summary>The Basic value of username and _password (base64, as npm writes it); empty without both.</summary>
    private static string Basic(string scope, string user, string password, List<string> problems)
    {
        if (user.Length > 0 && password.Length > 0)
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(password));
                return Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + decoded));
            }
            catch (FormatException)
            {
                problems.Add($"{scope}:_password is not base64, as npm expects it");
            }
        }
        else if (user.Length > 0 || password.Length > 0)
        {
            problems.Add(
                $"{scope} has {(user.Length > 0 ? "username without _password" : "_password without username")}"
            );
        }

        return "";
    }

    /// <summary>A client certificate needs both its files, named relative to the project's folder.</summary>
    private static void UseCertificate(
        NpmCredential credential,
        string certificate,
        string key,
        string projectFolder,
        List<string> problems
    )
    {
        if (certificate.Length is 0 && key.Length is 0)
        {
            return;
        }

        if (certificate.Length is 0 || key.Length is 0)
        {
            problems.Add(
                $"{credential.Scope} has {(certificate.Length > 0 ? "certfile without keyfile" : "keyfile without certfile")}"
            );
            return;
        }

        credential.CertificateFile = Path.GetFullPath(certificate, projectFolder);
        credential.KeyFile = Path.GetFullPath(key, projectFolder);
        if (!File.Exists(credential.CertificateFile) || !File.Exists(credential.KeyFile))
        {
            problems.Add($"{credential.Scope}:certfile or keyfile names a file that does not exist");
        }
    }

    private static bool Same(string left, string right) =>
        string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
