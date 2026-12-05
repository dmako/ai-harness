using System.Runtime.InteropServices;

namespace Harness.Infrastructure.Updates;

/// <summary>
/// The runtime a release archive is for, named as scripts/publish_release.py names them: windows-amd64 (win-x64),
/// linux-amd64 (linux-x64), linux-arm64 and darwin-arm64 (osx-arm64). The release uploads the main archive as
/// harness-VERSION-OS-ARCH, the desktop app's as harness-ui-app-VERSION-OS-ARCH (.zip on Windows, .tar.gz
/// elsewhere) and SHA256SUMS over them; VERSION is the tag without its v.
/// </summary>
public sealed record UpdateTarget(string Os, string Architecture)
{
    public const string SumsName = "SHA256SUMS";
    private const string AppPrefix = "harness-ui-app-";
    private const string DeveloperPrefix = "harness-devtools-";

    /// <summary>This process's runtime, or null on one harness does not release for.</summary>
    public static UpdateTarget? Current { get; } = FromRuntime();

    public bool Windows => Os is "windows";
    public string Extension => Windows ? ".zip" : ".tar.gz";

    /// <summary>harness.exe on Windows, harness elsewhere.</summary>
    public string Executable(string name) => Windows ? name + ".exe" : name;

    /// <summary>A .NET runtime identifier as the release workflow builds it (win-x64, linux-arm64, ...).</summary>
    public static UpdateTarget? FromRid(string rid) =>
        rid switch
        {
            "win-x64" => new("windows", "amd64"),
            "linux-x64" => new("linux", "amd64"),
            "linux-arm64" => new("linux", "arm64"),
            "osx-arm64" => new("darwin", "arm64"),
            _ => null,
        };

    /// <summary>The main archive (harness, harness-graphify, harness-agents) of the release for this runtime.</summary>
    public GithubAsset? MainArchive(GithubRelease release) => Find(release, "harness-");

    /// <summary>The desktop app's archive (harness-ui-app) of the release for this runtime.</summary>
    public GithubAsset? AppArchive(GithubRelease release) => Find(release, AppPrefix);

    public static GithubAsset? Sums(GithubRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return release.Assets.FirstOrDefault(a => a.Name == SumsName);
    }

    /// <summary>
    /// The asset named prefix + the tag's version + -OS-ARCH + extension, or else the only other one with that prefix
    /// and runtime (a tag spelled differently from the archive's version); the main prefix never matches the
    /// developer or app archives.
    /// </summary>
    private GithubAsset? Find(GithubRelease release, string prefix)
    {
        ArgumentNullException.ThrowIfNull(release);
        var suffix = "-" + Os + "-" + Architecture + Extension;
        var version = release.TagName.StartsWith('v', StringComparison.Ordinal)
            ? release.TagName[1..]
            : release.TagName;
        var exact = release.Assets.FirstOrDefault(a => a.Name == prefix + version + suffix);
        if (exact is not null)
        {
            return exact;
        }
        var candidates = release
            .Assets.Where(a =>
                a.Name.StartsWith(prefix, StringComparison.Ordinal)
                && a.Name.EndsWith(suffix, StringComparison.Ordinal)
                && (
                    prefix is AppPrefix
                    || !a.Name.StartsWith(AppPrefix, StringComparison.Ordinal)
                        && !a.Name.StartsWith(DeveloperPrefix, StringComparison.Ordinal)
                )
            )
            .ToList();
        return candidates.Count is 1 ? candidates[0] : null;
    }

    private static UpdateTarget? FromRuntime()
    {
        string? os = null;
        if (OperatingSystem.IsWindows())
        {
            os = "windows";
        }
        else if (OperatingSystem.IsMacOS())
        {
            os = "darwin";
        }
        else if (OperatingSystem.IsLinux())
        {
            os = "linux";
        }
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "amd64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => null,
        };
        return os is null || architecture is null ? null : new UpdateTarget(os, architecture);
    }

    public override string ToString() => Os + "/" + Architecture;
}
