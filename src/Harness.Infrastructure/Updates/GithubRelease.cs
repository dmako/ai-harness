using System.Text.Json.Serialization;

namespace Harness.Infrastructure.Updates;

/// <summary>A release as GitHub's GET /repos/{owner}/{repo}/releases lists it: the parts an update needs.</summary>
public sealed record GithubRelease
{
    public string TagName { get; init; } = "";
    public string? Name { get; init; }
    public bool Draft { get; init; }
    public bool Prerelease { get; init; }
    public Uri? HtmlUrl { get; init; }

    /// <summary>The release notes, Markdown.</summary>
    public string? Body { get; init; }

    public string? PublishedAt { get; init; }
    public IReadOnlyList<GithubAsset> Assets { get; init; } = [];

    /// <summary>The tag as a version (v0.12 is 0.12), or null when it is none.</summary>
    [JsonIgnore]
    public SemanticVersion? Version => SemanticVersion.TryParse(TagName, out var version) ? version : null;
}

/// <summary>A file of a release.</summary>
public sealed record GithubAsset
{
    public string Name { get; init; } = "";
    public Uri? BrowserDownloadUrl { get; init; }
    public long Size { get; init; }
}

/// <summary>The last answer of the release check, kept in the global folder (update-check.json).</summary>
internal sealed record UpdateCache
{
    public DateTimeOffset CheckedAt { get; init; }
    public bool Prerelease { get; init; }
    public GithubRelease? Release { get; init; }
    public string? Error { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    WriteIndented = true
)]
[JsonSerializable(typeof(List<GithubRelease>))]
[JsonSerializable(typeof(UpdateCache))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;
