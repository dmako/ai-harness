using Harness.Core.Projects;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Graphify;

public sealed record GraphifyInput(bool AtRoot = false, string Path = "", IReadOnlyList<string>? Candidates = null)
{
    public string Describe() =>
        (AtRoot, Path, Candidates?.Count ?? 0) switch
        {
            (true, _, _) => "solution at the repository root",
            (_, { Length: > 0 } path, _) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? "project " + path + " (no solution found)"
                : "solution " + path,
            (_, _, > 0) => "several solutions below the root (" + string.Join(", ", Candidates!) + "); none chosen",
            _ => "no .sln, .slnx or .csproj at the root or two folders below it",
        };
}

public static class GraphifyDiscovery
{
    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string Command()
    {
        var name = OperatingSystem.IsWindows() ? "graphify-csharp.exe" : "graphify-csharp";
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => System.IO.Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
        if (path is not null)
        {
            return System.IO.Path.GetFullPath(path);
        }

        var tool = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet",
            "tools",
            name
        );
        return File.Exists(tool) ? tool : "graphify-csharp";
    }

    public static (string Command, IReadOnlyList<string> Watch) FromConfig(
        IReadOnlyDictionary<string, ProviderConfiguration> providers
    )
    {
        var command = Command();
        if (!providers.TryGetValue("graphify-csharp", out var provider))
        {
            return (command, []);
        }

        var i = 0;
        while (i < provider.Args.Length)
        {
            var argument = provider.Args[i++];
            if (argument is "--")
            {
                return (command, provider.Args[i..]);
            }

            if (argument is "--graphify" && i < provider.Args.Length)
            {
                command = provider.Args[i++];
            }
            else if (argument.StartsWith("--graphify=", StringComparison.Ordinal))
            {
                command = argument["--graphify=".Length..];
            }
        }
        return (command, []);
    }

    public static GraphifyInput FindInput(string root)
    {
        if (SolutionDiscovery.AtRoot(root).Count > 0)
        {
            return new(true);
        }

        var found = SolutionDiscovery.Below(root);
        return found.Count switch
        {
            0 => new(),
            1 => new(Path: found[0]),
            _ => new(Candidates: found),
        };
    }

    public static (IReadOnlyList<string> Arguments, string Description) WatchArguments(
        string root,
        IReadOnlyList<string> arguments
    )
    {
        if (
            arguments.Any(argument =>
                argument is "--input" || argument.StartsWith("--input=", StringComparison.Ordinal)
            )
        )
        {
            return (arguments.ToArray(), "solution from the provider's args");
        }

        var input = FindInput(root);
        if (input.AtRoot)
        {
            return (arguments.ToArray(), input.Describe());
        }

        if (input.Path.Length > 0)
        {
            return (
                [
                    .. arguments,
                    "--input",
                    System.IO.Path.Combine(root, input.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)),
                ],
                input.Describe()
            );
        }

        var hint = input.Candidates is { Count: > 0 }
            ? ": set [providers.graphify-csharp] args = [\"--\", \"--input\", \""
                + input.Candidates[0]
                + "\"] in .harness/config.toml"
            : "";
        throw new InvalidDataException(input.Describe() + hint);
    }

    public static string Canonical(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        try
        {
            return Git.GitRepository.PhysicalDirectory(full);
        }
        catch (IOException)
        {
            return full;
        }
    }
}
