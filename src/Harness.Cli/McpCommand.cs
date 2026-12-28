using System.Diagnostics.CodeAnalysis;
using Harness.Core.Projects;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Providers;
using Harness.Infrastructure.Telemetry;
using Harness.Infrastructure.Workspaces;
using Harness.Mcp;
using Harness.Mcp.Workspaces;
using Harness.Providers.Packs;
using Harness.Providers.Registry;
using Microsoft.Extensions.Logging;

namespace Harness.Cli;

internal sealed class McpCommand(
    ProjectLifecycle lifecycle,
    BuildInformation information,
    ILoggerFactory loggerFactory,
    IServiceProvider services
)
{
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "HarnessMcpServer.RunAsync takes ownership of the session and asynchronously disposes it after stopping all requests."
    )]
    public async Task<int> ExecuteAsync(ProjectSettings settings, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(settings.Project))
        {
            throw new DirectoryNotFoundException(
                "Project directory does not exist or is not a directory: " + Path.GetFullPath(settings.Project)
            );
        }

        var location = await lifecycle.LocateAsync(settings.Project, allowNonGit: true, cancellationToken);
        var languages = ProviderRouting.DetectLanguages(location.Root);
        var observations = new Core.Providers.ProviderObservations(
            Core.Providers.ProviderObservations.DirectoryFor(lifecycle.GlobalConfigurationPath)
        );
        var projectNames = new Harness.Providers.Mcp.ProjectNameMemo(
            Harness.Providers.Mcp.ProjectNameMemo.DirectoryFor(lifecycle.GlobalConfigurationPath)
        );
        await using var providers = ConfiguredProviders.Build(
            location.Configuration.Value.Providers,
            location.Root,
            new ProviderProcessFactory(),
            detectedLanguages: languages,
            builtInSearch: true,
            observations: observations,
            workspaces: new Core.Providers.ProviderWorkspaces(
                Core.Providers.ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath)
            ),
            packages: BuiltInPackages.Factory(lifecycle, location.Root, location.Configuration.Value),
            projectNames: projectNames
        );
        providers.Warm(cancellationToken);
        await using var calls = new TelemetryRecorder(
            location.DatabasePath,
            location.Configuration.Value.Storage.BusyTimeoutMs,
            name =>
                providers
                    .Providers()
                    .OfType<Core.Providers.IVersionedProvider>()
                    .FirstOrDefault(p => p is Core.Providers.IProvider provider && provider.Name == name)
                    ?.ServerVersion
                ?? ""
        );
        providers.SetObserver(calls.Observe);
        var runtime = new HarnessRuntime(
            information.Version,
            information.Commit,
            information.Runtime,
            information.Platform
        )
        {
            ResponseBytes = location.Configuration.Value.Mcp.ResponseBytes,
        };
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var session = new HarnessStateSession(location, lifecycle.Registry, runtime, lifecycle.GlobalConfigurationPath)
        {
            ContextObserver = calls,
            ScmProviders = Harness.Cli.Scm.ScmProviders.Registry(
                (services.GetService(typeof(Harness.Cli.Scm.ScmHttpOptions)) as Harness.Cli.Scm.ScmHttpOptions)?.Handler
            ),
        };
        await using var workspace = new WorkspaceTools(
            session,
            membership => new WorkspaceSearchSession(membership, providers, (member, deep) =>
            {
                var configuration = ConfigurationLoader.LoadFiles(
                    lifecycle.GlobalConfigurationPath,
                    ConfigurationPaths.ProjectPath(member.Root)
                );
                return ConfiguredProviders.Build(
                    configuration.Value.Providers,
                    member.Root,
                    new ProviderProcessFactory(),
                    light: !deep,
                    detectedLanguages: deep ? ProviderRouting.DetectLanguages(member.Root) : null,
                    builtInSearch: true,
                    observations: observations,
                    packages: BuiltInPackages.Factory(lifecycle, member.Root, configuration.Value),
                    projectNames: projectNames
                );
            }),
            providers,
            session
        );
        try
        {
            await HarnessMcpServer.RunAsync(
                input,
                output,
                session,
                runtime,
                loggerFactory,
                services,
                providers,
                workspace,
                calls,
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Interrupt and stdin EOF are ordinary stdio server shutdowns.
        }

        return 0;
    }
}
