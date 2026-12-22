namespace Harness.Infrastructure.Projects;

/// <summary>What a 'harness doctor --fix' did or would do to the project's .harness/config.toml.</summary>
public sealed record ConfigurationFix(string Path, bool Changed, IReadOnlyList<string> Lines, string Message, bool Ok);
