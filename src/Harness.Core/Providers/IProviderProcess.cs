namespace Harness.Core.Providers;

public sealed record ProviderProcessOptions(string Command, IReadOnlyList<string> Arguments)
{
    /// <summary>Allows an explicitly detached child to outlive this process; ordinary providers keep this disabled.</summary>
    public bool AllowDetachedChildren { get; init; }
    public string WorkingDirectory { get; init; } = "";
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();

    /// <summary>
    /// Set for a server shared across harness processes: a factory that can share it connects to the one server for
    /// <see cref="SharedServerOptions.Key"/>, starting it when none runs; one that cannot starts the process itself.
    /// </summary>
    public SharedServerOptions? Shared { get; init; }
}

/// <summary>How a shared MCP server is identified and kept.</summary>
/// <param name="Key">32 lowercase hex digits naming the server: the provider, its command line and the project root.</param>
/// <param name="Provider">The provider's name, for listings.</param>
/// <param name="Root">The project root, for listings.</param>
public sealed record SharedServerOptions(string Key, string Provider, string Root)
{
    /// <summary>A tool whose successful answer the server keeps per argument set while its process lives.</summary>
    public string LoadTool { get; init; } = "";

    /// <summary>The server stops after this long without a call.</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromHours(2);

    /// <summary>The server process is restarted when its working set passes this many bytes; 0 means no bound.</summary>
    public long MemoryLimit { get; init; }
}

/// <summary>Owns redirected pipes and the child's OS containment group, including its descendants.</summary>
public interface IProviderProcess : IAsyncDisposable
{
    int Id { get; }
    Stream Input { get; }
    Stream Output { get; }
    Stream Error { get; }
    Task<int> Completion { get; }
    void KillTree();
}

public interface IProviderProcessFactory
{
    IProviderProcess Start(ProviderProcessOptions options);
}

/// <summary>A process factory that can tell whether a shared server already runs, without starting one.</summary>
public interface ISharedServerProbe
{
    bool IsRunning(string key);

    /// <summary>Shared options connect to a broker; false when the factory starts every process itself.</summary>
    bool Shares => true;
}
