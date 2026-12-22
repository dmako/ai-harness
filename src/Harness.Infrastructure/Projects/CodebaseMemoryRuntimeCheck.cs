using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Projects;

/// <summary>
/// What the codebase-memory-runtime check asks the operating system, so tests decide every case without a real Codex
/// install or ACL changes.
/// </summary>
public interface IRuntimeSecurity
{
    bool IsWindows { get; }

    /// <summary>The variable as a process harness starts inherits it; null or empty when unset.</summary>
    string? Environment(string name);

    /// <summary>Whether a local group of this name exists.</summary>
    bool GroupExists(string name);

    bool DirectoryExists(string path);

    /// <summary>
    /// The principals other than the user, SYSTEM and Administrators that an allow entry of the folder's DACL lets
    /// change it: for the folder itself (<paramref name="ancestor"/> false) any write; for a folder above it only
    /// writing, deleting or replacing its entries and changing its ACL or owner (creating a subfolder is not enough).
    /// </summary>
    IReadOnlyList<string> Writers(string path, bool ancestor);

    /// <summary>%LOCALAPPDATA%, where codebase-memory puts its coordination endpoint by default.</summary>
    string LocalAppData { get; }

    /// <summary>The user's profile folder (%USERPROFILE%).</summary>
    string Profile { get; }
}

/// <summary>
/// The codebase-memory-runtime check (TASK-0282): on Windows next to Codex's sandbox, codebase-memory-mcp refuses to
/// start unless <c>CBM_RUNTIME_DIR</c> names an owner-only folder; see <see cref="CodebaseMemoryRuntime"/>. Skipped
/// (null) off Windows, without an enabled codebase-memory provider, or without Codex's sandbox. No automatic fix: the
/// fix changes ACLs and environment variables.
/// </summary>
public static class CodebaseMemoryRuntimeCheck
{
    /// <summary>The local group Codex's Windows sandbox creates and grants Modify on the profile.</summary>
    public const string SandboxGroup = "CodexSandboxUsers";

    /// <summary>The check for the configured providers, or null when it does not apply.</summary>
    public static HealthCheck? Check(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        IRuntimeSecurity security,
        string root = ""
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(security);
        if (!security.IsWindows || CodebaseMemoryAutoIndex.Find(providers) is not { } found)
        {
            return null;
        }

        try
        {
            return Check(found.Name, found.Provider, security, root);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or IdentityNotMappedException
                        or InvalidOperationException
                        or ArgumentException
            )
        {
            // an ACL or group that cannot be read leaves nothing to say
            return null;
        }
    }

    private static HealthCheck? Check(
        string name,
        ProviderConfiguration provider,
        IRuntimeSecurity security,
        string root
    )
    {
        if (Sandbox(security) is not { } sandbox)
        {
            return null;
        }

        var variable = CodebaseMemoryRuntime.Variable;
        var value = provider.Env.TryGetValue(variable, out var configured)
            ? configured.Replace("{root}", root, StringComparison.Ordinal)
            : security.Environment(variable);
        string problem;
        if (string.IsNullOrWhiteSpace(value))
        {
            problem = $"{variable} is not set";
        }
        else
        {
            var folder = Path.GetFullPath(value.Trim());
            if (!security.DirectoryExists(folder))
            {
                problem = $"{variable} names '{folder}', which does not exist";
            }
            else if (Foreign(folder, security) is { } grant)
            {
                problem = $"{variable} is '{folder}', but '{grant.Folder}' grants write access to {grant.Principal}";
            }
            else
            {
                return new(
                    CodebaseMemoryRuntime.Name,
                    "ok",
                    $"{variable} is '{folder}', a folder only you, SYSTEM and Administrators can change: "
                        + $"codebase-memory starts next to Codex's sandbox (provider {name})"
                );
            }
        }

        return new(
            CodebaseMemoryRuntime.Name,
            "warn",
            $"Codex's sandbox is present ({sandbox}) and {problem}, so codebase-memory (provider {name}) "
                + "cannot start: "
                + CodebaseMemoryRuntime.Explanation,
            CodebaseMemoryRuntime.Steps
        );
    }

    /// <summary>What shows Codex's sandbox: its local group, or a foreign write grant on the %LOCALAPPDATA% chain.</summary>
    private static string? Sandbox(IRuntimeSecurity security)
    {
        if (security.GroupExists(SandboxGroup))
        {
            return $"local group {SandboxGroup}";
        }

        var local = security.LocalAppData;
        var profile = security.Profile;
        if (string.IsNullOrEmpty(local))
        {
            return null;
        }

        var top = string.IsNullOrEmpty(profile) ? "" : Path.TrimEndingDirectorySeparator(profile);
        var ancestor = false;
        for (string? folder = Path.TrimEndingDirectorySeparator(local); folder is { Length: > 0 }; )
        {
            if (security.DirectoryExists(folder) && security.Writers(folder, ancestor) is [var principal, ..])
            {
                return $"'{folder}' grants write access to {principal}";
            }

            // the chain ends at the profile; a %LOCALAPPDATA% outside it is checked alone
            if (
                top.Length is 0
                || folder.Equals(top, StringComparison.OrdinalIgnoreCase)
                || !folder.StartsWith(top, StringComparison.OrdinalIgnoreCase)
            )
            {
                break;
            }

            folder = Path.GetDirectoryName(folder);
            ancestor = true;
        }

        return null;
    }

    /// <summary>The first folder from <paramref name="folder"/> up to its root that grants a foreign principal write access.</summary>
    private static (string Folder, string Principal)? Foreign(string folder, IRuntimeSecurity security)
    {
        var ancestor = false;
        for (string? current = folder; current is { Length: > 0 }; current = Path.GetDirectoryName(current))
        {
            if (security.Writers(current, ancestor) is [var principal, ..])
            {
                return (current, principal);
            }

            ancestor = true;
        }

        return null;
    }
}

/// <summary>The machine's own answers: Windows ACLs, local groups and this process's environment.</summary>
public sealed class RuntimeSecurity : IRuntimeSecurity
{
    public static RuntimeSecurity Current { get; } = new();

    // what lets a principal replace an entry of a folder above, or the folder's ACL or owner (FileSystemRights:
    // WriteData, DeleteSubdirectoriesAndFiles, Delete, ChangePermissions, TakeOwnership)
    private const int AncestorWrite = 0x2 | 0x40 | 0x10000 | 0x40000 | 0x80000;

    // and for the folder itself also AppendData, WriteAttributes and WriteExtendedAttributes
    private const int FolderWrite = AncestorWrite | 0x4 | 0x100 | 0x10;

    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    public bool IsWindows => OperatingSystem.IsWindows();

    public string? Environment(string name) => System.Environment.GetEnvironmentVariable(name);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public string LocalAppData =>
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);

    public string Profile => System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);

    public bool GroupExists(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            new NTAccount(name).Translate(typeof(SecurityIdentifier));
            return true;
        }
        catch (IdentityNotMappedException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> Writers(string path, bool ancestor) =>
        OperatingSystem.IsWindows() ? WindowsWriters(path, ancestor) : [];

    [SupportedOSPlatform("windows")]
    private static List<string> WindowsWriters(string path, bool ancestor)
    {
        var rules = new DirectoryInfo(path)
            .GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(true, true, typeof(SecurityIdentifier));
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        var mask = ancestor ? AncestorWrite : FolderWrite;
        List<string> writers = [];
        foreach (FileSystemAccessRule rule in rules)
        {
            if (
                rule.AccessControlType is not AccessControlType.Allow
                || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                || rule.IdentityReference is not SecurityIdentifier sid
                || Trusted(sid, user)
            )
            {
                continue;
            }

            var rights = (int)rule.FileSystemRights;
            if ((rights & (mask | GenericAll | GenericWrite)) != 0)
            {
                var principal = Display(sid);
                if (!writers.Contains(principal, StringComparer.Ordinal))
                {
                    writers.Add(principal);
                }
            }
        }

        return writers;
    }

    [SupportedOSPlatform("windows")]
    private static bool Trusted(SecurityIdentifier sid, SecurityIdentifier? user) =>
        sid == user
        || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    /// <summary>The account's name, or its SID when it no longer maps to one (an orphaned or AppContainer SID).</summary>
    [SupportedOSPlatform("windows")]
    private static string Display(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
