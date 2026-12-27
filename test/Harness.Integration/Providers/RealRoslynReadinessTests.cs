using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Projects;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The pinned Roslyn-Backed-MCP's readiness verdicts as harness shows them (TASK-0325): a restored project is ready, a
/// package that cannot be restored needs a restore and an analyzer that was not built needs a build, both warnings
/// with the server's hint as the fix. Runs the real server through dnx (it downloads it from nuget.org), so only with
/// HARNESS_REAL_ROSLYN=1.
/// </summary>
public sealed class RealRoslynReadinessTests
{
    private const string Name = "roslyn-backed-mcp";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("", "ready", "ok", null)]
    [InlineData(
        """<PackageReference Include="Harness.Not.There" Version="1.0.0" />""",
        "restore-needed",
        "warn",
        "dotnet restore"
    )]
    [InlineData("""<Analyzer Include="missing/Not.Built.dll" />""", "build-needed", "warn", "build")]
    public async Task ThePinnedServersVerdictIsShownWithItsLevelAndFix(
        string item,
        string verdict,
        string level,
        string? fix
    )
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HARNESS_REAL_ROSLYN") is "1",
            "Set HARNESS_REAL_ROSLYN=1 to run Roslyn-Backed-MCP through dnx (it is downloaded from nuget.org)."
        );
        using var repository = new ProviderFixture();
        repository.Write("Samples.slnx", """<Solution><Project Path="src/Samples.csproj" /></Solution>""");
        Directory.CreateDirectory(Path.Combine(repository.Root, "src", "feed"));
        repository.Write(
            "src/nuget.config",
            """<configuration><packageSources><clear /><add key="empty" value="feed" /></packageSources></configuration>"""
        );
        repository.Write(
            "src/Samples.csproj",
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>{item}</ItemGroup>
            </Project>
            """
        );
        repository.Write("src/Sample.cs", "namespace Samples; public class Sample { }");
        var store = new ProviderWorkspaces(Path.Combine(repository.Root, "workspaces"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            ConfigurationLoader.PackDefaults(Name)! with
            {
                Shared = false,
            },
            repository.Root,
            new ProviderProcessFactory(),
            workspaces: store
        );

        await ((IProviderWarmup)provider).WarmAsync(Token);

        var view = ProviderWorkspaceState.Describe(Name, store.Read(Name, repository.Root), _ => true);
        (view.State, view.Level).Should().Be((verdict, level), view.Detail);
        if (fix is null)
        {
            view.Health().Fix.Should().BeNull();
        }
        else
        {
            view.Health().Fix.Should().Contain(fix);
        }
    }
}
