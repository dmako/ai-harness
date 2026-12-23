using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// Side effects (TASK-0283): the types a sync asks find_type_mutations about, read from source by the position of their
/// names, and the findings and rows made of its mutating members at the levels the configuration gives their scopes.
/// </summary>
public sealed class SideEffectsReaderTests
{
    private static MutatingMember Member(
        string name,
        string[] scopes,
        int callers = 0,
        int later = 0,
        string type = "App.Store",
        int line = 7
    ) => new("App/Store.cs", line, type, name, "Method", scopes, callers, later);

    [Fact]
    public void TypesAreFoundByTheirNamesPositionAndStaticClassesInterfacesAndCommentsAreLeftOut()
    {
        const string Text = """
            namespace App;

            [Serializable]
            public sealed partial class Store : IStore
            {
                private readonly record struct Entry(string Key);
            }

            public static class Paths { }
            internal interface IStore { }
            public enum Kind { A }
            /* public class Hidden
               { } */
            // public class Commented
            public record Answer(string Text);
            struct @Point { }
            """;

        MutationTargets
            .Read("App/Store.cs", Text.Replace("\n", "\r\n", StringComparison.Ordinal))
            .Should()
            .Equal(
                new MutationTarget("App/Store.cs", 4, 29, "Store"),
                new MutationTarget("App/Store.cs", 6, 36, "Entry"),
                new MutationTarget("App/Store.cs", 15, 15, "Answer"),
                new MutationTarget("App/Store.cs", 16, 8, "Point")
            );
        MutationTargets.Reads("src/App/Store.cs").Should().BeTrue();
        MutationTargets.Reads("src/App/Store.ts").Should().BeFalse();
    }

    [Fact]
    public void LevelsAreTheHighestOfTheScopesAndFieldWritesAreOffByDefault()
    {
        var levels = new MutationsConfiguration();
        levels.LevelOf([MutationScopes.Field, MutationScopes.Collection]).Should().BeNull();
        levels.LevelOf([MutationScopes.Field, MutationScopes.IO]).Should().Be("info");
        (levels with { Network = "problem" })
            .LevelOf([MutationScopes.IO, MutationScopes.Network])
            .Should()
            .Be("problem");
        (levels with { Field = "warn" }).LevelOf([MutationScopes.Field]).Should().Be("warn");
    }

    [Fact]
    public void EachMemberWithALevelIsOneFindingSayingWhatItWritesAndWhoCallsIt()
    {
        MutatingMember[] members =
        [
            Member("Name", [MutationScopes.Field], callers: 3, later: 3, line: 5),
            Member("Save", [MutationScopes.IO], callers: 1, later: 1),
            Member("Send", [MutationScopes.Network, MutationScopes.Process], type: "App.Client", line: 12),
        ];

        var findings = SideEffectsReader.Findings(members, new MutationsConfiguration { Network = "warn" });

        findings
            .Select(finding => finding.Title)
            .Should()
            .Equal("Client.Send writes to the network and other processes", "Store.Save writes to files");
        var save = findings[1];
        save.Kind.Should().Be(SideEffectsReader.Kind);
        save.Level.Should().Be("info");
        save.Key.Should().Contain("App/Store.cs#Store.Save");
        save.Why.Should().Contain("One place outside its type calls it.");
        save.Evidence.Should().Contain("App/Store.cs:7 (Store.Save)");
        findings[0].Why.Should().Contain("Nothing outside");
        SideEffectsReader
            .Rows(members, new MutationsConfiguration())
            .Select(row => (row.Member.Name, row.Level))
            .Should()
            .Equal(("Save", "info"), ("Send", "info"), ("Name", null));
    }
}
