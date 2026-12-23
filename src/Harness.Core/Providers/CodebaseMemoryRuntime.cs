namespace Harness.Core.Providers;

/// <summary>
/// codebase-memory-mcp next to Codex's sandbox on Windows (TASK-0282): codebase-memory (0.10.8 and later) creates its
/// coordination endpoint under <c>%LOCALAPPDATA%</c> and refuses to start when a folder on that path grants write
/// access to anyone but the user, SYSTEM or Administrators, which Codex's <c>CodexSandboxUsers</c> group has on the
/// profile. Setting <c>CBM_RUNTIME_DIR</c> to an owner-only folder outside the profile works around it. This is the
/// explanation harness gives wherever the failure shows (doctor, harness ui, provider_status, a call's error).
/// </summary>
public static class CodebaseMemoryRuntime
{
    /// <summary>The doctor check's name.</summary>
    public const string Name = "codebase-memory-runtime";

    public const string Variable = "CBM_RUNTIME_DIR";
    public const string CacheVariable = "CBM_CACHE_DIR";
    public const string Issue = "https://github.com/DeusData/codebase-memory-mcp/issues/2023";

    /// <summary>The folder the fix steps suggest.</summary>
    public const string Suggested = @"C:\cbmrt";

    /// <summary>What goes wrong, in one paragraph.</summary>
    public const string Explanation =
        "codebase-memory-mcp (0.10.8 and later) creates its coordination endpoint under %LOCALAPPDATA% and refuses "
        + "to start when a folder on that path grants write access to anyone but you, SYSTEM or Administrators; "
        + "Codex's sandbox grants the local group CodexSandboxUsers (and sometimes AppContainer or orphaned SIDs) "
        + "Modify on your profile and AppData. Set "
        + Variable
        + " to an owner-only folder outside the profile; "
        + CacheVariable
        + " alone does not help, it moves the indexes, not the coordination endpoint (see "
        + Issue
        + ")";

    /// <summary>The PowerShell steps that fix it; harness never runs them (they change ACLs and the environment).</summary>
    public const string Steps =
        "in PowerShell: New-Item -ItemType Directory -Force "
        + Suggested
        + "; icacls "
        + Suggested
        + " /inheritance:r /grant:r \"${env:USERNAME}:(OI)(CI)F\" \"*S-1-5-18:(OI)(CI)F\" \"*S-1-5-32-544:(OI)(CI)F\"; "
        + "[Environment]::SetEnvironmentVariable('"
        + Variable
        + "', '"
        + Suggested
        + "', 'User'); then restart every client that runs codebase-memory (Claude Code, Codex, editors, harness ui). "
        + "The variable must reach every codebase-memory process: a persistent user or machine variable, or the env "
        + "block of each client's MCP entry. See "
        + Issue;

    /// <summary>The hint a failed start or call carries.</summary>
    public const string Hint =
        "codebase-memory cannot start next to Codex's sandbox ACLs: set "
        + Variable
        + " to an owner-only folder outside your profile ("
        + CacheVariable
        + " alone does not help); harness doctor's check "
        + Name
        + " gives the steps, see "
        + Issue;

    /// <summary>Whether a provider's error is codebase-memory refusing its coordination endpoint for ACL reasons.</summary>
    public static bool Recognizes(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        if (message.Contains("secure CLI coordination could not be created", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var grants = message.IndexOf("grants mutation rights", StringComparison.OrdinalIgnoreCase);
        return grants >= 0
            && message.IndexOf("to untrusted identity", grants, StringComparison.OrdinalIgnoreCase) > grants;
    }

    /// <summary>The hint for a provider's error when it is this failure, otherwise <paramref name="fallback"/>.</summary>
    public static string HintFor(string? message, string fallback) => Recognizes(message) ? Hint : fallback;

    /// <summary>A provider's health with the hint as its fix when its detail is this failure.</summary>
    public static ProviderHealth Explain(ProviderHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        return Recognizes(health.Detail) ? health with { Fix = Hint } : health;
    }
}
