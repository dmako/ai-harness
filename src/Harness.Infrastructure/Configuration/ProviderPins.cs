using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Configuration;

/// <summary>
/// A provider started through dnx with its package pinned in args (<c>Package@Version</c>, before any <c>--</c>):
/// the provider's table, the package and version, where in args the pin is, and harness's own default version of
/// the package (empty when harness has none).
/// </summary>
public sealed record ProviderPin(string Provider, string Package, string Version, int Index, string Default)
{
    /// <summary>Whether harness pins a newer version of the package than this one.</summary>
    public bool BehindDefault =>
        Default.Length > 0 && NuGetVersion.Parse(Version) is { } version && NuGetVersion.Parse(Default) > version;
}

/// <summary>
/// What bringing one config.toml's provider pins up to date does: the text after it, the pins moved to harness's
/// default (old version to new) and the pins kept because the user chose them, though harness pins a newer one.
/// </summary>
public sealed record ProviderPinUpdate(
    string Text,
    IReadOnlyList<(ProviderPin Pin, string To)> Moved,
    IReadOnlyList<ProviderPin> Kept,
    string Problem = ""
)
{
    public bool Changed => Moved.Count > 0 || DroppedRetired;

    /// <summary>
    /// Whether the file's [providers.nuget] only set up the removed nuget pack and is dropped
    /// (<see cref="RetiredNuGetPack.PackOnly"/>): harness serves package_api itself under that name now.
    /// </summary>
    public bool DroppedRetired { get; init; }

    /// <summary>
    /// What the file's [providers.nuget] still sets for the removed nuget pack, which harness keeps and reports
    /// (<see cref="RetiredNuGetPack.Report"/>); empty for none.
    /// </summary>
    public string Retired { get; init; } = "";
}

/// <summary>
/// The provider packages harness pins (a pack's dnx args, or the command line harness writes for one) and the
/// versions it pinned before, by which a pin harness wrote is told from one the user chose: a pin at an earlier
/// default is moved to the current one, any other pin is the user's and kept.
/// </summary>
public static partial class ProviderPins
{
    /// <summary>
    /// The versions each package was harness's default before the current one. When a pack moves to a new version,
    /// add the one it pinned until then here.
    /// </summary>
    private static readonly Dictionary<string, string[]> Earlier = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Darylmcd.RoslynMcp"] = ["5.3.0", "5.4.1", "5.5.0"],
    };

    [GeneratedRegex(
        @"\A(?<package>[A-Za-z0-9_][A-Za-z0-9_.-]*)@(?<version>[0-9][0-9A-Za-z.+-]*)\z",
        RegexOptions.CultureInvariant,
        1000
    )]
    private static partial Regex PinArgument { get; }

    /// <summary>The packages harness pins and its current version of each.</summary>
    public static IReadOnlyDictionary<string, string> Defaults => LazyDefaults.Value;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> LazyDefaults = new(() =>
    {
        Dictionary<string, string> defaults = new(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in ConfigurationLoader.Packs)
        {
            if (
                ConfigurationLoader.PackDefaults(pack) is { } configuration
                && Find(configuration.Command, configuration.Args) is { } pin
            )
            {
                defaults[pin.Package] = pin.Version;
            }
        }

        return defaults;
    });

    /// <summary>Harness's current version of a package; empty when harness does not pin it.</summary>
    public static string DefaultOf(string package) => Defaults.GetValueOrDefault(package, "");

    /// <summary>Whether a version is one harness pinned before for the package (or pins now).</summary>
    public static bool IsHarnessDefault(string package, string version) =>
        string.Equals(DefaultOf(package), version, StringComparison.OrdinalIgnoreCase)
        || Earlier.GetValueOrDefault(package, []).Contains(version, StringComparer.OrdinalIgnoreCase);

    /// <summary>The pin of a provider as loaded; null when it is not started through dnx with a pinned package.</summary>
    public static ProviderPin? Of(string provider, ProviderConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Find(configuration.Command, configuration.Args) is { } found
            ? new(provider, found.Package, found.Version, found.Index, DefaultOf(found.Package))
            : null;
    }

    /// <summary>The args with the pin at <paramref name="pin"/>'s place naming <paramref name="version"/>.</summary>
    public static IReadOnlyList<string> WithVersion(IReadOnlyList<string> args, ProviderPin pin, string version)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(pin);
        var changed = args.ToArray();
        changed[pin.Index] = pin.Package + "@" + version;
        return changed;
    }

    /// <summary>
    /// Moves each provider pin in one config.toml that harness wrote (an earlier default of its package) to the
    /// current default, line by line through <see cref="ConfigurationExample.SetTable"/>, and lists the pins the user
    /// chose that are behind the default. A text that is not valid TOML is left alone with a Problem.
    /// </summary>
    public static ProviderPinUpdate Update(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<(ProviderPin, string)> moved = [];
        List<ProviderPin> kept = [];
        var retired = RetiredNuGetPack.PackOnly(text);
        var updated = retired ? ConfigurationExample.WithoutTable(text, RetiredNuGetPack.Table) : text;
        foreach (var (name, command, args) in ConfigurationLoader.ProviderArgs(updated))
        {
            if (Find(command, args) is not { } found)
            {
                continue;
            }

            var pin = new ProviderPin(name, found.Package, found.Version, found.Index, DefaultOf(found.Package));
            if (!pin.BehindDefault)
            {
                continue;
            }

            if (!IsHarnessDefault(pin.Package, pin.Version))
            {
                kept.Add(pin);
                continue;
            }

            var change = ConfigurationExample.SetTable(
                updated,
                "providers." + name,
                [("args", TomlValues.Toml(WithVersion(args, pin, pin.Default)))]
            );
            if (change.Problem.Length > 0)
            {
                return new(text, [], [], change.Problem);
            }

            updated = change.Text;
            moved.Add((pin, pin.Default));
        }

        return new(updated, moved, kept) { Retired = RetiredNuGetPack.Report(text) ?? "", DroppedRetired = retired };
    }

    /// <summary>
    /// <see cref="Update(string)"/> for a config.toml on disk, under its lock and against the file as it is, written
    /// unless <paramref name="dryRun"/>; a missing file has no pins.
    /// </summary>
    public static async Task<ProviderPinUpdate> UpdateFileAsync(string path, bool dryRun, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return new("", [], []);
        }

        await using var lease = dryRun
            ? null
            : await Workspaces.AtomicMachineFile.LockAsync(path + ".lock", token).ConfigureAwait(false);
        var (bom, text) = Read(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
        var update = Update(text);
        if (update.Changed && !dryRun)
        {
            await Projects
                .ProjectLifecycle.WriteConfigurationAsync(path, bom + update.Text, token)
                .ConfigureAwait(false);
        }

        return update;
    }

    /// <summary>
    /// Pins a provider of one config.toml to <paramref name="version"/>: its args rewritten in place when the file
    /// sets them, else the pack's args (with the new version) added to its table. Refused with an
    /// <see cref="InvalidOperationException"/> when the provider in that file is not a pinned dnx package or the
    /// change would not load. Answers whether the file changed and the pin before it.
    /// </summary>
    public static async Task<(bool Changed, ProviderPin Pin)> SetVersionAsync(
        string path,
        string provider,
        string version,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(provider);
        if (NuGetVersion.Parse(version) is null)
        {
            throw new InvalidOperationException($"\"{version}\" is not a package version");
        }

        await using var lease = await Workspaces
            .AtomicMachineFile.LockAsync(path + ".lock", token)
            .ConfigureAwait(false);
        var (bom, text) = File.Exists(path)
            ? Read(await File.ReadAllTextAsync(path, token).ConfigureAwait(false))
            : ("", ConfigurationExample.GlobalHeader);
        var loaded = ConfigurationLoader.LoadFiles(path, "", new Dictionary<string, string> { [path] = text });
        if (
            !loaded.Value.Providers.TryGetValue(provider, out var configuration)
            || Of(provider, configuration) is not { } pin
        )
        {
            throw new InvalidOperationException(
                $"[providers.{provider}] in {path} does not pin a package started by dnx"
            );
        }

        var change = ConfigurationExample.SetTable(
            text,
            "providers." + provider,
            [("args", TomlValues.Toml(WithVersion(configuration.Args, pin, version)))]
        );
        if (change.Problem.Length > 0)
        {
            throw new InvalidOperationException($"{path} {change.Problem}");
        }

        if (!change.Changed)
        {
            return (false, pin);
        }

        try
        {
            ConfigurationLoader.LoadFiles(path, "", new Dictionary<string, string> { [path] = change.Text });
        }
        catch (InvalidDataException error)
        {
            throw new InvalidOperationException($"[providers.{provider}] would not load: {error.Message}", error);
        }

        await Projects.ProjectLifecycle.WriteConfigurationAsync(path, bom + change.Text, token).ConfigureAwait(false);
        return (true, pin);
    }

    private static (string Bom, string Text) Read(string content) =>
        content.StartsWith('\uFEFF', StringComparison.Ordinal) ? ("\uFEFF", content[1..]) : ("", content);

    /// <summary>The package pin in a dnx command line: its package, version and index in args.</summary>
    private static (string Package, string Version, int Index)? Find(string command, IReadOnlyList<string> args)
    {
        if (!IsLauncher(command))
        {
            return null;
        }

        for (var index = 0; index < args.Count && args[index] != "--"; index++)
        {
            var match = PinArgument.Match(args[index]);
            if (match.Success)
            {
                return (match.Groups["package"].Value, match.Groups["version"].Value, index);
            }
        }

        return null;
    }

    /// <summary>Whether a command is dnx: by name, or a path to dnx (dnx.cmd, dnx.exe on Windows).</summary>
    private static bool IsLauncher(string command) =>
        command.Length > 0
        && string.Equals(
            Path.GetFileNameWithoutExtension(command.Replace('\\', '/').Split('/')[^1]),
            ConfigurationLoader.LauncherCommand,
            StringComparison.OrdinalIgnoreCase
        );
}
