using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>What one measurement (exact complexity, side effects) still has to ask its provider (TASK-0301).</summary>
public sealed record MeasurePart
{
    /// <summary>What is measured, in words, for the log.</summary>
    public required string What { get; init; }

    /// <summary>The provider that answers.</summary>
    public required IProvider Provider { get; init; }

    /// <summary>How many questions may be under way at once.</summary>
    public required int Width { get; init; }

    /// <summary>
    /// The questions left, one call each: asked in any order, and again after a refusal. False when no server holds the
    /// workspace.
    /// </summary>
    public required IReadOnlyList<Func<CancellationToken, Task<bool>>> Questions { get; init; }

    /// <summary>
    /// Stores the answers so far, with why the rest waits (null when nothing does) and whether that is a failure. Never
    /// called twice at once.
    /// </summary>
    public required Action<string?, bool> Save { get; init; }
}
