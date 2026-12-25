using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// The repository a dependency names, read from an untrusted <c>Chart.yaml</c>: a classic one over http(s), or an OCI
/// registry. Anything else, and a URL that carries a login, has no <see cref="Url"/>, so nothing can be asked of it.
/// </summary>
/// <param name="Shown">The text as declared without user, password, query and fragment: the only form kept.</param>
/// <param name="Url">What to ask, always http or https; null when harness downloads nothing from it.</param>
/// <param name="Registry">An OCI registry, asked over https.</param>
/// <param name="Problem">Why there is no URL.</param>
internal sealed record HelmSource(string Shown, Uri? Url, bool Registry, HelmDependencyProblem? Problem)
{
    public const string ChartFile = "Chart.yaml";

    /// <summary>What names it: a <c>Chart.yaml</c>, or the application whose chart it is.</summary>
    public string By { get; private init; } = ChartFile;

    private const string Oci = "oci://";

    /// <summary>The host as it is asked (an international name in its ASCII form), with a port that is not the usual one.</summary>
    public string? Host => Url is null ? null : HostOf(Url);

    /// <summary>What the cache knows the repository by; a registry and a web server at one address differ.</summary>
    public string Key => (Registry ? Oci : "") + Url?.AbsoluteUri.TrimEnd('/');

    public static string HostOf(Uri url) =>
        (url.HostNameType is UriHostNameType.IPv6 ? url.Host : url.IdnHost) + (url.IsDefaultPort ? "" : $":{url.Port}");

    public static HelmSource Parse(string repository, string by = ChartFile) => Read(repository, by) with { By = by };

    private static HelmSource Read(string repository, string by)
    {
        var text = repository.Trim();
        var shown = Strip(text);
        if (text.Length is 0)
        {
            return None(
                shown,
                by is ChartFile
                    ? "Chart.yaml names no repository for it, so it can only come from charts/"
                    : $"{by} names no repository for it",
                by is ChartFile
                    ? "add its repository to Chart.yaml, or put the chart into charts/"
                    : $"add its repository to {by}"
            );
        }

        if (text[0] is '@' || text.StartsWith("alias:", StringComparison.OrdinalIgnoreCase))
        {
            return None(
                shown,
                "its repository is a name of helm's own configuration, which harness does not read",
                $"write the repository's URL in {by}"
            );
        }

        var registry = text.StartsWith(Oci, StringComparison.OrdinalIgnoreCase);
        if (
            !Uri.TryCreate(registry ? "https://" + text[Oci.Length..] : text, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https")
            || url.Host.Length is 0
        )
        {
            return text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? None(
                    shown,
                    "its repository is a folder (file://), which is not downloaded",
                    "run helm dependency build, and keep charts/ in Git"
                )
                : None(
                    shown,
                    "harness downloads charts only from http://, https:// and oci:// repositories",
                    $"check the repository in {by}"
                );
        }

        // a login would be sent to whoever the chart names, and could be shown: it is not even kept
        return url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0
            ? None(
                shown,
                "its repository URL carries a login or a query; harness downloads without a login only",
                $"name the repository without them in {by}"
            )
            : new(PackageSourceProblem.Shown(shown), url, registry, null);
    }

    private static HelmSource None(string shown, string reason, string fix) =>
        new(shown, null, false, new("repository", reason, fix));

    /// <summary>
    /// Without what may be a secret, by the text alone: the URL may be one .NET does not read. Whatever stands before
    /// an @ goes, also behind a slash or backslash, as readers of URLs disagree about where the host starts.
    /// </summary>
    internal static string Strip(string text)
    {
        var at = text.LastIndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            var scheme = text.IndexOf("://", StringComparison.Ordinal);
            text = (scheme >= 0 && scheme < at ? text[..(scheme + 3)] : "") + text[(at + 1)..];
        }

        var end = text.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? text : text[..end];
    }
}
