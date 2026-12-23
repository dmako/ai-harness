using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The pinned Roslyn-Backed-MCP lists a sample's mutating members with their mutation scopes (TASK-0283): the types
/// harness reads from source are found by the position of their names, a member writing a file has the IO scope, a
/// settable property FieldWrite, a caller outside the type is counted with its phase, and a static class answers
/// nothing. Runs the real server through dnx (it downloads it from nuget.org), so only with HARNESS_REAL_ROSLYN=1.
/// </summary>
[Collection("Provider processes")]
public sealed class RealRoslynMutationTests
{
    private const string Name = "roslyn-backed-mcp";

    private const string Store = """
        using System.Collections.Generic;
        using System.IO;

        namespace Samples;

        /* a block comment: public class Hidden { } */
        public sealed class Store
        {
            private readonly List<string> _lines = [];

            public string Name { get; set; } = "";

            public void Add(string line) => _lines.Add(line);

            public void Save(string path) => File.WriteAllLines(path, _lines);
        }

        public static class Helpers
        {
            public static int Twice(int value) => value * 2;
        }
        """;

    private const string User = """
        namespace Samples;

        public class User
        {
            public void Run()
            {
                var store = new Store { Name = "a" };
                store.Add("x");
                store.Save("out.txt");
            }
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePinnedServerListsMutatingMembersWithTheirScopesAndCallers()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HARNESS_REAL_ROSLYN") is "1",
            "Set HARNESS_REAL_ROSLYN=1 to run Roslyn-Backed-MCP through dnx (it is downloaded from nuget.org)."
        );
        using var repository = new ProviderFixture();
        Directory.CreateDirectory(Path.Combine(repository.Root, "src"));
        repository.Write("Samples.slnx", """<Solution><Project Path="src/Samples.csproj" /></Solution>""");
        repository.Write(
            "src/Samples.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
            </Project>
            """
        );
        repository.Write("src/Store.cs", Store);
        repository.Write("src/User.cs", User);
        await using var provider = GenericMcpProvider.Build(
            Name,
            ConfigurationLoader.PackDefaults(Name)! with
            {
                Shared = false,
            },
            repository.Root,
            new ProviderProcessFactory()
        );
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var targets = MutationTargets.Read("src/Store.cs", Store);
        targets
            .Select(target => target.Name)
            .Should()
            .Equal(["Store"], "the static class and the comment are not asked");
        var answers = await ((IMutationProvider)provider).MutationsAsync(
            [.. targets, new MutationTarget("src/Store.cs", 1, 1, "Nothing")],
            Token
        );

        answers.Should().NotBeNull("the warm-up loaded the workspace");
        var store = answers.Should().ContainSingle("a position naming no type is left out").Subject;
        (store.Path, store.Type, store.Cut).Should().Be(("src/Store.cs", "Samples.Store", false));
        var save = store.Members.Should().ContainSingle(member => member.Name == "Save").Subject;
        save.Scopes.Should().Contain(MutationScopes.IO);
        (save.Path, save.Kind, save.Callers, save.Later).Should().Be(("src/Store.cs", "Method", 1, 1));
        store.Members.Should().Contain(member => member.Name == "Name" && member.Scopes.Contains(MutationScopes.Field));
        SideEffectsReader
            .Findings(store.Members, new MutationsConfiguration())
            .Should()
            .ContainSingle(finding => finding.Title == "Store.Save writes to files" && finding.Level == "info");
    }
}
