using Harness.Core.Providers;

namespace Harness.Core.Graphify;

/// <summary>A provider configured to run harness-graphify, the graphify adapter that ships with harness.</summary>
public static class GraphifyAdapter
{
    public const string Command = "harness-graphify";

    /// <summary>
    /// True for a harness-protocol provider whose command is harness-graphify (bare, with .exe or a path). It keeps
    /// its warm watch detached, maintains it itself (sync does not start it) and counts a C# input as C#.
    /// </summary>
    public static bool Runs(ProviderConfiguration provider) =>
        provider.Type is "harness"
        && Path.GetFileNameWithoutExtension(provider.Command.Replace('\\', '/').Split('/')[^1]) is Command;
}
