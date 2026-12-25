using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>A chart, or a file of it, that cannot be used, with whose fault it is.</summary>
public sealed class HelmException : Exception
{
    public HelmException() { }

    public HelmException(string message)
        : base(message) { }

    public HelmException(string message, Exception innerException)
        : base(message, innerException) { }

    public HelmException(string kind, string message)
        : base(message) => Kind = kind;

    private HelmException(string kind, string message, Exception inner)
        : base(message, inner) => Kind = kind;

    /// <summary>One of <see cref="HelmFailureKinds"/>.</summary>
    public string Kind { get; } = HelmFailureKinds.Unknown;

    /// <summary>The file it is about, set by whoever knows it first; empty for the chart as a whole.</summary>
    public string File { get; internal set; } = "";

    /// <summary>Whether the message already says where in the templates it went wrong.</summary>
    internal bool Located { get; private init; }

    /// <summary>The text ends in the middle of something, so that any reader of YAML refuses it.</summary>
    internal bool Unfinished { get; init; }

    /// <summary>The same with another message.</summary>
    internal HelmException With(string message) => new(Kind, message, this) { File = File };

    /// <summary>The same with a message that says where it went wrong.</summary>
    internal HelmException At(string message) => new(Kind, message, this) { File = File, Located = true };

    public HelmFailure Failure => new(File, Kind, Message);

    internal static HelmException Chart(string message) => new(HelmFailureKinds.Chart, message);

    internal static HelmException Unknown(string message) => new(HelmFailureKinds.Unknown, message);

    /// <param name="what">What the renderer does not do; the message names it.</param>
    internal static HelmException Unsupported(string what) =>
        new(HelmFailureKinds.Unsupported, $"unsupported by the renderer: {what}");

    internal static HelmException Limit(string message) => new(HelmFailureKinds.Limit, message);
}
