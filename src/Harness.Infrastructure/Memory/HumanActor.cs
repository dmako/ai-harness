using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Harness.Infrastructure.Git;
using Microsoft.Win32;

namespace Harness.Infrastructure.Memory;

/// <summary>git's user.email and user.name for a repository, "" when unset.</summary>
internal sealed record GitUser(string Email, string Name);

/// <summary>Where <see cref="HumanActor"/> looks, replaceable in tests.</summary>
/// <param name="Git">The git user of a folder; null when it is missing or not in a git repository.</param>
/// <param name="SystemEmail">The signed-in user's email as the operating system knows it; null when it has none.</param>
/// <param name="Account">The operating system account name; "" when unknown.</param>
internal sealed record HumanSources(
    Func<string, CancellationToken, Task<GitUser?>> Git,
    Func<string?> SystemEmail,
    Func<string> Account
);

/// <summary>
/// Who a human's action is recorded as: <c>human:&lt;who&gt;</c>, the same person the same way on every machine where
/// possible (TASK-0233). In this order: git's user.email of the project (a workspace: of its first member that is a
/// git repository), git's user.name, the email the operating system has for the signed-in user (Windows: the work or
/// school account's UPN, else the one Microsoft account signed in), the operating system account
/// (DOMAIN\user on Windows), and plain <c>human</c> as the last resort. Never throws but for cancellation.
/// </summary>
public static class HumanActor
{
    private const string Prefix = "human:";

    private static readonly TimeSpan SystemEmailLifetime = TimeSpan.FromMinutes(5);

    private sealed record SystemEmailRead(string? Email, DateTimeOffset Read);

    private static SystemEmailRead? s_systemEmail;

    /// <summary>The human acting on the project (or worktree) at <paramref name="root"/>.</summary>
    public static Task<string> ForProjectAsync(string root, CancellationToken token = default) =>
        ResolveAsync([root], Default, token);

    /// <summary>The human acting on a workspace: as in its first member (by its root) that is a git repository.</summary>
    public static Task<string> ForWorkspaceAsync(IEnumerable<string> memberRoots, CancellationToken token = default) =>
        ResolveAsync(memberRoots, Default, token);

    /// <summary>The human acting outside any project (user-level knowledge): the operating system's answer.</summary>
    public static string Current() => Outside(Default);

    internal static HumanSources Default { get; } = new(ReadGitAsync, CachedSystemEmail, Account);

    internal static async Task<string> ResolveAsync(
        IEnumerable<string> roots,
        HumanSources sources,
        CancellationToken token
    )
    {
        foreach (var root in roots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            GitUser? user;
            try
            {
                user = await sources.Git(root, token).ConfigureAwait(false);
            }
            catch (Exception error) when (Ignorable(error))
            {
                user = null;
            }

            if (user is null)
            {
                continue; // missing or not in git: the next member may be
            }

            if (IsEmail(user.Email))
            {
                return Prefix + user.Email;
            }

            if (user.Name.Length > 0)
            {
                return Prefix + user.Name;
            }

            break; // the project is in git but git does not know the user
        }

        return Outside(sources);
    }

    private static string Outside(HumanSources sources)
    {
        try
        {
            if (sources.SystemEmail() is { } email && IsEmail(email))
            {
                return Prefix + email;
            }
        }
        catch (Exception error) when (Ignorable(error))
        { /* No email from the operating system: its account name follows. */
        }

        try
        {
            var account = sources.Account();
            return account.Length is 0 ? "human" : Prefix + account;
        }
        catch (Exception error) when (Ignorable(error) || error is SecurityException)
        {
            return "human";
        }
    }

    internal static bool IsEmail(string? text)
    {
        var at = text?.IndexOf('@', StringComparison.Ordinal) ?? -1;
        return at > 0 && at < text!.Length - 1 && !text.Any(char.IsWhiteSpace);
    }

    private static bool Ignorable(Exception error) =>
        error
            is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or InvalidOperationException
                or ExternalException;

    private static async Task<GitUser?> ReadGitAsync(string root, CancellationToken token)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        GitRepository repository;
        try
        {
            repository = await GitRepository.DiscoverAsync(root, token).ConfigureAwait(false);
        }
        catch (NotRepositoryException)
        {
            return null;
        }

        var (email, name) = await repository.UserAsync(token).ConfigureAwait(false);
        return new(email, name);
    }

    /// <summary>The operating system's email, read again after a few minutes (sign-ins change rarely).</summary>
    private static string? CachedSystemEmail()
    {
        var now = DateTimeOffset.UtcNow;
        if (s_systemEmail is { } known && now - known.Read < SystemEmailLifetime)
        {
            return known.Email;
        }

        var email = OperatingSystem.IsWindows() ? WindowsEmail() : null;
        s_systemEmail = new(email, now);
        return email;
    }

    /// <summary>
    /// The work or school account's user principal name (domain or Entra ID joined), else the Microsoft account signed
    /// in to Windows when there is exactly one; null otherwise.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string? WindowsEmail()
    {
        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        if (Native.GetUserNameExW(Native.NameUserPrincipal, buffer, ref size) && size > 0)
        {
            var principal = new string(buffer, 0, (int)Math.Min(size, (uint)buffer.Length)).TrimEnd('\0');
            if (IsEmail(principal))
            {
                return principal;
            }
        }

        try
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\IdentityCRL\UserExtendedProperties"
            );
            var emails = accounts?.GetSubKeyNames().Where(IsEmail).ToArray() ?? [];
            return emails.Length is 1 ? emails[0] : null;
        }
        catch (SecurityException)
        {
            return null;
        }
    }

    /// <summary>The account harness recorded before TASK-0233: DOMAIN\user on Windows, the user name elsewhere.</summary>
    private static string Account()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return Environment.UserName;
    }

    [SuppressMessage(
        "Interoperability",
        "SYSLIB1054:Use LibraryImportAttribute instead of DllImportAttribute to generate P/Invoke marshalling code at compile time",
        Justification = "The repository disallows unsafe code; this bounded Windows ABI declaration uses runtime marshalling."
    )]
    private static class Native
    {
        internal const int NameUserPrincipal = 8;

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetUserNameExW(int format, [Out] char[] name, ref uint size);
    }
}
