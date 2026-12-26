namespace Harness.Core.Providers;

public interface IProvider : IAsyncDisposable
{
    string Name { get; }

    // Generic adapters declare capabilities without starting; protocol adapters may handshake lazily.
    IReadOnlyList<CapabilityInfo> Capabilities();
    ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default);
    Task<ProviderResult> ExecuteAsync(ProviderRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Asynchronous warm-up for adapters whose capability declarations require remote discovery.</summary>
public interface IProviderDiscovery
{
    Task DiscoverAsync(CancellationToken cancellationToken = default);
}

public interface IProviderRefresher : IProvider
{
    Task<RefreshResult> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default);
}

public interface IVersionedProvider
{
    string ServerVersion { get; }
}

public sealed class ProviderException(
    string provider,
    string message,
    string tool = "",
    string hint = "",
    Exception? innerException = null
) : Exception(Format(provider, message, tool, hint), innerException)
{
    public ProviderException()
        : this("", "provider failure") { }

    public ProviderException(string message)
        : this("", message) { }

    public ProviderException(string message, Exception innerException)
        : this("", message, innerException: innerException) { }

    public string Provider { get; } = provider;
    public string Detail { get; } = message;
    public string Tool { get; } = tool;
    public string Hint { get; } = hint;

    /// <summary>
    /// The server refused the call because too many came in a while: it answers again once its window has passed, so
    /// nothing is wrong with the question or the server (TASK-0301).
    /// </summary>
    public bool RateLimited { get; init; }

    private static string Format(string provider, string message, string tool, string hint) =>
        $"{provider}{(tool.Length is 0 ? "" : $" ({tool})")}: {message}{(hint.Length is 0 ? "" : " — " + hint)}";
}

public sealed class UnsupportedCapabilityException : Exception
{
    public UnsupportedCapabilityException()
        : base("capability not supported by provider") { }

    public UnsupportedCapabilityException(string message)
        : base(message) { }

    public UnsupportedCapabilityException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>The provider has no index of this repository, so the question was not asked; <see cref="Fix"/> says how to get one.</summary>
public sealed class ProviderNotIndexedException : Exception
{
    public ProviderNotIndexedException()
        : base("not indexed by the provider") { }

    public ProviderNotIndexedException(string message)
        : base(message) { }

    public ProviderNotIndexedException(string message, Exception innerException)
        : base(message, innerException) { }

    /// <summary>How to have the repository indexed; empty when the provider gave none.</summary>
    public string Fix => (InnerException as ProviderException)?.Hint ?? "";
}

/// <summary>
/// A provider that can prepare what its first question needs (a workspace load) before the question arrives: an agent
/// session starts it in the background and never waits for it.
/// </summary>
public interface IProviderWarmup : IProvider
{
    Task WarmAsync(CancellationToken cancellationToken = default);
}

/// <summary>A provider whose server other harness processes share (TASK-0301).</summary>
public interface ISharedProvider : IProvider
{
    /// <summary>The key of the shared server that answers it; empty when it has a server of its own.</summary>
    string SharedKey { get; }
}

/// <summary>
/// A provider, or a registry of them, that starts a stopped shared server and loads its workspace in the background
/// when provider work is likely to come (a sync, any harness MCP call: TASK-0261). The caller never waits for it.
/// </summary>
/// <summary>
/// A provider that reports the calls harness makes on it itself (workspace loads, complexity, overload lookups, walk
/// hops: TASK-0265) as query types named <c>harness:…</c>, apart from the agents' questions.
/// </summary>
public interface IProviderCallSource
{
    void SetCallObserver(Action<ProviderResult, ProviderRequest>? observer);
}

public interface IProviderWake
{
    /// <summary>
    /// Starts the background start and load when a shared server this provider uses is not running and none is under
    /// way; returns at once. True when a wake was started (or, for a registry, at least one).
    /// </summary>
    bool Wake();

    /// <summary>A wake started by <see cref="Wake"/> and not finished yet: completed when there is none.</summary>
    Task Waking { get; }

    /// <summary>
    /// The start of a wake under way: completed once its server runs (its load may go on in the broker), when it
    /// started nothing, or when the start failed; completed when there is none.
    /// </summary>
    Task Started { get; }
}

/// <summary>
/// A provider that measures C# members' exact cyclomatic complexity from the workspace it holds (TASK-0245).
/// </summary>
public interface IComplexityProvider : IProvider
{
    /// <summary>The provider, tool and version that measure: stored values from another source are measured again.</summary>
    string ComplexitySource { get; }

    /// <summary>How many files one question should name.</summary>
    int ComplexityBatch { get; }

    /// <summary>
    /// The members of these files (repository-relative, '/'-separated), with paths in the same form; null when no
    /// workspace is loaded here or held by a running shared server: a measurement never starts a server.
    /// </summary>
    Task<IReadOnlyList<Architecture.MeasuredMember>?> ComplexityAsync(
        IReadOnlyList<string> files,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// A provider that lists C# types' mutating members and their mutation scopes from the workspace it holds (TASK-0283).
/// </summary>
public interface IMutationProvider : IProvider
{
    /// <summary>The provider, tool and version that answer: stored answers from another source are asked again.</summary>
    string MutationsSource { get; }

    /// <summary>How many types are asked at once.</summary>
    int MutationsBatch { get; }

    /// <summary>
    /// Each type's mutating members (paths repository-relative, '/'-separated); a type the workspace does not know is
    /// left out. Null when no workspace is loaded here or held by a running shared server: this never starts a server.
    /// Throws a <see cref="ProviderException"/> when the server does not offer the tool or answers with an error.
    /// </summary>
    Task<IReadOnlyList<Architecture.TypeMutations>?> MutationsAsync(
        IReadOnlyList<Architecture.MutationTarget> types,
        CancellationToken cancellationToken = default
    );
}
