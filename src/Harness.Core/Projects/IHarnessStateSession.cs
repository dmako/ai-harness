namespace Harness.Core.Projects;

public interface IHarnessStateSession : IAsyncDisposable
{
    Task<IReadOnlyDictionary<string, object?>> DiagnosticsAsync(CancellationToken cancellationToken);
    Task PutAsync(string key, string value, CancellationToken cancellationToken);
    Task<string?> GetAsync(string key, CancellationToken cancellationToken);
}

public sealed record HarnessRuntime(string Version, string Commit, string Runtime, string Platform)
{
    /// <summary>The default of <see cref="ResponseBytes"/>.</summary>
    public const int DefaultResponseBytes = 20_000;

    /// <summary>
    /// The most bytes of JSON a paged MCP list result holds ([mcp] response_bytes); the rest is left to its
    /// next_cursor.
    /// </summary>
    public int ResponseBytes { get; init; } = DefaultResponseBytes;
}
