using System.Globalization;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// A target framework as a package folder (lib/net8.0) or a project (TargetFramework) names it: its family (net for
/// .NET 5 and later and .NET Core, netstandard, netfx for .NET Framework), version and platform (windows in
/// net8.0-windows); unknown for anything else (portable-*, uap, monoandroid).
/// </summary>
public sealed record TargetFramework(string Name, string Family, Version Version, string Platform)
{
    public const string Net = "net";
    public const string Standard = "netstandard";
    public const string Framework = "netfx";
}

/// <summary>
/// Which of a package's target framework folders to read: the one NuGet would give the repository's projects (their
/// TargetFramework and TargetFrameworks), else the newest the package has.
/// </summary>
public static partial class PackageFrameworks
{
    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<]+?)\s*</TargetFrameworks?>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TargetFrameworkElement { get; }

    [GeneratedRegex(
        @"\A(?<family>netcoreapp|netstandard|net)(?<version>[0-9][0-9.]*)(?:-(?<platform>[a-z]+)[0-9.]*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        1000
    )]
    private static partial Regex Moniker { get; }

    private static readonly string[] Skipped = ["bin", "obj", "node_modules", "packages", ".git", ".vs"];

    /// <summary>A target framework moniker, null when it is not one harness can rank.</summary>
    public static TargetFramework? Parse(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var match = Moniker.Match(name.Trim());
        if (!match.Success)
        {
            return null;
        }

        var family = match.Groups["family"].Value.ToUpperInvariant();
        var digits = match.Groups["version"].Value;
        var platform = match.Groups["platform"].Success ? match.Groups["platform"].Value.ToUpperInvariant() : "";
        Version? version;
        if (family is "NET" && !digits.Contains('.', StringComparison.Ordinal))
        {
            // net48, net472, net5 (rare): .NET Framework below 5, .NET from 5
            if (digits.Length > 1 && digits[0] is '4' or '3' or '2' or '1')
            {
                version = new(
                    digits[0] - '0',
                    digits[1] - '0',
                    digits.Length > 2 ? int.Parse(digits[2..], CultureInfo.InvariantCulture) : 0
                );
                return new(name, TargetFramework.Framework, version, platform);
            }

            version = Version.TryParse(digits + ".0", out var parsed) ? parsed : null;
        }
        else
        {
            var text = digits.Contains('.', StringComparison.Ordinal) ? digits : digits + ".0";
            version = Version.TryParse(text, out var parsed) ? parsed : null;
        }

        if (version is null)
        {
            return null;
        }

        return family switch
        {
            "NETSTANDARD" => new(name, TargetFramework.Standard, version, platform),
            "NETCOREAPP" => new(name, TargetFramework.Net, version, platform),
            _ when version.Major >= 5 => new(name, TargetFramework.Net, version, platform),
            _ => new(name, TargetFramework.Framework, version, platform),
        };
    }

    /// <summary>
    /// The target frameworks the repository's projects name (TargetFramework, TargetFrameworks in project files and
    /// Directory.Build.props), up to a few hundred files; build output and dependencies are skipped.
    /// </summary>
    public static IReadOnlyList<TargetFramework> OfRepository(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (
            var file in BuildFiles(root)
                .Where(file =>
                    Project(file)
                    || Path.GetFileName(file).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)
                )
        )
        {
            try
            {
                foreach (Match match in TargetFrameworkElement.Matches(File.ReadAllText(file)))
                {
                    foreach (var part in match.Groups[1].Value.Split(';', StringSplitOptions.TrimEntries))
                    {
                        names.Add(part);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // a file that cannot be read names no framework
            }
        }

        return
        [
            .. names
                .Where(name => !name.Contains('$', StringComparison.Ordinal))
                .Select(Parse)
                .OfType<TargetFramework>(),
        ];
    }

    /// <summary>Whether a file is a .NET project (.csproj, .fsproj, .vbproj).</summary>
    public static bool Project(string file) =>
        Path.GetExtension(file).ToUpperInvariant() is ".CSPROJ" or ".FSPROJ" or ".VBPROJ";

    /// <summary>
    /// The repository's project files and Directory.Build.props files (full paths), up to 400 of them and six folders
    /// deep; build output, dependencies and folders that cannot be read are skipped.
    /// </summary>
    public static IReadOnlyList<string> BuildFiles(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        List<string> found = [];
        Stack<(string Folder, int Depth)> folders = new([(root, 0)]);
        while (folders.Count > 0 && found.Count < 400)
        {
            var (folder, depth) = folders.Pop();
            try
            {
                found.AddRange(
                    Directory
                        .EnumerateFiles(folder)
                        .Where(file =>
                            Project(file)
                            || Path.GetFileName(file)
                                .Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase)
                        )
                );
                if (depth < 6)
                {
                    foreach (
                        var child in Directory
                            .EnumerateDirectories(folder)
                            .Where(child =>
                                !Skipped.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)
                            )
                    )
                    {
                        folders.Push((child, depth + 1));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // a folder that cannot be read holds no project
            }
        }

        return found;
    }

    /// <summary>
    /// The package's framework folder to read: the best one for the first of the repository's frameworks any folder
    /// suits (the nearest version of the same family, then .NET Standard), else the newest folder; null without any.
    /// </summary>
    public static string? Choose(IReadOnlyList<string> folders, IReadOnlyList<TargetFramework> wanted)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(wanted);
        var known = folders
            .Select(folder => (Folder: folder, Framework: Parse(folder)))
            .Where(pair => pair.Framework is not null)
            .Select(pair => (pair.Folder, Framework: pair.Framework!))
            .ToArray();
        foreach (var project in wanted.OrderByDescending(Rank))
        {
            var best = known
                .Where(pair => Compatible(project, pair.Framework))
                .OrderByDescending(pair => pair.Framework.Family == project.Family)
                .ThenByDescending(pair => pair.Framework.Platform.Length > 0)
                .ThenByDescending(pair => pair.Framework.Version)
                .Select(pair => pair.Folder)
                .FirstOrDefault();
            if (best is not null)
            {
                return best;
            }
        }

        return known
                .Where(pair => pair.Framework.Platform.Length is 0)
                .OrderByDescending(pair => Rank(pair.Framework))
                .Select(pair => pair.Folder)
                .FirstOrDefault()
            ?? known.OrderByDescending(pair => Rank(pair.Framework)).Select(pair => pair.Folder).FirstOrDefault()
            ?? folders.Order(StringComparer.OrdinalIgnoreCase).LastOrDefault();
    }

    /// <summary>How new a framework is: .NET above .NET Standard above .NET Framework, then by version.</summary>
    private static double Rank(TargetFramework framework) =>
        framework.Family switch
        {
            TargetFramework.Net => 3000,
            TargetFramework.Standard => 2000,
            _ => 1000,
        }
        + framework.Version.Major * 10
        + framework.Version.Minor;

    /// <summary>Whether a project of one framework can use a package folder of another.</summary>
    private static bool Compatible(TargetFramework project, TargetFramework package)
    {
        if (package.Platform.Length > 0 && package.Platform != project.Platform)
        {
            return false;
        }

        return (project.Family, package.Family) switch
        {
            (TargetFramework.Net, TargetFramework.Net) => package.Version <= project.Version,
            (TargetFramework.Net, TargetFramework.Standard) => package.Version <= new Version(2, 1),
            (TargetFramework.Standard, TargetFramework.Standard) => package.Version <= project.Version,
            (TargetFramework.Framework, TargetFramework.Framework) => package.Version <= project.Version,
            (TargetFramework.Framework, TargetFramework.Standard) => project.Version >= new Version(4, 6, 1)
                && package.Version <= new Version(2, 0),
            _ => false,
        };
    }
}
