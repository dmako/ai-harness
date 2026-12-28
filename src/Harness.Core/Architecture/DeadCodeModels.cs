using System.Text.Json.Serialization;
using Harness.Core.Providers;

namespace Harness.Core.Architecture;

/// <summary>What one provider answered about unused symbols, and the state of the files it answered for.</summary>
public sealed record DeadCodeReading
{
    [JsonPropertyName("provider")]
    public string Provider { get; init; } = "";

    /// <summary>
    /// The C# and project files (and how the provider is started) as one hash: the answer stands while it is the same.
    /// </summary>
    [JsonPropertyName("inputs")]
    public string Inputs { get; init; } = "";

    [JsonPropertyName("commit")]
    public string Commit { get; init; } = "";

    [JsonPropertyName("read_at")]
    public string ReadAt { get; init; } = "";

    [JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; init; }

    /// <summary>The symbols as answered: harness decides which are findings each time it takes them.</summary>
    [JsonPropertyName("items")]
    public IReadOnlyList<ProviderItem> Items { get; init; } = [];
}

/// <summary>A project's unused symbols as last read in the background (TASK-0322).</summary>
public sealed record DeadCodeMeasurement
{
    [JsonPropertyName("readings")]
    public IReadOnlyList<DeadCodeReading> Readings { get; init; } = [];

    /// <summary>Why a newer reading is still to come; null when none is.</summary>
    [JsonPropertyName("waiting"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Waiting { get; init; }

    /// <summary>Whether Waiting is an error.</summary>
    [JsonPropertyName("failed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Failed { get; init; }
}
