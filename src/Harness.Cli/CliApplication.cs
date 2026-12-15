using System.CommandLine;
using Harness.Cli.Hooks;
using Harness.Cli.Memory;
using Harness.Cli.Setup;
using Harness.Cli.Tasks;
using Harness.Cli.Telemetry;
using Harness.Cli.Ui;
using Harness.Cli.Workspaces;
using Harness.Infrastructure.Completion;
using Harness.Infrastructure.Projects;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Harness.Cli;

public static class CliApplication
{
    public static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default
    ) => RunConfiguredAsync(args, stdout, stderr, null, null, cancellationToken);

    internal static async Task<int> RunConfiguredAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Action<HostApplicationBuilder>? configureHost,
        Action<RootCommand, IServiceProvider>? configureCommands,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        if (args.Length >= 2 && args[0] is "hook" or "hooks" && args[1] is "event" or "session")
        {
            using var input = Console.OpenStandardInput();
            return await HookExecution.RunAsync(args, input, stdout, stderr, cancellationToken);
        }
        if (
            args.Length is 2
            && args[0] is "completion"
            && CompletionManager.Shells.Contains(args[1], StringComparer.Ordinal)
        )
        {
            await stdout.WriteAsync(CompletionScripts.For(args[1]), CancellationToken.None);
            return 0;
        }
        var completing = args.Length > 0 && args[0] is "__complete";
        if (completing && args.Length < 2)
        {
            return 2;
        }
        // a running harness cannot delete its own moved-aside executable: the next one does
        Harness.Infrastructure.Updates.UpdateInstaller.CleanAfterUpdate();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        using var loggerProvider = new WriterLoggerProvider(TextWriter.Synchronized(stderr));
        builder.Logging.AddProvider(loggerProvider);
        builder.Services.AddSingleton(BuildInformation.Current());
        builder.Services.AddSingleton(services => new ProjectLifecycle(
            version: services.GetRequiredService<BuildInformation>().Version
        ));
        builder.Services.AddSingleton(new Harness.Infrastructure.Updates.UpdateOptions());
        builder.Services.AddSingleton(stdout);
        builder.Services.AddSingleton(new CliErrorOutput(stderr));
        builder.Services.AddSingleton<MemoryCommandRunner>();
        builder.Services.AddSingleton<TaskCommandRunner>();
        builder.Services.AddSingleton<WorkspaceCommandRunner>();
        builder.Services.AddSingleton(Harness.Cli.Scm.CliInput.Console);
        builder.Services.AddSingleton(new Harness.Cli.Scm.ScmHttpOptions());
        builder.Services.AddSingleton<Harness.Cli.Scm.ScmCommandRunner>();
        builder.Services.AddSingleton<ReportCommandRunner>();
        builder.Services.AddSingleton<ExportCommandRunner>();
        builder.Services.AddSingleton<SessionCommandRunner>();
        builder.Services.AddSingleton(new SetupInvocation(args));
        builder.Services.AddSingleton<SetupTerminal>();
        builder.Services.AddSingleton<SetupCommandRunner>();
        builder.Services.AddSingleton<HookCommandRunner>();
        builder.Services.AddSingleton<UiProjectCatalog>();
        configureHost?.Invoke(builder);
        var host = builder.Build();
        await using var lifetime = new HostLifetime(host);
        var root = CliCommands.Create(host.Services, stdout);
        configureCommands?.Invoke(root, host.Services);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completing)
            {
                CompletionProvider.Write(root, args[1..], stdout);
                return 0;
            }
            var parsed = root.Parse(Normalize(args));
            if (parsed.Errors.Count > 0)
            {
                foreach (var failure in parsed.Errors)
                {
                    await stderr.WriteLineAsync("harness: " + failure.Message, CancellationToken.None);
                }
                return 2;
            }
            var result = await parsed.InvokeAsync(
                new InvocationConfiguration
                {
                    Output = stdout,
                    Error = stderr,
                    EnableDefaultExceptionHandler = false,
                    ProcessTerminationTimeout = null,
                },
                cancellationToken
            );
            return result < 0 ? 2 : result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 130;
        }
        catch (ArgumentException exception)
        {
            await stderr.WriteLineAsync($"harness: {exception.Message}", CancellationToken.None);
            return 2;
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or InvalidDataException
                        or InvalidOperationException
                        or UnauthorizedAccessException
                        or SqliteException
                        or System.Text.Json.JsonException
            )
        {
            await stderr.WriteLineAsync($"harness: {exception.Message}", CancellationToken.None);
            return 1;
        }
    }

    private static string[] Normalize(string[] args)
    {
        if (args.Length == 0)
        {
            return ["--help"];
        }

        var normalized = WithDefaultCommands(WithFormerCommands(NormalizeLegacyFlags(args)));
        return normalized[0] switch
        {
            "-v" or "--version" => ["version", .. normalized[1..]],
            "help" => [.. normalized[1..], "--help"],
            _ => normalized,
        };
    }

    /// <summary>Blueprints were called milestones (TASK-0047): tasks milestones still lists them.</summary>
    private static string[] WithFormerCommands(string[] args) =>
        args.Length > 1 && args[0] is "tasks" or "task" && args[1] is "milestones"
            ? [args[0], "blueprints", .. args[2..]]
            : args;

    /// <summary>A command group named without a subcommand runs its default one.</summary>
    private static string[] WithDefaultCommands(string[] args)
    {
        if (args[0] is "hooks" or "hook" or "completion" && NoSubcommand(args, 1))
        {
            return [args[0], args[0] is "completion" ? "status" : "choose", .. args[1..]];
        }

        if (args[0] is "workspace" or "workspaces" or "projects" or "telemetry" && NoSubcommand(args, 1))
        {
            return [args[0], args[0] is "telemetry" ? "status" : "list", .. args[1..]];
        }

        return args[0] is "providers" ? WithProviderDefaults(args) : args;
    }

    /// <summary>providers defaults to sessions, and providers sessions to list.</summary>
    private static string[] WithProviderDefaults(string[] args)
    {
        if (NoSubcommand(args, 1))
        {
            args = [args[0], "sessions", .. args[1..]];
        }
        return args.Length >= 2 && args[1] is "sessions" && NoSubcommand(args, 2)
            ? [args[0], args[1], "list", .. args[2..]]
            : args;
    }

    /// <summary>Nothing, or an option other than help, follows the command at index.</summary>
    private static bool NoSubcommand(string[] args, int index) =>
        args.Length == index
        || args[index].StartsWith('-', StringComparison.Ordinal) && args[index] is not ("--help" or "-h");

    /// <summary>Single-dash flags of the former CLI, each accepted as its double-dash form.</summary>
    private static readonly string[] LegacyFlagNames =
    [
        "help",
        "endpoint",
        "token",
        "auto",
        "addr",
        "no-open",
        "project",
        "dry-run",
        "json",
        "syncs",
        "full",
        "since",
        "all",
        "days",
        "client",
        "command",
        "remove",
        "delete-data",
        "reason",
        "to",
        "force",
        "status",
        "content",
        "note",
        "supersede",
        "keep-both",
        "blueprint",
        "events",
        "id",
        "prefix",
        "title",
        "discover",
        "clear-title",
        "reset-name",
        "goal",
        "type",
        "priority",
        "depends",
        "accept",
        "scope",
        "kind",
        "shell",
        "lease",
        "summary",
        "commit",
        "acc",
        "acc-all",
        "check",
    ];

    private static readonly Dictionary<string, string> LegacyFlags = CreateLegacyFlags();

    /// <summary>Options whose next argument is their value.</summary>
    private static readonly HashSet<string> ValueOptions =
    [
        "--endpoint",
        "--token",
        "--addr",
        "--kind",
        "--shell",
        "--client",
        "--command",
        "--discover",
        "--project",
        "--syncs",
        "--reason",
        "--to",
        "--status",
        "--content",
        "--note",
        "--supersede",
        "--blueprint",
        "--id",
        "--prefix",
        "--title",
        "--goal",
        "--type",
        "--priority",
        "--depends",
        "--accept",
        "--scope",
        "--lease",
        "--summary",
        "--commit",
        "--acc",
        "--acc-all",
        "--check",
    ];

    private static Dictionary<string, string> CreateLegacyFlags()
    {
        var flags = LegacyFlagNames.ToDictionary(name => "-" + name, name => "--" + name, StringComparer.Ordinal);
        // Blueprints were called milestones (TASK-0047).
        flags["-milestone"] = "--blueprint";
        flags["--milestone"] = "--blueprint";
        return flags;
    }

    private static string[] NormalizeLegacyFlags(string[] args)
    {
        var normalized = (string[])args.Clone();
        var index = 0;
        while (index < normalized.Length && normalized[index] != "--")
        {
            var argument = normalized[index];
            var equals = argument.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? argument : argument[..equals];
            var replacement = LegacyFlags.GetValueOrDefault(name, name);
            normalized[index] = replacement + (equals < 0 ? "" : argument[equals..]);
            // A value is data, even when it resembles another option.
            index += equals < 0 && ValueOptions.Contains(replacement) ? 2 : 1;
        }

        return normalized;
    }

    private sealed class HostLifetime(IHost host) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (host is IAsyncDisposable asynchronous)
            {
                await asynchronous.DisposeAsync();
            }
            else
            {
                host.Dispose();
            }
        }
    }
}
