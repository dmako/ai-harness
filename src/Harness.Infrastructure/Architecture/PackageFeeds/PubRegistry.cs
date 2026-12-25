using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>What a version's pubspec says, as package_api's info shows it.</summary>
public sealed record PubManifest(
    string Description,
    string Repository,
    string Sdk,
    IReadOnlyDictionary<string, string> Dependencies
);

/// <summary>A published version; its manifest is known only from pub.dev's own answer, not from the cache.</summary>
public sealed record PubRelease(string Version, bool Retracted, string Published, PubManifest? Manifest = null);

/// <summary>A package as pub.dev lists it: its versions, and whether it is discontinued and what replaces it.</summary>
/// <param name="AdvisoriesUpdated">When its advisories last changed; empty when it has none.</param>
public sealed record PubListing(
    string Name,
    IReadOnlyList<PubRelease> Versions,
    bool Discontinued,
    string ReplacedBy,
    string AdvisoriesUpdated
);

/// <summary>
/// Reads pub.dev's public API (TASK-0314; pub's repository specification v2): a package's versions
/// (GET /api/packages/{name}), its advisories in OSV form (GET /api/packages/{name}/advisories) and search
/// (GET /api/search?q=, which names packages alone). No request carries a credential or cookie, a redirect to another
/// host is not followed, and an answer is read up to <see cref="MostBytes"/>.
/// </summary>
public sealed partial class PubRegistry(HttpClient http, string location = PubRegistry.Location)
{
    /// <summary>pub.dev, the one server asked.</summary>
    public const string Location = "https://pub.dev/";

    /// <summary>The largest answer read; a package with hundreds of versions is about 1 MB.</summary>
    public const int MostBytes = 32 * 1024 * 1024;

    /// <summary>The Accept header of version 2 of the protocol.</summary>
    private const string Accept = "application/vnd.pub.v2+json";

    private const int MostRedirects = 5;

    private static readonly Lazy<HttpClient> Shared = new(() =>
    {
        var client = NpmRegistry.Create(new SocketsHttpHandler { UseCookies = false });
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    });

    private static readonly Lazy<HttpClient> SharedPatient = new(() =>
        NpmRegistry.Create(new SocketsHttpHandler { UseCookies = false })
    );

    /// <summary>The process's client for pub.dev: 20 s until an answer starts, as npm's.</summary>
    public static HttpClient Default => Shared.Value;

    /// <summary>The client the built-in pub provider reads through: as <see cref="Default"/>, 60 s.</summary>
    public static HttpClient Patient => SharedPatient.Value;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NamePattern { get; }

    /// <summary>Whether the text can be a pub package's name (a Dart identifier); no other is asked about.</summary>
    public static bool IsName(string name) => NamePattern.IsMatch(name);

    /// <summary>A package's versions, or null when pub.dev does not have it.</summary>
    public async Task<PubListing?> ListingAsync(string name, CancellationToken token)
    {
        using var document = await ReadAsync(PackagePath(name), token).ConfigureAwait(false);
        return document is null ? null : ParseListing(document.RootElement, name);
    }

    /// <summary>The advisories of a package that name affected versions; withdrawn ones are left out.</summary>
    public async Task<IReadOnlyList<PackageAdvisory>> AdvisoriesAsync(string name, CancellationToken token)
    {
        using var document =
            await ReadAsync(PackagePath(name) + "/advisories", token).ConfigureAwait(false)
            ?? throw new PackageSourceException("invalid", "the advisories it announces are missing");
        return ParseAdvisories(document.RootElement, name);
    }

    /// <summary>One page (from 1) of the names pub.dev's search finds, and whether there are more.</summary>
    public async Task<(IReadOnlyList<string> Names, bool More)> SearchAsync(
        string text,
        int page,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(text);
        var path =
            "api/search?q="
            + Uri.EscapeDataString(text)
            + (page > 1 ? "&page=" + page.ToString(CultureInfo.InvariantCulture) : "");
        using var document = await ReadAsync(path, token).ConfigureAwait(false);
        return document is null ? ([], false) : ParseSearch(document.RootElement);
    }

    private static string PackagePath(string name) =>
        IsName(name)
            ? "api/packages/" + name
            : throw new ArgumentException("not a pub package name: " + name, nameof(name));

    /// <summary>The JSON document at a path, or null for 404.</summary>
    private async Task<JsonDocument?> ReadAsync(string path, CancellationToken token)
    {
        var url = new Uri(new Uri(location), path);
        var hop = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd(Accept);
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return await ParseAsync(response, token).ConfigureAwait(false);
                }

                if ((int)response.StatusCode is 404)
                {
                    return null;
                }

                url =
                    (int)response.StatusCode is 301 or 302 or 303 or 307 or 308
                    && response.Headers.Location is { } target
                        ? Redirected(url, target, hop++)
                        : throw PackageConnection.Answered(response, url);
            }
            catch (Exception error)
                when (error is HttpRequestException or IOException
                    || error is OperationCanceledException && !token.IsCancellationRequested
                )
            {
                throw PackageConnection.Explain(error, url, http.Timeout);
            }
        }
    }

    /// <summary>A redirect is followed on the same server alone: no other one learns a package's name.</summary>
    private static Uri Redirected(Uri from, Uri target, int hop)
    {
        var next = target.IsAbsoluteUri ? target : new Uri(from, target);
        if (
            Uri.Compare(
                from,
                next,
                UriComponents.SchemeAndServer,
                UriFormat.Unescaped,
                StringComparison.OrdinalIgnoreCase
            )
            is not 0
        )
        {
            throw new PackageSourceException("invalid", $"it redirects to {next.IdnHost}, which is not followed");
        }

        return hop < MostRedirects
            ? next
            : throw new PackageSourceException("invalid", "more than " + MostRedirects + " redirects");
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (body.Length + read > MostBytes)
            {
                throw new PackageSourceException(
                    "invalid",
                    $"an answer is larger than {MostBytes / (1024 * 1024)} MiB, which is not read"
                );
            }

            await body.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }

        try
        {
            // parsed from its own copy, which the document keeps
            return JsonDocument.Parse(body.ToArray());
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "an answer is not JSON: " + error.Message);
        }
    }

    /// <summary>
    /// {"name", "isDiscontinued", "replacedBy", "advisoriesUpdated", "versions": [{"version", "retracted", "published",
    /// "pubspec"}]}; the cache keeps the same document without the pubspecs.
    /// </summary>
    internal static PubListing ParseListing(JsonElement root, string name)
    {
        if (Member(root, "versions") is not { ValueKind: JsonValueKind.Array } versions)
        {
            throw new PackageSourceException("invalid", "a package answer lists no versions");
        }

        return new(
            name,
            [
                .. versions
                    .EnumerateArray()
                    .Select(item => new PubRelease(
                        Text(item, "version"),
                        True(item, "retracted"),
                        Text(item, "published"),
                        Member(item, "pubspec") is { ValueKind: JsonValueKind.Object } pubspec
                            ? ParseManifest(pubspec)
                            : null
                    ))
                    .Where(release => release.Version.Length > 0),
            ],
            True(root, "isDiscontinued"),
            Text(root, "replacedBy") is var replacement && IsName(replacement) ? replacement : "",
            Text(root, "advisoriesUpdated")
        );
    }

    /// <summary>A pubspec as JSON: what info shows of it.</summary>
    internal static PubManifest ParseManifest(JsonElement pubspec) =>
        new(
            Text(pubspec, "description"),
            Text(pubspec, "repository") is { Length: > 0 } repository ? repository : Text(pubspec, "homepage"),
            Member(pubspec, "environment") is { } environment ? Text(environment, "sdk") : "",
            Member(pubspec, "dependencies") is { ValueKind: JsonValueKind.Object } dependencies
                ? dependencies
                    .EnumerateObject()
                    .DistinctBy(item => item.Name, StringComparer.Ordinal)
                    .ToDictionary(item => item.Name, item => Constraint(item.Value), StringComparer.Ordinal)
                : new Dictionary<string, string>()
        );

    /// <summary>A dependency's constraint: the text, or of a mapping its version or SDK.</summary>
    private static string Constraint(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Object when Text(value, "version") is { Length: > 0 } version => version,
            JsonValueKind.Object when Text(value, "sdk") is { Length: > 0 } sdk => "(" + sdk + " SDK)",
            _ => "",
        };

    /// <summary>
    /// {"advisories": [OSV entries]}: of each, the ranges and versions of this pub package. The severity and the link
    /// shown come from database_specific (severity, pub_display_url).
    /// </summary>
    internal static IReadOnlyList<PackageAdvisory> ParseAdvisories(JsonElement root, string name)
    {
        if (Member(root, "advisories") is not { ValueKind: JsonValueKind.Array } advisories)
        {
            throw new PackageSourceException("invalid", "an advisories answer lists no advisories");
        }

        List<PackageAdvisory> found = [];
        foreach (var advisory in advisories.EnumerateArray())
        {
            var id = Text(advisory, "id");
            if (id.Length is 0 || Text(advisory, "withdrawn").Length > 0)
            {
                continue;
            }

            var affected = Items(advisory, "affected")
                .Where(item =>
                    Member(item, "package") is { } package
                    && Text(package, "ecosystem").Equals("Pub", StringComparison.OrdinalIgnoreCase)
                    && Text(package, "name") == name
                )
                .ToArray();
            var versions = PubAffected.Of(
                affected
                    .SelectMany(item => Items(item, "ranges"))
                    .Where(range => Text(range, "type") is "ECOSYSTEM" or "SEMVER")
                    .Select(Events),
                affected.SelectMany(item => Items(item, "versions")).Select(TextOf)
            );
            if (versions is null)
            {
                continue;
            }

            var specific = Member(advisory, "database_specific");
            found.Add(
                new(
                    Severity(specific is { } database ? Text(database, "severity") : ""),
                    specific is { } shown && Link(Text(shown, "pub_display_url")) is { } link
                        ? link
                        : "https://osv.dev/vulnerability/" + Uri.EscapeDataString(id),
                    versions.Text
                )
            );
        }

        return found;
    }

    private static int Severity(string name) =>
        name.ToUpperInvariant() switch
        {
            "LOW" => 0,
            "MODERATE" or "MEDIUM" => 1,
            "HIGH" => 2,
            "CRITICAL" => 3,
            _ => -1,
        };

    private static string? Link(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" ? url : null;

    /// <summary>A range's events; each names one of introduced, fixed, last_affected and limit, the others null.</summary>
    private static PubAdvisoryEvent[] Events(JsonElement range) =>
        [
            .. Items(range, "events")
                .SelectMany(item =>
                    new[] { "introduced", "fixed", "last_affected", "limit" }.Select(kind => new PubAdvisoryEvent(
                        kind,
                        Text(item, kind)
                    ))
                )
                .Where(item => item.Version.Length > 0),
        ];

    /// <summary>{"packages": [{"package": "name"}], "next": "…"}.</summary>
    internal static (IReadOnlyList<string> Names, bool More) ParseSearch(JsonElement root) =>
        Member(root, "packages") is { ValueKind: JsonValueKind.Array }
            ? (
                [.. Items(root, "packages").Select(item => Text(item, "package")).Where(IsName)],
                Text(root, "next").Length > 0
            )
            : throw new PackageSourceException("invalid", "a search answer lists no packages");

    private static JsonElement? Member(JsonElement item, string name) =>
        item.ValueKind is JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : null;

    private static JsonElement.ArrayEnumerator Items(JsonElement item, string name) =>
        Member(item, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : default;

    internal static string Text(JsonElement item, string name) => Member(item, name) is { } value ? TextOf(value) : "";

    private static string TextOf(JsonElement value) =>
        value.ValueKind is JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool True(JsonElement item, string name) => Member(item, name) is { ValueKind: JsonValueKind.True };
}
