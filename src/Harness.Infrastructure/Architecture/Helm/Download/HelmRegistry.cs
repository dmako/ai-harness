using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>
/// Reads one chart of an OCI registry (the distribution specification's API v2): its tags, a tag's manifest and the
/// packed chart. When the registry wants a token it is asked for without a login, for pulling this chart alone. The
/// credentials helm or docker keep are never read.
/// </summary>
/// <param name="repository">The repository Chart.yaml names: this registry, or the one whose index led here.</param>
/// <param name="registry">The registry, over https.</param>
/// <param name="path">The chart's path in it.</param>
internal sealed partial class HelmRegistry(HelmHttp http, Uri repository, Uri registry, string path)
{
    private const string ManifestType = "application/vnd.oci.image.manifest.v1+json";
    private const string ChartType = "application/vnd.cncf.helm.chart.content.v1.tar+gzip";

    /// <summary>What Helm wrote before its media type was registered.</summary>
    private const string OldChartType = "application/tar+gzip";

    private const int MostDocumentBytes = 4 * 1024 * 1024;
    private const int MostTagPages = 20;
    private const int MostTags = 10_000;

    private string _token = "";

    /// <summary>
    /// The versions among the chart's tags; a tag has _ where a version has +. A tag such as 1.4, which moves from version
    /// to version, is none, as in Helm.
    /// </summary>
    public async Task<IReadOnlyList<string>> VersionsAsync(CancellationToken token)
    {
        List<string> versions = [];
        var url = Api("tags/list?n=1000");
        var page = 0;
        while (url is not null)
        {
            var answer = await GetAsync(url, "", "the list of tags", MostDocumentBytes, token).ConfigureAwait(false);
            if (!answer.Found)
            {
                return [];
            }

            using var document = Json(answer, "the list of tags");
            if (document.RootElement.TryGetProperty("tags", out var tags) && tags.ValueKind is JsonValueKind.Array)
            {
                versions.AddRange(
                    tags.EnumerateArray()
                        .Select(tag => tag.ValueKind is JsonValueKind.String ? tag.GetString()! : "")
                        .Select(tag => tag.Replace('_', '+'))
                        .Where(tag => NpmVersion.Parse(tag) is not null)
                );
            }

            url = Next(answer);
            if (versions.Count > MostTags || (url is not null && ++page == MostTagPages))
            {
                throw Invalid($"it lists more tags of the chart than the {MostTags} harness reads");
            }
        }

        return versions;
    }

    /// <summary>The packed chart of a version, checked against the digest of its manifest; null when there is none.</summary>
    public async Task<byte[]?> ChartAsync(string version, CancellationToken token)
    {
        var tag = version.Replace('+', '_');
        if (!Tag().IsMatch(tag))
        {
            return null;
        }

        var answer = await GetAsync(
                Api("manifests/" + tag),
                ManifestType,
                "the chart's manifest",
                MostDocumentBytes,
                token
            )
            .ConfigureAwait(false);
        if (!answer.Found)
        {
            return null;
        }

        var digest = Layer(answer);
        var blob = await GetAsync(
                Api("blobs/sha256:" + digest),
                "",
                "the packed chart",
                HelmChartCache.MostArchiveBytes,
                token
            )
            .ConfigureAwait(false);
        if (!blob.Found)
        {
            throw Invalid("the packed chart its manifest names is not there");
        }

        HelmChartDownloader.Verify(blob.Body, digest, "the registry's manifest");
        return blob.Body;
    }

    /// <summary>The digest of the layer that holds the chart.</summary>
    private static string Layer(HelmAnswer answer)
    {
        using var document = Json(answer, "the chart's manifest");
        if (document.RootElement.TryGetProperty("layers", out var layers) && layers.ValueKind is JsonValueKind.Array)
        {
            foreach (var layer in layers.EnumerateArray())
            {
                if (
                    Text(layer, "mediaType") is ChartType or OldChartType
                    && Digest().Match(Text(layer, "digest")) is { Success: true } digest
                )
                {
                    return digest.Groups[1].Value;
                }
            }
        }

        throw Invalid("what it has under that tag is not a Helm chart");
    }

    private Uri Api(string rest) => new(registry, $"/v2/{path}/{rest}");

    /// <summary>The next page of a list, on the same server: Link: &lt;/v2/…?last=…&gt;; rel="next".</summary>
    private Uri? Next(HelmAnswer answer)
    {
        if (
            !answer.Headers.TryGetValues("Link", out var links)
            || NextLink().Match(string.Join(',', links)) is not { Success: true } match
        )
        {
            return null;
        }

        return
            Uri.TryCreate(answer.Url, match.Groups[1].Value, out var next)
            && next.GetLeftPart(UriPartial.Authority) == registry.GetLeftPart(UriPartial.Authority)
            ? next
            : throw Invalid("its list of tags goes on at another server");
    }

    private async Task<HelmAnswer> GetAsync(Uri url, string accept, string what, int most, CancellationToken token)
    {
        var get = new HelmGet(repository, url, what, most) { Accept = accept, Token = _token };
        var answer = await http.GetAsync(get, token).ConfigureAwait(false);
        if (answer.Status is System.Net.HttpStatusCode.Unauthorized && _token.Length is 0)
        {
            _token = await AnonymousAsync(answer, token).ConfigureAwait(false);
            answer = await http.GetAsync(get with { Token = _token }, token).ConfigureAwait(false);
        }

        return answer.Refused ? throw HelmChartDownloader.Login(answer) : answer;
    }

    /// <summary>
    /// A token for anybody, from the service the registry names (WWW-Authenticate: Bearer realm=…). A registry that
    /// wants another kind of login, or a service that gives no such token, asks for a login.
    /// </summary>
    private async Task<string> AnonymousAsync(HelmAnswer refusal, CancellationToken token)
    {
        var challenge = refusal
            .Headers.WwwAuthenticate.FirstOrDefault(one =>
                one.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            )
            ?.Parameter;
        if (
            challenge is null
            || !Uri.TryCreate(Parameter(challenge, "realm"), UriKind.Absolute, out var realm)
            || realm.Scheme is not "https"
            || !refusal.Url.Host.Equals(registry.Host, StringComparison.OrdinalIgnoreCase)
        )
        {
            throw HelmChartDownloader.Login(refusal);
        }

        var service = Parameter(challenge, "service");
        var query =
            (realm.Query.Length > 1 ? realm.Query[1..] + "&" : "")
            + (service.Length > 0 ? "service=" + Uri.EscapeDataString(service) + "&" : "")
            + "scope="
            + Uri.EscapeDataString($"repository:{path}:pull");
        var url = new UriBuilder(realm) { Query = query, Fragment = "" }.Uri;
        var answer = await http.GetAsync(new(repository, url, "the registry's token", 1024 * 1024), token)
            .ConfigureAwait(false);
        if (!answer.Found)
        {
            throw HelmChartDownloader.Login(refusal);
        }

        using var document = Json(answer, "the registry's token");
        var text = Text(document.RootElement, "token") is { Length: > 0 } given
            ? given
            : Text(document.RootElement, "access_token");
        return Bearer().IsMatch(text) ? text : throw HelmChartDownloader.Login(refusal);
    }

    private static string Parameter(string challenge, string name)
    {
        var found = ChallengeParameter()
            .Matches(challenge)
            .Select(match => match.Groups)
            .FirstOrDefault(groups => groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase));
        return found?[2].Value ?? "";
    }

    private static JsonDocument Json(HelmAnswer answer, string what)
    {
        try
        {
            var document = JsonDocument.Parse(answer.Body);
            if (document.RootElement.ValueKind is JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
            // what it says instead does not matter
        }

        throw Invalid(string.Create(CultureInfo.InvariantCulture, $"{what} is not what an OCI registry answers"));
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind is JsonValueKind.Object
        && item.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.String
            ? value.GetString()!
            : "";

    private static PackageSourceException Invalid(string message) =>
        new("invalid", message, "check that the repository in Chart.yaml is an OCI registry with this chart");

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"^sha256:([0-9a-f]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();

    [GeneratedRegex(@"^[A-Za-z0-9._~+/=-]{1,16384}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    [GeneratedRegex("([A-Za-z_]+)=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeParameter();

    [GeneratedRegex("<([^<>]+)>\\s*;\\s*rel=\"?next\"?", RegexOptions.CultureInvariant)]
    private static partial Regex NextLink();
}
