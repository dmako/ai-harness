using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Sync;
using Harness.Providers.Registry;
using Xunit;

namespace Harness.Integration.Sync;

/// <summary>
/// Potential side effects from the mutation provider (TASK-0283): a sync asks about the types of the C# files whose
/// content changed while a server holds the workspace, keeps the others' answers, and turns members writing outside
/// the process into findings at their configured levels.
/// </summary>
public sealed class SideEffectsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASyncAsksTheTypesOfChangedFilesOnlyAndReportsWhatWritesOutside()
    {
        using var fixture = await MutationFixture.CreateAsync();
        await using var provider = new FakeMutator();

        var first = await fixture.SyncAsync(provider);

        first.SideEffects.Should().Be("asked for 2 of 2 C# files (asked 2, kept 0)");
        provider
            .Asked.Select(type => (type.Path, type.Line, type.Column, type.Name))
            .Should()
            .BeEquivalentTo([("App/Store.cs", 3, 21, "Store"), ("Lib/Clock.cs", 2, 14, "Clock")]);
        var stored = fixture.Store.Load()!;
        (stored.Total, stored.Files.Count, stored.Waiting, stored.Commit).Should().Be((2, 2, null, first.State.Commit));
        var save = (await fixture.FindingsAsync()).Should().ContainSingle().Subject;
        (save.Key, save.Level, save.Title)
            .Should()
            .Be(("side-effect:App/Store.cs#Store.Save", "info", "Store.Save writes to files"));
        save.Evidence.Should().Equal("App/Store.cs:7 (Store.Save)");
        save.Source.Tool.Should().Be(SideEffectsReader.Tool);
        save.Why.Should().Contain("One place outside its type calls it.");

        // Only the changed file is asked again; the other keeps its stored answer.
        provider.Asked.Clear();
        fixture.Inner.Write(
            "Lib/Clock.cs",
            "namespace Lib;\npublic class Clock\n{\n    public int Ticks { get; set; }\n}\n"
        );
        await fixture.Inner.CommitAsync("a settable property");
        var second = await fixture.SyncAsync(provider);
        second.SideEffects.Should().Be("asked for 2 of 2 C# files (asked 1, kept 1)");
        provider.Asked.Should().ContainSingle().Which.Path.Should().Be("Lib/Clock.cs");
        (await fixture.FindingsAsync()).Should().ContainSingle("writing a field is not reported by default");
    }

    [Fact]
    public async Task WithoutARunningServerFilesWaitAndAFailureIsTold()
    {
        using var fixture = await MutationFixture.CreateAsync();
        await using var provider = new FakeMutator { Running = false };

        var waiting = await fixture.SyncAsync(provider);

        waiting
            .SideEffects.Should()
            .Be(
                "asked for 0 of 2 C# files (asked 0, kept 0); the rest wait: no running roslyn-backed-mcp server holds the workspace"
            );
        (await fixture.FindingsAsync()).Should().BeEmpty();
        fixture.Store.Load()!.Failed.Should().BeFalse();

        provider.Running = true;
        provider.Failure = new ProviderException(
            "roslyn-backed-mcp",
            "the server does not offer find_type_mutations",
            "find_type_mutations"
        );
        // A sync with nothing new to read leaves its findings as they are: a commit makes the next one ask.
        fixture.Inner.Write("Lib/Clock.cs", "namespace Lib;\npublic class Clock { }\n");
        await fixture.Inner.CommitAsync("another clock");
        var failed = await fixture.SyncAsync(provider);
        failed.SideEffects.Should().Contain("the server does not offer find_type_mutations");
        var stored = fixture.Store.Load()!;
        (stored.Failed, stored.Files.Count).Should().Be((true, 0));
    }

    [Fact]
    public async Task LevelsComeFromTheConfigurationAndOffAsksNothing()
    {
        using var fixture = await MutationFixture.CreateAsync("field = \"warn\"\nio = \"problem\"\n");
        await using var provider = new FakeMutator();
        fixture.Inner.Write(
            "Lib/Clock.cs",
            "namespace Lib;\npublic class Clock\n{\n    public int Ticks { get; set; }\n}\n"
        );
        await fixture.Inner.CommitAsync("a settable property");

        await fixture.SyncAsync(provider);

        (await fixture.FindingsAsync())
            .Select(finding => (finding.Title, finding.Level))
            .Should()
            .Equal(("Store.Save writes to files", "problem"), ("Clock.Ticks writes to its type's fields", "warn"));

        using var off = await MutationFixture.CreateAsync("enabled = false\n");
        await using var unused = new FakeMutator();
        (await off.SyncAsync(unused)).SideEffects.Should().BeEmpty();
        unused.Asked.Should().BeEmpty();
        (await off.FindingsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// A mutation provider answering from the types' source: a method calling File.* writes files (IO, one caller after
    /// construction), a settable property writes a field (no caller).
    /// </summary>
    private sealed class FakeMutator : IMutationProvider
    {
        public List<MutationTarget> Asked { get; } = [];
        public bool Running { get; set; } = true;
        public ProviderException? Failure { get; set; }
        public string Root { get; set; } = "";

        public string Name => "roslyn-backed-mcp";
        public string MutationsSource => "roslyn-backed-mcp find_type_mutations fake";
        public int MutationsBatch => 2;

        public Task<IReadOnlyList<TypeMutations>?> MutationsAsync(
            IReadOnlyList<MutationTarget> types,
            CancellationToken cancellationToken = default
        )
        {
            if (!Running)
            {
                return Task.FromResult<IReadOnlyList<TypeMutations>?>(null);
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            Asked.AddRange(types);
            return Task.FromResult<IReadOnlyList<TypeMutations>?>(
                types
                    .Select(type =>
                    {
                        var lines = File.ReadAllLines(Path.Combine(Root, type.Path));
                        var members = lines
                            .Select((text, index) => (Text: text, Line: index + 1))
                            .Select(line =>
                            {
                                if (line.Text.Contains("File.", StringComparison.Ordinal))
                                {
                                    return new MutatingMember(
                                        type.Path,
                                        line.Line,
                                        "App." + type.Name,
                                        "Save",
                                        "Method",
                                        ["IO"],
                                        1,
                                        1
                                    );
                                }

                                return line.Text.Contains("{ get; set; }", StringComparison.Ordinal)
                                    ? new MutatingMember(
                                        type.Path,
                                        line.Line,
                                        "Lib." + type.Name,
                                        "Ticks",
                                        "Property",
                                        ["FieldWrite"],
                                        0,
                                        0
                                    )
                                    : null;
                            })
                            .OfType<MutatingMember>()
                            .ToArray();
                        return new TypeMutations(type.Path, "Ns." + type.Name, members, false);
                    })
                    .ToArray()
            );
        }

        public IReadOnlyList<CapabilityInfo> Capabilities() => [];

        public ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderHealth("ok"));

        public Task<ProviderResult> ExecuteAsync(
            ProviderRequest request,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MutationFixture(SyncFixture inner, string projectId) : IDisposable
    {
        public SyncFixture Inner => inner;
        public MutationStore Store => MutationStore.For(inner.Lifecycle.GlobalConfigurationPath, projectId);

        public static async Task<MutationFixture> CreateAsync(string settings = "")
        {
            var inner = await SyncFixture.CreateAsync();
            try
            {
                inner.Write(
                    "Lib/Lib.csproj",
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"
                );
                inner.Write(
                    "App/App.csproj",
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
                        + "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>"
                );
                inner.Write(
                    "Lib/Clock.cs",
                    "namespace Lib;\npublic class Clock\n{\n    public int Tick(int a) => a + 1;\n}\n"
                );
                inner.Write(
                    "App/Store.cs",
                    "namespace App;\n\npublic sealed class Store\n{\n    private readonly string[] _lines = [];\n\n"
                        + "    public void Save(string path) => System.IO.File.WriteAllLines(path, _lines);\n}\n\n"
                        + "public static class Paths\n{\n    public static string Here => \".\";\n}\n"
                );
                inner.Write(".harness/config.toml", "[architecture.mutations]\n" + settings);
                await inner.CommitAsync("projects");
                using var database = inner.Database();
                var id = Harness.Infrastructure.Projects.ProjectStore.Load(database)!.Id;
                return new(inner, id);
            }
            catch
            {
                inner.Dispose();
                throw;
            }
        }

        public async Task<ProjectSyncResult> SyncAsync(FakeMutator provider)
        {
            provider.Root = inner.Root;
            await using var registry = new ProviderRegistry();
            registry.Register(provider);
            return await new ProjectSynchronizer(inner.Lifecycle, providers: registry).RunAsync(
                inner.Root,
                token: Token
            );
        }

        public async Task<IReadOnlyList<Finding>> FindingsAsync()
        {
            using var database = inner.Database();
            var sets = new FindingSets(
                inner.Root,
                projectId,
                database,
                inner.Lifecycle.GlobalConfigurationPath,
                inner.Lifecycle.Registry
            );
            return (await sets.ReadAsync("project", Token))
                .Groups.Single()
                .Findings.Where(finding => finding.Kind == SideEffectsReader.Kind && finding.Status is not "gone")
                .ToArray();
        }

        public void Dispose() => inner.Dispose();
    }
}
