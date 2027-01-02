using System.Text.RegularExpressions;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Providers.Registry;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The caller counts of side effects follow the other files (TASK-0338): a changed file has the types it may call, or
/// called, asked again and no others; what waits is stored, keeps its last counts and is never taken as current.
/// </summary>
public sealed partial class SideEffectCallersTests : IAsyncDisposable
{
    private const string Store = """
        namespace App;
        public sealed class Store
        {
            public void Save() => System.IO.File.WriteAllText("a", "b");
        }
        """;

    private const string Clock = """
        namespace App;
        public sealed class Clock
        {
            public void Stop() => System.IO.File.Delete("a");
        }
        """;

    private const string Project = """<Project Sdk="Microsoft.NET.Sdk" />""";
    private const string Calls = "public static class First { static void Run(Store store) => store.Save(); }";

    private readonly string _directory = Directory.CreateTempSubdirectory("harness-callers-").FullName;
    private readonly Server _server;

    public SideEffectCallersTests()
    {
        Directory.CreateDirectory(Root);
        _server = new(Root);
        Write("App/App.csproj", Project);
        Write("App/Store.cs", Store);
        Write("App/Clock.cs", Clock);
        Write("App/First.cs", Calls);
    }

    private string Root => Path.Combine(_directory, "repository");
    private MutationStore Stored => new(Path.Combine(_directory, "metrics"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ACallerAddedElsewhereRaisesTheCountAndOneRemovedLowersIt()
    {
        await SyncAndMeasureAsync();
        Rows().Should().Equal(("Store", 1, false), ("Clock", 0, false));

        Write("App/Second.cs", "public static class Second { static void Run(Store store) => store.Save(); }");
        await SyncAsync();
        Rows().Should().Equal([("Store", 1, true), ("Clock", 0, false)], "the last count stands until it is asked");
        (await MeasureAsync()).Should().Equal("Store");
        Rows().Should().Equal(("Store", 2, false), ("Clock", 0, false));

        // the call taken out of a file that stays
        Write("App/Second.cs", "public static class Second { }");
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows().Should().Equal(("Store", 1, false), ("Clock", 0, false));
    }

    [Fact]
    public async Task ADeletedOrRenamedCallerIsCountedAgain()
    {
        Write("App/Second.cs", "public static class Second { static void Run(Store store) => store.Save(); }");
        await SyncAndMeasureAsync();
        Rows()[0].Should().Be(("Store", 2, false));

        File.Delete(At("App/Second.cs"));
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 1, false));

        // renamed, and the call with it gone
        File.Delete(At("App/First.cs"));
        Write("App/Renamed.cs", Calls.Replace("store.Save()", "store.ToString()", StringComparison.Ordinal));
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 0, false));
    }

    [Fact]
    public async Task OnlyTheTypesAChangedFileMayCallAreAskedAgain()
    {
        Write("Other/Other.csproj", Project);
        Write("Other/Free.cs", "public static class Free { }");
        await SyncAndMeasureAsync();

        // names no member, no type
        Write("App/Notes.cs", "public static class Notes { static string Text => \"a\".Trim(); }");
        (await SyncAsync()).Waits.Should().BeFalse();
        (await MeasureAsync()).Should().BeEmpty();

        // a project that does not reference the type's cannot call it
        Write("Other/Free.cs", "public static class Free { static void Run(dynamic store) => store.Save(); }");
        (await SyncAndMeasureAsync()).Should().BeEmpty();

        // until it does: a new reference is a change of its own
        Write(
            "Other/Other.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><ProjectReference Include="..\App\App.csproj" /></ItemGroup>
            </Project>
            """
        );
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 2, false));
    }

    [Fact]
    public async Task AFileCompiledFromAnotherFolderBelongsToBothProjects()
    {
        Write("Shared/Shared.csproj", Project);
        Write("Shared/Linked/Free.cs", "public static class Free { }");
        await SyncAndMeasureAsync();
        const string Calling = "public static class Free { static void Run(Store store) => store.Save(); }";
        Write("Shared/Linked/Free.cs", Calling);
        (await SyncAndMeasureAsync()).Should().BeEmpty();

        Write(
            "App/App.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><Compile Include="../Shared/Linked/*.cs" /></ItemGroup></Project>"""
        );
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 2, false));
    }

    [Fact]
    public async Task ALineThatNamesTheTypeMayDecideWhatAnotherFileCalls()
    {
        Write("App/Factory.cs", "public static class Factory\n{\n    public static Store Create() => null!;\n}\n");
        await SyncAndMeasureAsync();

        Write("App/Factory.cs", "public static class Factory\n{\n    public static object Create() => null!;\n}\n");
        (await SyncAndMeasureAsync()).Should().Equal("Store");

        // other lines of a file that only names it decide nothing
        Write("App/Factory.cs", "public static class Factory\n{\n    public static Store Create() => null!;\n}\n");
        await SyncAndMeasureAsync();
        Write(
            "App/Factory.cs",
            "public static class Factory\n{\n    public static Store Create() => null!;\n}\n// end\n"
        );
        (await SyncAndMeasureAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task WhatWaitsSurvivesFurtherSyncsAndIsNotAskedOnceBackInItsState()
    {
        await SyncAndMeasureAsync();
        var before = Stored.Load()!;

        // a branch: another caller, and the store itself changed
        Write("App/Second.cs", "public static class Second { static void Run(Clock clock) => clock.Stop(); }");
        Write("App/Store.cs", Store + "\n// another\n");
        await SyncAsync();
        var waiting = Stored.Load()!;
        waiting.Complete.Should().BeFalse();
        Rows().Should().BeEquivalentTo([("Store", 1, true), ("Clock", 0, true)], "no row is lost");
        await SyncAsync();
        Stored.Load().Should().BeEquivalentTo(waiting, "a further sync finds the same waiting");

        // back again before anything was asked: the answers are those of this state
        File.Delete(At("App/Second.cs"));
        Write("App/Store.cs", Store);
        (await SyncAsync()).Waits.Should().BeFalse();
        (await MeasureAsync()).Should().BeEmpty();
        Stored.Load()!.Complete.Should().BeTrue();
        Stored.Load()!.MeasuredAt.Should().Be(before.MeasuredAt, "nothing was asked");
    }

    [Fact]
    public async Task ASyncDuringTheAskingKeepsTheAnswersAndOnlyWhatItAffectsIsAskedAgain()
    {
        await SyncAndMeasureAsync();
        Write(
            "App/Second.cs",
            "public static class Second { static void Run(Store store, Clock clock) { store.Save(); clock.Stop(); } }"
        );
        await SyncAsync();
        var part = (await PartAsync())!;
        part.Questions.Should().HaveCount(2);
        (await part.Questions[0](Token)).Should().BeTrue();
        part.Save(MeasureQuestions.UnderWay, false);

        // another caller of the clock comes while the store is still to be asked
        Write("App/Third.cs", "public static class Third { static void Run(Clock clock) => clock.Stop(); }");
        (await SyncAsync()).Waits.Should().BeTrue();
        (await part.Questions[1](Token)).Should().BeTrue();
        part.Save(null, false);

        Rows().Should().Equal(("Store", 2, false), ("Clock", 1, true));
        (await MeasureAsync()).Should().Equal(["Clock"], "the store's answer is current");
        Rows().Should().Equal(("Store", 2, false), ("Clock", 2, false));
    }

    [Theory]
    [InlineData("App/First.cs")]
    [InlineData("App/New.cs")]
    [InlineData("App/Deep/Down/New.cs")]
    public async Task AnAnswerGivenWhileACallerChangedIsNotTakenAsCurrentEvenBackInTheOldState(string file)
    {
        await SyncAndMeasureAsync();
        Write("App/Second.cs", "public static class Second { static void Run(Store store) => store.Save(); }");
        await SyncAsync();
        var part = (await PartAsync())!;
        var old = File.Exists(At(file)) ? await File.ReadAllTextAsync(At(file), Token) : null;
        // the server answers about a file as it is for a moment only
        Write(
            file,
            "public static class Moment { static void Run(Store store) { store.Save(); store.Save(); store.Save(); } }"
        );
        (await part.Questions.Single()(Token)).Should().BeTrue();
        if (old is null)
        {
            File.Delete(At(file));
        }
        else
        {
            Write(file, old);
        }

        part.Save(null, false);

        Rows()[0].Updating.Should().BeTrue("the answer counted what is not there");
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 2, false));
    }

    [Fact]
    public async Task ABuildOutputFolderMadeWhileAskingLeavesTheAnswersCurrent()
    {
        await SyncAsync();
        var part = (await PartAsync())!;
        foreach (var question in part.Questions)
        {
            (await question(Token)).Should().BeTrue();
        }

        // the server's first load of a fresh clone does this
        Directory.CreateDirectory(At("App/bin"));
        Directory.SetLastWriteTimeUtc(At("App"), _time.AddYears(1));
        part.Save(null, false);

        Stored.Load()!.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task ATypesOwnFileChangedWhileItIsAskedWaitsWithItsLastAnswer()
    {
        await SyncAndMeasureAsync();
        Write("App/Store.cs", Store + "\n// one\n");
        await SyncAsync();
        var part = (await PartAsync())!;
        Write("App/Store.cs", "\n\n" + Store);
        (await part.Questions.Single()(Token)).Should().BeTrue();
        part.Save(null, false);

        Rows().Should().BeEquivalentTo([("Store", 1, true), ("Clock", 0, false)]);
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Stored.Load()!.AllMembers().Single(member => member.Name is "Save").Line.Should().Be(6);
    }

    [Fact]
    public async Task APartialTypeIsAskedOnceAndItsFilesAgree()
    {
        const string Half =
            "namespace App;\npublic partial class Store\n{\n    public void Save() => System.IO.File.Delete(\"a\");\n}\n";
        Write("App/Store.cs", Half);
        Write("App/Store.More.cs", Half.Replace("Save", "Load", StringComparison.Ordinal));
        await SyncAndMeasureAsync();

        Write("App/First.cs", Calls + "\n// again\n");
        (await SyncAndMeasureAsync()).Should().Equal(["Store"], "one answer has the members of both files");
        Stored.Load()!.Complete.Should().BeTrue();

        // one half written: its lines move in the answers of both
        Write("App/Store.More.cs", "\n\n" + Half.Replace("Save", "Load", StringComparison.Ordinal));
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Stored.Load()!.Complete.Should().BeTrue();
        Members().Should().Equal(("Load", "App/Store.More.cs", 6), ("Save", "App/Store.cs", 4));

        // one half gone: the other says so
        File.Delete(At("App/Store.More.cs"));
        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Members().Should().Equal(("Save", "App/Store.cs", 4));

        IEnumerable<(string, string, int)> Members() =>
            Stored
                .Load()!
                .AllMembers()
                .Where(member => member.Type == "App.Store")
                .Select(member => (member.Name, member.Path, member.Line))
                .Order();
    }

    [Fact]
    public async Task AnswersStoredByAnOlderHarnessAreShownUntilTheTypesWithMembersAreCountedOnce()
    {
        Write("App/Plain.cs", "namespace App;\npublic class Plain { }\n");
        await SyncAndMeasureAsync();
        var known = Stored.Load()!;
        // as 0.24 wrote it: no state of the callers, nothing about what waits
        Stored.Save(
            known with
            {
                Files = known.Files.ToDictionary(file => file.Key, file => file.Value with { Callers = null }),
            }
        );
        (await File.ReadAllTextAsync(Stored.Watched, Token))
            .Should()
            .NotContain("\"callers\":{")
            .And.NotContain("\"waits\"");

        await SyncAsync();
        Rows().Should().Equal(("Store", 1, true), ("Clock", 0, true));
        (await MeasureAsync()).Should().BeEquivalentTo(["Store", "Clock"], "a type without members has no callers");
        Rows().Should().Equal(("Store", 1, false), ("Clock", 0, false));
    }

    [Fact]
    public async Task TypesOfOneNameInAFileKeepTheirOwnMembers()
    {
        // nested in two types: only the answers tell whose Entry is whose
        const string Entries = """
            namespace App;
            public class Left
            {
                public class Entry
                {
                    public void Open() => System.IO.File.Delete("a");
                }
            }
            public class Right
            {
                public class Entry
                {
                    public void Close() => System.IO.File.Delete("a");
                }
            }
            """;
        _server.Owners["Entry"] = line => line < 9 ? ("App.Left.Entry", "Open") : ("App.Right.Entry", "Close");
        (_server.Owners["Left"], _server.Owners["Right"]) = (_ => ("App.Left", "none"), _ => ("App.Right", "none"));
        Write("App/Entries.cs", Entries);
        await SyncAndMeasureAsync();
        Entry().Should().Equal(("App.Left.Entry", "Open", 0), ("App.Right.Entry", "Close", 0));

        Write("App/Second.cs", "public static class Second { static void Run(Left.Entry entry) => entry.Open(); }");
        (await SyncAndMeasureAsync()).Should().Equal(["Entry", "Entry"], "either may be the one");
        Entry().Should().Equal(("App.Left.Entry", "Open", 1), ("App.Right.Entry", "Close", 0));
        Stored.Load()!.Complete.Should().BeTrue();

        IEnumerable<(string, string, int)> Entry() =>
            Stored
                .Load()!
                .AllMembers()
                .Where(member => member.Path is "App/Entries.cs")
                .Select(member => (member.Type, member.Name, member.Callers))
                .Order();
    }

    [Fact]
    public async Task ATypeTheWorkspaceNoLongerKnowsKeepsItsLastCountAndIsNotAskedForever()
    {
        await SyncAndMeasureAsync();
        _server.Unknown.Add("Store");
        Write("App/Second.cs", "public static class Second { static void Run(Store store) => store.Save(); }");

        (await SyncAndMeasureAsync()).Should().Equal("Store");
        Rows()[0].Should().Be(("Store", 1, false));
        (await SyncAsync()).Waits.Should().BeFalse();
    }

    [Fact]
    public async Task AnotherServerVersionAnswersEverythingAgainWhileTheOldAnswersAreShown()
    {
        await SyncAndMeasureAsync();
        _server.MutationsSource = "roslyn-backed-mcp find_type_mutations next";

        await SyncAsync();
        Rows().Should().BeEquivalentTo([("Store", 1, true), ("Clock", 0, true)]);
        await SyncAsync();
        (await MeasureAsync()).Should().BeEquivalentTo("Store", "Clock");
        Rows().Should().BeEquivalentTo([("Store", 1, false), ("Clock", 0, false)]);
    }

    private string At(string path) => Path.Combine(Root, path);

    /// <summary>Writes a file with a time of its own, and its folder: two writes in a moment are two times.</summary>
    private void Write(string path, string text)
    {
        var file = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        _time = _time.AddSeconds(1);
        File.SetLastWriteTimeUtc(file, _time);
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(file)!, _time);
    }

    private DateTime _time = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private AnalysisRepository Repository() =>
        new(
            Root,
            [
                .. Directory
                    .EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/'))
                    .Order(StringComparer.Ordinal),
            ],
            Token
        );

    private async Task<SideEffectsOutcome> SyncAsync()
    {
        await using var registry = new ProviderRegistry();
        registry.Register(_server);
        return SideEffects.Stored(Stored, registry, Root, "commit", Repository());
    }

    private async Task<MeasurePart?> PartAsync()
    {
        await using var registry = new ProviderRegistry();
        registry.Register(_server);
        return SideEffects.Part(Stored, registry, Root, "commit", Repository());
    }

    /// <summary>Asks what waits, as the background measurer does; the types asked.</summary>
    private async Task<IReadOnlyList<string>> MeasureAsync()
    {
        _server.Asked.Clear();
        if (await PartAsync() is { } part)
        {
            part.Save(MeasureQuestions.UnderWay, false);
            foreach (var question in part.Questions)
            {
                (await question(Token)).Should().BeTrue();
            }

            part.Save(null, false);
        }

        return [.. _server.Asked];
    }

    private async Task<IReadOnlyList<string>> SyncAndMeasureAsync()
    {
        await SyncAsync();
        return await MeasureAsync();
    }

    /// <summary>Type, callers and whether they are being updated; the store first.</summary>
    private (string Type, int Callers, bool Updating)[] Rows() =>
        [
            .. Stored
                .Load()!
                .AllRows()
                .Select(row => (row.Member.Type.Split('.')[^1], row.Member.Callers, row.Updating))
                .OrderByDescending(row => row.Item1, StringComparer.Ordinal),
        ];

    /// <summary>
    /// Answers from the files as they are when asked: a type's members that use File, and as their callers each
    /// <c>store.Save()</c> on a variable named like the type, in projects of any reference.
    /// </summary>
    private sealed partial class Server(string root) : IMutationProvider
    {
        [GeneratedRegex(@"public void (?<name>\w+)\(\) => System\.IO\.File", RegexOptions.ExplicitCapture)]
        private static partial Regex Member { get; }

        public List<string> Asked { get; } = [];
        public HashSet<string> Unknown { get; } = [];

        /// <summary>For a short name several types have: which one is at a line, and its one member.</summary>
        public Dictionary<string, Func<int, (string Type, string Member)>> Owners { get; } = [];
        public string Name => "roslyn-backed-mcp";
        public string MutationsSource { get; set; } = "roslyn-backed-mcp find_type_mutations test";
        public int MutationsBatch => 1;

        public Task<IReadOnlyList<TypeMutations>?> MutationsAsync(
            IReadOnlyList<MutationTarget> types,
            CancellationToken cancellationToken = default
        )
        {
            Asked.AddRange(types.Select(type => type.Name));
            return Task.FromResult<IReadOnlyList<TypeMutations>?>([
                .. types.Where(type => !Unknown.Contains(type.Name)).Select(Answer),
            ]);
        }

        private TypeMutations Answer(MutationTarget type)
        {
            var texts = Directory
                .EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .ToDictionary(file => Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText);
            var declared = $@"\bclass {type.Name}\b";
            var members =
                from file in texts
                where Regex.IsMatch(file.Value, declared)
                from line in file.Value.Split('\n').Index()
                let member = Member.Match(line.Item)
                where member.Success
                let name = member.Groups["name"].Value
                let call = $@"\b(?i:{type.Name})\.{name}\("
                let callers = texts.Values.Sum(text => Regex.Count(text, call))
                select new MutatingMember(
                    file.Key,
                    line.Index + 1,
                    "App." + type.Name,
                    name,
                    "Method",
                    ["IO"],
                    callers,
                    callers
                );
            if (Owners.TryGetValue(type.Name, out var owner))
            {
                var (full, only) = owner(type.Line);
                var own = members.Where(member => member.Name == only).Select(member => member with { Type = full });
                return new(type.Path, full, [.. own], false);
            }

            return new(type.Path, "App." + type.Name, [.. members], false);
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
}
