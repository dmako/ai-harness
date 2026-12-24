using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Harness.Core.Architecture;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// What a registry says of a package, cut to what harness keeps: its versions, dist-tags and the deprecation message
/// of each deprecated version.
/// </summary>
public sealed record NpmPackument(
    string Name,
    IReadOnlyList<string> Versions,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyDictionary<string, string> Deprecations
)
{
    /// <summary>The version dist-tags.latest names, or null.</summary>
    public string? Latest => Tags.GetValueOrDefault("latest");
}

/// <summary>One advisory of npm's bulk advisories answer.</summary>
public sealed record NpmAdvisory(string Severity, string Link, string Title, string Versions)
{
    /// <summary>As NuGet's advisories: severity 0 (low, npm's info too) to 3 (critical).</summary>
    public PackageAdvisory Advisory =>
        new(
            Severity switch
            {
                "info" or "low" => 0,
                "moderate" => 1,
                "high" => 2,
                "critical" => 3,
                _ => -1,
            },
            Link,
            Versions
        );
}

/// <summary>
/// The bulk advisories answer: the advisories by package name, or Offered false when the registry does not answer
/// the endpoint (404, 405, 501).
/// </summary>
public sealed record NpmAdvisories(bool Offered, IReadOnlyDictionary<string, IReadOnlyList<NpmAdvisory>> Packages);

/// <summary>One search result: a package's name, latest version, description and publish date.</summary>
public sealed record NpmSearchHit(string Name, string Version, string Description, string Date);

/// <summary>A version's manifest (GET /{name}/{version}): what package_api's info shows.</summary>
public sealed record NpmManifest(
    string Name,
    string Version,
    string Description,
    string License,
    string Deprecated,
    IReadOnlyDictionary<string, string> Dependencies
);

/// <summary>
/// Reads the npm registry protocol (TASK-0287): a package's abbreviated document (GET /{name} with
/// application/vnd.npm.install-v1+json, parsed as a stream), a version's manifest, the bulk advisories
/// (POST /-/npm/v1/security/advisories/bulk) and search (GET /-/v1/search). Every request carries the credential
/// <see cref="NpmSettings.CredentialFor"/> finds for its own URL; redirects are followed here, so a redirect to
/// another host gets that host's credential or none, and an https registry never redirects to http. The CA certificates
/// trusted beside the system's store are chosen for each URL the same way (<see cref="NpmSettings.AuthoritiesFor"/>).
/// </summary>
public sealed class NpmRegistry(HttpClient http, Func<NpmCredential, HttpClient>? certificateClients = null)
{
    /// <summary>The Accept header of npm's abbreviated (install) metadata.</summary>
    public const string Abbreviated = "application/vnd.npm.install-v1+json; q=1.0, application/json; q=0.8, */*";

    private const int MostRedirects = 5;

    private static readonly Lazy<HttpClient> Shared = new(() =>
    {
        var client = Create(new SocketsHttpHandler());
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    });

    private static readonly Lazy<HttpClient> SharedPatient = new(() => Create(new SocketsHttpHandler()));

    /// <summary>
    /// The clients with a client certificate or CAs of their own. A connection is only as trusted as the CAs it was
    /// opened with, so requests with different ones never share a client, whose connections are kept.
    /// </summary>
    private static readonly ConcurrentDictionary<string, HttpClient> OwnClients = new(StringComparer.Ordinal);

    /// <summary>
    /// The process's client for npm registries: decompressing, redirects left to harness, 20 s until an answer starts,
    /// so harness ui (which waits 30 s) can still name a registry that does not answer.
    /// </summary>
    public static HttpClient Default => Shared.Value;

    /// <summary>The client the built-in npm provider reads through: as <see cref="Default"/>, 60 s.</summary>
    public static HttpClient Patient => SharedPatient.Value;

    /// <summary>A client over a handler: redirects are not followed by it (harness follows them), 60 s per request.</summary>
    /// <param name="authorities">The CAs trusted beside the system's store on every connection of the client.</param>
    public static HttpClient Create(SocketsHttpHandler handler, NpmAuthorities? authorities = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        handler.AllowAutoRedirect = false;
        var client = new HttpClient(PackageConnection.Configure(handler, authorities))
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("harness");
        return client;
    }

    /// <summary>A package's URL: the registry and the name, a scoped one as @scope%2Fname.</summary>
    public static string PackageLocation(string registry, string name)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(name);
        return Base(registry) + EscapeName(name);
    }

    private static string EscapeName(string name) =>
        name.StartsWith("@", StringComparison.Ordinal)
        && name.IndexOf('/', StringComparison.Ordinal) is > 1 and var slash
            ? "@" + Uri.EscapeDataString(name[1..slash]) + "%2F" + Uri.EscapeDataString(name[(slash + 1)..])
            : Uri.EscapeDataString(name);

    private static string Base(string registry) =>
        registry.EndsWith("/", StringComparison.Ordinal) ? registry : registry + "/";

    /// <summary>A package's versions, dist-tags and deprecations, or null when the registry does not have it.</summary>
    public async Task<NpmPackument?> PackumentAsync(
        NpmSettings settings,
        string registry,
        string name,
        CancellationToken token
    )
    {
        using var response = await SendAsync(
                settings,
                HttpMethod.Get,
                PackageLocation(registry, name),
                Abbreviated,
                null,
                token
            )
            .ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await ParsePackumentAsync(stream, token).ConfigureAwait(false) with { Name = name };
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw PackageConnection.Explain(error, new Uri(registry), http.Timeout);
        }
    }

    /// <summary>A version's manifest, or null when the registry does not have it.</summary>
    public async Task<NpmManifest?> ManifestAsync(
        NpmSettings settings,
        string registry,
        string name,
        string version,
        CancellationToken token
    ) =>
        await TextAsync(
                settings,
                HttpMethod.Get,
                PackageLocation(registry, name) + "/" + Uri.EscapeDataString(version),
                "application/json",
                null,
                token
            )
            .ConfigureAwait(false)
            is { } json
            ? ParseManifest(json)
            : null;

    /// <summary>
    /// The advisories of the packages at the versions given (the body npm audit sends); Offered is false when the
    /// registry does not answer the endpoint, which is never asked of another registry instead.
    /// </summary>
    public async Task<NpmAdvisories> AdvisoriesAsync(
        NpmSettings settings,
        string registry,
        IReadOnlyDictionary<string, IReadOnlyList<string>> versions,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(versions);
        var body = BulkBody(versions);
        try
        {
            return
                await TextAsync(
                        settings,
                        HttpMethod.Post,
                        Base(registry) + "-/npm/v1/security/advisories/bulk",
                        "application/json",
                        body,
                        token,
                        notOffered: true
                    )
                    .ConfigureAwait(false)
                    is { } json
                ? new(true, ParseAdvisories(json))
                : new(false, new Dictionary<string, IReadOnlyList<NpmAdvisory>>());
        }
        catch (PackageSourceException error) when (error.Kind is "invalid")
        {
            return new(false, new Dictionary<string, IReadOnlyList<NpmAdvisory>>());
        }
    }

    /// <summary>The bulk advisories request: {"name": ["version", …]}.</summary>
    public static string BulkBody(IReadOnlyDictionary<string, IReadOnlyList<string>> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (name, list) in versions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WriteStartArray(name);
                foreach (var version in list)
                {
                    writer.WriteStringValue(version);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The registry's search answer for a text, at most <paramref name="size"/> results.</summary>
    public async Task<IReadOnlyList<NpmSearchHit>> SearchAsync(
        NpmSettings settings,
        string registry,
        string text,
        int size,
        CancellationToken token
    ) =>
        await TextAsync(
                settings,
                HttpMethod.Get,
                Base(registry)
                    + "-/v1/search?text="
                    + Uri.EscapeDataString(text)
                    + "&size="
                    + Math.Clamp(size, 1, 250).ToString(CultureInfo.InvariantCulture),
                "application/json",
                null,
                token
            )
            .ConfigureAwait(false)
            is { } json
            ? ParseSearch(json)
            : [];

    /// <summary>
    /// Whether the registry answers at all (GET /-/ping, a 404 counting as an answer), and whether it answers the
    /// bulk advisories endpoint (asked with no package): neither request names a package.
    /// </summary>
    public async Task<bool> CheckAsync(NpmSettings settings, string registry, CancellationToken token)
    {
        var ping = await SendAsync(settings, HttpMethod.Get, Base(registry) + "-/ping", "application/json", null, token)
            .ConfigureAwait(false);
        ping?.Dispose();

        return (
            await AdvisoriesAsync(settings, registry, new Dictionary<string, IReadOnlyList<string>>(), token)
                .ConfigureAwait(false)
        ).Offered;
    }

    private async Task<string?> TextAsync(
        NpmSettings settings,
        HttpMethod method,
        string location,
        string accept,
        string? body,
        CancellationToken token,
        bool notOffered = false
    )
    {
        using var response = await SendAsync(settings, method, location, accept, body, token, notOffered)
            .ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        try
        {
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw PackageConnection.Explain(error, new Uri(location), http.Timeout);
        }
    }

    /// <summary>
    /// A successful response, null for 404 (and for 405/501 when <paramref name="notOffered"/>); redirects are
    /// followed with each URL's own credential. A failure says whether the registry is unreachable or unauthorized
    /// and never holds a credential.
    /// </summary>
    private async Task<HttpResponseMessage?> SendAsync(
        NpmSettings settings,
        HttpMethod method,
        string location,
        string accept,
        string? body,
        CancellationToken token,
        bool notOffered = false
    )
    {
        var url = new Uri(location);
        var hop = 0;
        while (true)
        {
            var credential = settings.CredentialFor(url);
            using var request = Request(method, url, accept, body, credential);
            var response = await ExchangeAsync(request, url, credential, settings.AuthoritiesFor(url), token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                if (RedirectTarget(response, url) is { } target)
                {
                    if (++hop > MostRedirects)
                    {
                        throw new PackageSourceException("unreachable", "more than " + MostRedirects + " redirects");
                    }

                    RequireNoLessSecure(url, target);
                    if ((int)response.StatusCode is 301 or 302 or 303 && method != HttpMethod.Get)
                    {
                        method = HttpMethod.Get;
                        body = null;
                    }

                    url = target;
                    continue;
                }

                if (IsAbsent(response.StatusCode, notOffered))
                {
                    return null;
                }

                throw Failure(response, url, credential);
            }
        }
    }

    /// <summary>One hop's request: it authorizes only with its own URL's credential, never one with a problem.</summary>
    private static HttpRequestMessage Request(
        HttpMethod method,
        Uri url,
        string accept,
        string? body,
        NpmCredential? credential
    )
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd(accept);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (credential is not { Problem.Length: 0 })
        {
            return request;
        }

        if (credential.Token.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
        }
        else if (credential.Basic.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential.Basic);
        }

        return request;
    }

    /// <summary>
    /// Sends over the client the URL's certificate and CAs ask for; a connection that fails or times out says why.
    /// </summary>
    private async Task<HttpResponseMessage> ExchangeAsync(
        HttpRequestMessage request,
        Uri url,
        NpmCredential? credential,
        NpmAuthorities? authorities,
        CancellationToken token
    )
    {
        var client = Client(credential is { Problem.Length: 0, HasCertificate: true } ? credential : null, authorities);
        try
        {
            return await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (Exception error)
            when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested
            )
        {
            throw PackageConnection.Explain(error, url, client.Timeout, npm: true);
        }
    }

    /// <summary>Where a redirect answer points, resolved against the request's URL; null for any other answer.</summary>
    private static Uri? RedirectTarget(HttpResponseMessage response, Uri url)
    {
        if (
            (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
            || response.Headers.Location is not { } next
        )
        {
            return null;
        }

        return next.IsAbsoluteUri ? next : new Uri(url, next);
    }

    /// <summary>A redirect stays on http(s) and never leaves https for http.</summary>
    private static void RequireNoLessSecure(Uri url, Uri target)
    {
        if (target.Scheme is not ("http" or "https") || url.Scheme is "https" && target.Scheme is "http")
        {
            throw new PackageSourceException(
                "unreachable",
                "a redirect from " + PackageSourceProblem.Shown(url.AbsoluteUri) + " to an insecure URL"
            );
        }
    }

    private static bool IsAbsent(HttpStatusCode status, bool notOffered) =>
        status is HttpStatusCode.NotFound
        || notOffered && status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented;

    /// <summary>What an answer that is no success, redirect or absence means; it names no credential.</summary>
    private static PackageSourceException Failure(HttpResponseMessage response, Uri url, NpmCredential? credential) =>
        response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? new PackageSourceException(
                "unauthorized",
                PackageConnection.Status(response)
                    + credential switch
                    {
                        { Problem.Length: > 0 } => " (" + credential.Problem + ")",
                        null => " (no credential for " + PackageSourceProblem.Shown(NpmSettings.NerfDart(url)) + ")",
                        _ => "",
                    }
            )
            : PackageConnection.Answered(response, url);

    /// <summary>
    /// The client for a request: the shared one, or one presenting the credential's client certificate and/or
    /// trusting the CAs given beside the system's store, one per certificate, CAs and timeout in this process.
    /// </summary>
    private HttpClient Client(NpmCredential? credential, NpmAuthorities? authorities)
    {
        if (credential is null && authorities is null)
        {
            return http;
        }

        if (credential is not null && certificateClients is not null)
        {
            return certificateClients(credential);
        }

        try
        {
            return OwnClients.GetOrAdd(
                string.Join(
                    '\n',
                    credential?.CertificateFile,
                    credential?.KeyFile,
                    authorities?.Key,
                    http.Timeout.ToString()
                ),
                _ =>
                {
                    var handler = new SocketsHttpHandler();
                    if (credential is not null)
                    {
                        using var pem = X509Certificate2.CreateFromPemFile(
                            credential.CertificateFile,
                            credential.KeyFile
                        );

                        // SChannel cannot use an ephemeral PEM key for client authentication: load it as PKCS#12
                        var certificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
                        handler.SslOptions.ClientCertificates = [certificate];
                    }

                    var client = Create(handler, authorities);
                    client.Timeout = http.Timeout;
                    return client;
                }
            );
        }
        catch (Exception error)
            when (credential is not null
                && error is CryptographicException or IOException or UnauthorizedAccessException
            )
        {
            throw new PackageSourceException(
                "unauthorized",
                "the client certificate of " + credential.Scope + " cannot be read: " + error.GetType().Name
            );
        }
    }

    /// <summary>
    /// The abbreviated document read as a stream (they reach many MB): versions, dist-tags and each version's
    /// deprecation, every other value skipped.
    /// </summary>
    public static async Task<NpmPackument> ParsePackumentAsync(Stream stream, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var parser = new PackumentParser();
        var state = new JsonReaderState();
        var filled = 0;
        try
        {
            while (true)
            {
                if (filled == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                var read = await stream.ReadAsync(buffer.AsMemory(filled), token).ConfigureAwait(false);
                filled += read;
                var final = read is 0;
                var consumed = parser.Feed(buffer.AsSpan(0, filled), final, ref state);
                buffer.AsSpan(consumed, filled - consumed).CopyTo(buffer);
                filled -= consumed;
                if (final)
                {
                    return parser.Result();
                }
            }
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "a package document is not JSON: " + error.Message);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The bulk advisories answer: {"name": [{"url", "title", "severity", "vulnerable_versions"}]}.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<NpmAdvisory>> ParseAdvisories(string json)
    {
        Dictionary<string, IReadOnlyList<NpmAdvisory>> packages = new(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind is not JsonValueKind.Object)
            {
                throw new PackageSourceException("invalid", "the advisories answer is no object");
            }

            foreach (
                var package in document
                    .RootElement.EnumerateObject()
                    .Where(item => item.Value.ValueKind is JsonValueKind.Array)
            )
            {
                packages[package.Name] = package
                    .Value.EnumerateArray()
                    .Where(item => item.ValueKind is JsonValueKind.Object)
                    .Select(item => new NpmAdvisory(
                        Text(item, "severity"),
                        Text(item, "url"),
                        Text(item, "title"),
                        Text(item, "vulnerable_versions")
                    ))
                    .Where(advisory => advisory.Versions.Length > 0)
                    .ToArray();
            }
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "the advisories answer is not JSON: " + error.Message);
        }

        return packages;
    }

    /// <summary>The search answer: {"objects": [{"package": {"name", "version", "description", "date"}}]}.</summary>
    public static IReadOnlyList<NpmSearchHit> ParseSearch(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return
                document.RootElement.ValueKind is JsonValueKind.Object
                && document.RootElement.TryGetProperty("objects", out var objects)
                && objects.ValueKind is JsonValueKind.Array
                ? objects
                    .EnumerateArray()
                    .Where(item =>
                        item.ValueKind is JsonValueKind.Object
                        && item.TryGetProperty("package", out var package)
                        && package.ValueKind is JsonValueKind.Object
                    )
                    .Select(item => item.GetProperty("package"))
                    .Select(package => new NpmSearchHit(
                        Text(package, "name"),
                        Text(package, "version"),
                        Text(package, "description"),
                        Text(package, "date")
                    ))
                    .Where(hit => hit.Name.Length > 0)
                    .ToArray()
                : throw new PackageSourceException("invalid", "the search answer lists no objects");
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "the search answer is not JSON: " + error.Message);
        }
    }

    /// <summary>A version's manifest: name, version, description, license, deprecation and dependencies.</summary>
    public static NpmManifest ParseManifest(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind is not JsonValueKind.Object)
            {
                throw new PackageSourceException("invalid", "a version manifest is no object");
            }

            var license = root.TryGetProperty("license", out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? "",
                    JsonValueKind.Object => Text(value, "type"),
                    _ => "",
                }
                : "";
            return new(
                Text(root, "name"),
                Text(root, "version"),
                Text(root, "description"),
                license,
                Text(root, "deprecated"),
                root.TryGetProperty("dependencies", out var dependencies)
                && dependencies.ValueKind is JsonValueKind.Object
                    ? dependencies
                        .EnumerateObject()
                        .Where(item => item.Value.ValueKind is JsonValueKind.String)
                        .ToDictionary(item => item.Name, item => item.Value.GetString() ?? "", StringComparer.Ordinal)
                    : new Dictionary<string, string>()
            );
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "a version manifest is not JSON: " + error.Message);
        }
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>
    /// The abbreviated document's reader, fed buffer by buffer: the top level's name, dist-tags (strings) and versions
    /// (each version's deprecated string); a depth-1 property is the section, a depth-2 one the tag or version.
    /// </summary>
    private sealed class PackumentParser
    {
        private readonly List<string> _versions = [];
        private readonly Dictionary<string, string> _tags = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _deprecations = new(StringComparer.Ordinal);
        private string _name = "";
        private string _section = "";
        private string _member = "";
        private string _pending = "";

        /// <summary>Reads the tokens the buffer completes; the number of bytes consumed.</summary>
        public int Feed(ReadOnlySpan<byte> data, bool final, ref JsonReaderState state)
        {
            var reader = new Utf8JsonReader(data, final, state);
            while (reader.Read())
            {
                Token(ref reader);
            }

            state = reader.CurrentState;
            return (int)reader.BytesConsumed;
        }

        private void Token(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            if (reader.TokenType is JsonTokenType.PropertyName)
            {
                var name = reader.GetString() ?? "";
                switch (depth)
                {
                    case 1:
                        _section = name;
                        _pending = name is "name" ? "name" : "";
                        break;
                    case 2 when _section is "versions":
                        _member = name;
                        _versions.Add(name);
                        _pending = "";
                        break;
                    case 2 when _section is "dist-tags":
                        _member = name;
                        _pending = "tag";
                        break;
                    case 3 when _section is "versions" && name is "deprecated":
                        _pending = "deprecated";
                        break;
                    default:
                        _pending = "";
                        break;
                }

                return;
            }

            if (_pending.Length > 0 && reader.TokenType is JsonTokenType.String)
            {
                var value = reader.GetString() ?? "";
                switch (_pending)
                {
                    case "name":
                        _name = value;
                        break;
                    case "tag":
                        _tags[_member] = value;
                        break;
                    case "deprecated" when value.Length > 0:
                        _deprecations[_member] = value;
                        break;
                }
            }

            _pending = "";
        }

        public NpmPackument Result() => new(_name, [.. _versions], _tags, _deprecations);
    }
}
