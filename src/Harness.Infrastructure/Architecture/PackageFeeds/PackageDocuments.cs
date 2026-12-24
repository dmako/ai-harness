using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>One package a source's search service found: its id, latest version, description and downloads.</summary>
public sealed record PackageSearchHit(string Id, string Version, string Description, long Downloads, string Source);

/// <summary>A dependency of a package version: the package and the range it asks for.</summary>
public sealed record PackageDependency(string Id, string Range);

/// <summary>A package version's dependencies for one target framework (empty: any framework).</summary>
public sealed record PackageDependencyGroup(string Framework, IReadOnlyList<PackageDependency> Dependencies);

/// <summary>Why a package version is deprecated, and what to use instead.</summary>
public sealed record PackageDeprecation(IReadOnlyList<string> Reasons, string Message, string Alternate);

/// <summary>What a package version's metadata says (registration catalog entry or .nuspec).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1054:URI-like parameters should not be strings",
    Justification = "The project URL is shown as the package wrote it, which need not be a valid URI."
)]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1056:URI-like properties should not be strings",
    Justification = "The project URL is shown as the package wrote it, which need not be a valid URI."
)]
public sealed record PackageDetails(
    string Id,
    string Version,
    string Description,
    string Authors,
    string License,
    string ProjectUrl,
    string Published,
    bool Listed,
    IReadOnlyList<PackageDependencyGroup> Dependencies,
    PackageDeprecation? Deprecation
);

/// <summary>One page of a registration index: its range, and its versions when the index has them inline.</summary>
public sealed record RegistrationPage(
    string Location,
    string Lower,
    string Upper,
    IReadOnlyList<PackageDetails>? Items
);

/// <summary>
/// The NuGet V3 documents the built-in NuGet provider reads: SearchQueryService answers, registration indexes and
/// pages (RegistrationsBaseUrl), and .nuspec manifests. Unreadable documents are invalid sources.
/// </summary>
public static class PackageDocuments
{
    /// <summary>A search answer ({"data": [{"id", "version", "description", "totalDownloads"}]}).</summary>
    public static IReadOnlyList<PackageSearchHit> ParseSearch(string json, string source)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return
                document.RootElement.ValueKind is JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind is JsonValueKind.Array
                ? data.EnumerateArray()
                    .Where(item => item.ValueKind is JsonValueKind.Object)
                    .Select(item => new PackageSearchHit(
                        Text(item, "id"),
                        Text(item, "version"),
                        Text(item, "description"),
                        item.TryGetProperty("totalDownloads", out var downloads) && downloads.TryGetInt64(out var count)
                            ? count
                            : 0,
                        source
                    ))
                    .Where(hit => hit.Id.Length > 0)
                    .ToArray()
                : [];
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "a search answer is not JSON: " + error.Message);
        }
    }

    /// <summary>A registration index: its pages, each with its versions when they are inline.</summary>
    public static IReadOnlyList<RegistrationPage> ParseRegistrationIndex(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return Items(document.RootElement)
                .Select(page => new RegistrationPage(
                    Text(page, "@id"),
                    Text(page, "lower"),
                    Text(page, "upper"),
                    page.TryGetProperty("items", out var leaves) && leaves.ValueKind is JsonValueKind.Array
                        ? Leaves(leaves)
                        : null
                ))
                .ToArray();
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "a registration index is not JSON: " + error.Message);
        }
    }

    /// <summary>A registration page's versions.</summary>
    public static IReadOnlyList<PackageDetails> ParseRegistrationPage(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return
                document.RootElement.TryGetProperty("items", out var leaves) && leaves.ValueKind is JsonValueKind.Array
                ? Leaves(leaves)
                : [];
        }
        catch (JsonException error)
        {
            throw new PackageSourceException("invalid", "a registration page is not JSON: " + error.Message);
        }
    }

    /// <summary>A .nuspec manifest's metadata (any nuspec namespace).</summary>
    public static PackageDetails? ParseNuspec(string xml)
    {
        try
        {
            var metadata = XDocument.Parse(xml).Root?.Elements().FirstOrDefault(e => e.Name.LocalName is "metadata");
            if (metadata is null)
            {
                return null;
            }

            string Value(string name) =>
                metadata.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
            var license = metadata.Elements().FirstOrDefault(e => e.Name.LocalName is "license");
            var dependencies = metadata.Elements().FirstOrDefault(e => e.Name.LocalName is "dependencies");
            List<PackageDependencyGroup> groups = [];
            if (dependencies is not null)
            {
                var flat = Dependencies(dependencies);
                if (flat.Count > 0)
                {
                    groups.Add(new("", flat));
                }

                groups.AddRange(
                    dependencies
                        .Elements()
                        .Where(e => e.Name.LocalName is "group")
                        .Select(group => new PackageDependencyGroup(
                            (string?)group.Attribute("targetFramework") ?? "",
                            Dependencies(group)
                        ))
                );
            }

            return new(
                Value("id"),
                Value("version"),
                Value("description"),
                Value("authors"),
                license is not null ? license.Value.Trim() : Value("licenseUrl"),
                Value("projectUrl"),
                "",
                true,
                groups,
                null
            );
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static List<PackageDependency> Dependencies(XElement parent) =>
        [
            .. parent
                .Elements()
                .Where(e => e.Name.LocalName is "dependency")
                .Select(e => new PackageDependency(
                    (string?)e.Attribute("id") ?? "",
                    (string?)e.Attribute("version") ?? ""
                ))
                .Where(dependency => dependency.Id.Length > 0),
        ];

    private static JsonElement[] Items(JsonElement root) =>
        root.ValueKind is JsonValueKind.Object
        && root.TryGetProperty("items", out var items)
        && items.ValueKind is JsonValueKind.Array
            ? items.EnumerateArray().Where(item => item.ValueKind is JsonValueKind.Object).ToArray()
            : [];

    private static PackageDetails[] Leaves(JsonElement leaves) =>
        leaves
            .EnumerateArray()
            .Where(leaf => leaf.ValueKind is JsonValueKind.Object)
            .Select(leaf =>
                leaf.TryGetProperty("catalogEntry", out var entry) && entry.ValueKind is JsonValueKind.Object
                    ? Entry(entry)
                    : null
            )
            .OfType<PackageDetails>()
            .ToArray();

    private static PackageDetails Entry(JsonElement entry)
    {
        var license = Text(entry, "licenseExpression");
        PackageDeprecation? deprecation = null;
        if (entry.TryGetProperty("deprecation", out var deprecated) && deprecated.ValueKind is JsonValueKind.Object)
        {
            deprecation = new(
                Strings(deprecated, "reasons"),
                Text(deprecated, "message"),
                deprecated.TryGetProperty("alternatePackage", out var alternate)
                && alternate.ValueKind is JsonValueKind.Object
                    ? (Text(alternate, "id") + " " + Text(alternate, "range")).Trim()
                    : ""
            );
        }

        return new(
            Text(entry, "id"),
            Text(entry, "version"),
            Text(entry, "description"),
            string.Join(", ", Strings(entry, "authors")),
            license.Length > 0 ? license : Text(entry, "licenseUrl"),
            Text(entry, "projectUrl"),
            Text(entry, "published"),
            !entry.TryGetProperty("listed", out var listed) || listed.ValueKind is not JsonValueKind.False,
            entry.TryGetProperty("dependencyGroups", out var groups) && groups.ValueKind is JsonValueKind.Array
                ? groups
                    .EnumerateArray()
                    .Where(group => group.ValueKind is JsonValueKind.Object)
                    .Select(group => new PackageDependencyGroup(
                        Text(group, "targetFramework"),
                        group.TryGetProperty("dependencies", out var list) && list.ValueKind is JsonValueKind.Array
                            ? list.EnumerateArray()
                                .Where(item => item.ValueKind is JsonValueKind.Object)
                                .Select(item => new PackageDependency(Text(item, "id"), Text(item, "range")))
                                .Where(dependency => dependency.Id.Length > 0)
                                .ToArray()
                            : []
                    ))
                    .ToArray()
                : [],
            deprecation
        );
    }

    /// <summary>A string, or a list of strings, as the list (authors is either).</summary>
    private static string[] Strings(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => [value.GetString() ?? ""],
                JsonValueKind.Array => value
                    .EnumerateArray()
                    .Where(entry => entry.ValueKind is JsonValueKind.String)
                    .Select(entry => entry.GetString() ?? "")
                    .ToArray(),
                _ => [],
            }
            : [];

    private static string Text(JsonElement item, string name) =>
        item.ValueKind is JsonValueKind.Object && item.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                _ => "",
            }
            : "";

    /// <summary>The advisories of a version as package_api's info lists them; <paramref name="none"/> without any.</summary>
    internal static void AppendVulnerabilities(
        StringBuilder text,
        IReadOnlyList<PackageVulnerability> vulnerabilities,
        string none
    )
    {
        text.Append("Vulnerabilities:").Append(vulnerabilities.Count is 0 ? none : "").Append('\n');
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
    }

    /// <summary>The line naming a package's versions, oldest first: the newest 30 when there are more.</summary>
    internal static void AppendVersions(StringBuilder text, IReadOnlyList<string> versions) =>
        text.Append("Versions (")
            .Append(versions.Count.ToString(CultureInfo.InvariantCulture))
            .Append(versions.Count > 30 ? ", the newest 30" : "")
            .Append("): ")
            .Append(string.Join(", ", versions.Skip(Math.Max(0, versions.Count - 30))))
            .Append('\n');

    /// <summary>A date as the documents write it, shortened to the day.</summary>
    internal static string Day(string published) =>
        DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : published;
}
