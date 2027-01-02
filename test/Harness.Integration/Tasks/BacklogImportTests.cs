using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Tasks;

public sealed class BacklogImportTests
{
    private const string Seed = """
        version: 1
        blueprints:
          - id: M1
            title: First
          - id: M2
            title: Second
        tasks:
          - id: T-1
            title: One
            blueprint: M1
            acceptance: [build]
          - id: T-2
            title: Two
            blueprint: M2
            depends_on: [T-1]
        """;

    // every kind of change: a task restated with other criteria, one that loses a dependency and so becomes ready,
    // new ones, blueprints restated, moved and added
    private const string Changed = """
        version: 1
        blueprints:
          - id: M2
            title: Second, restated
          - id: M1
            title: First
          - id: M3
            title: Third
        tasks:
          - id: T-1
            title: One, restated
            blueprint: M1
            acceptance: [build, check]
          - id: T-2
            title: Two
            blueprint: M2
          - id: T-3
            title: Three
            blueprint: M3
            depends_on: [T-1]
            acceptance: [ship]
          - id: T-4
            title: Four
            blueprint: M3
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string> Failures =>
        new()
        {
            { Changed + "\n  - id: T-5\n    title: Five\n    depends_on: [T-99]\n", "", "T-5 depends on unknown task" },
            { Changed, FailingOn("tasks", "T-4"), "injected failure" },
            { WithBlueprint("  - id: \"\"\n    title: No id"), "", "blueprint 4: id is required" },
            { WithBlueprint("  - id: M3\n    title: Again"), "", "blueprint M3 is defined twice" },
            { WithBlueprint("  - id: M4\n    color: plaid"), "", "plaid" },
            { Changed, FailingOn("blueprints", "M3"), "injected failure" },
        };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailedImportCommandChangesNothingAndADryRunReportsTheSameError(
        string backlog,
        string fault,
        string message
    )
    {
        using var fixture = await SyncFixture.CreateAsync();
        await SeedAsync(fixture);
        fixture.Write("changed.yaml", backlog);
        if (fault.Length is not 0)
        {
            fixture.Sql(fault);
        }

        using var database = fixture.Database();
        var before = Snapshot(database);
        var file = Path.Combine(fixture.Root, "changed.yaml");

        var dry = await fixture.CliAsync("tasks", "import", file, "--dry-run");
        Snapshot(database).Should().Be(before);
        var real = await fixture.CliAsync("tasks", "import", file);

        real.Code.Should().Be(1, real.Output);
        real.Error.Should().StartWith("harness tasks import: ").And.Contain(message);
        real.Output.Should().BeEmpty();
        dry.Should().Be(real);
        Snapshot(database).Should().Be(before);
    }

    [Theory]
    [InlineData(
        false,
        "Imported changed.yaml: 2 added, 2 updated, 0 unchanged.\nBlueprints added or changed: 2\n"
            + "Updated: T-1, T-2\nReady: T-2, T-4\n",
        "Imported ",
        "Would import "
    )]
    [InlineData(
        true,
        """
        {
          "dry_run": false,
          "added": [
            "T-3",
            "T-4"
          ],
          "updated": [
            "T-1",
            "T-2"
          ],
          "unchanged": 0,
          "orphaned": null,
          "unlocked": [
            "T-2",
            "T-4"
          ],
          "blueprints_changed": 2
        }

        """,
        "\"dry_run\": false",
        "\"dry_run\": true"
    )]
    public async Task ASuccessfulImportCommandReportsWhatItsDryRunReported(
        bool json,
        string expected,
        string realMarker,
        string dryMarker
    )
    {
        using var fixture = await SyncFixture.CreateAsync();
        await SeedAsync(fixture);
        fixture.Write("changed.yaml", Changed);
        using var database = fixture.Database();
        var before = Snapshot(database);
        string[] args =
        [
            "tasks",
            "import",
            // as Git names the folder (macOS: /private/var, not /var), or the file is not one of the project
            Path.Combine(GitRepository.PhysicalDirectory(fixture.Root), "changed.yaml"),
            .. json ? ["--json"] : Array.Empty<string>(),
        ];

        var dry = await fixture.CliAsync([.. args, "--dry-run"]);
        Snapshot(database).Should().Be(before);
        var real = await fixture.CliAsync(args);

        real.Code.Should().Be(0, real.Error);
        dry.Code.Should().Be(0, dry.Error);
        real.Output.ReplaceLineEndings("\n").Should().Be(expected.ReplaceLineEndings("\n"));
        dry.Output.Should().Be(real.Output.Replace(realMarker, dryMarker, StringComparison.Ordinal));
        Snapshot(database).Should().NotBe(before);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void AFailedImportLeavesTheStoreAsItWasForRealAndDryRuns(string backlog, string fault, string message)
    {
        using var store = new SeededStore();
        if (fault.Length is not 0)
        {
            store.Sql(fault);
        }

        var before = Snapshot(store.Database);
        foreach (var dryRun in new[] { true, false })
        {
            FluentActions
                .Invoking(() => store.Tasks.ImportBacklog(BacklogCodec.Parse(backlog), "changed", dryRun, Token))
                .Should()
                .Throw<Exception>()
                .WithMessage("*" + message + "*");
            Snapshot(store.Database).Should().Be(before);
        }
    }

    [Fact]
    public void ADryRunOfABacklogReportsWhatTheImportThenDoes()
    {
        using var store = new SeededStore();
        var before = Snapshot(store.Database);
        var backlog = BacklogCodec.Parse(Changed);

        var dry = store.Tasks.ImportBacklog(backlog, "changed", true, Token);
        Snapshot(store.Database).Should().Be(before);
        var real = store.Tasks.ImportBacklog(backlog, "changed", cancellationToken: Token);

        dry.Should().BeEquivalentTo(real);
        real.Tasks.Added.Should().Equal("T-3", "T-4");
        real.Blueprints.Should().Be(2);
        Snapshot(store.Database).Should().NotBe(before);
    }

    private static string WithBlueprint(string blueprint) =>
        Changed.ReplaceLineEndings("\n").Replace("\ntasks:", "\n" + blueprint + "\ntasks:", StringComparison.Ordinal);

    // a write that fails halfway through the import, after others of the same kind have been written
    private static string FailingOn(string table, string id) =>
        $"CREATE TRIGGER fault BEFORE INSERT ON {table} WHEN NEW.id='{id}' BEGIN SELECT RAISE(ABORT,'injected failure'); END";

    private static async Task SeedAsync(SyncFixture fixture)
    {
        fixture.Write("seed.yaml", Seed);
        var seeded = await fixture.CliAsync("tasks", "import", Path.Combine(fixture.Root, "seed.yaml"));
        seeded.Code.Should().Be(0, seeded.Error);
        using var database = fixture.Database();
        new TaskStore(database).ReorderBlueprints(["M2", "M1"], Token);
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only constant test table queries are used."
    )]
    internal static string Snapshot(HarnessDatabase database)
    {
        using var connection = database.OpenConnection();
        List<object?[]> rows = [];
        foreach (
            var table in new[]
            {
                "tasks",
                "task_acceptance",
                "task_dependencies",
                "task_external_dependencies",
                "task_events",
                "blueprints",
                "blueprint_order",
            }
        )
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM " + table + " ORDER BY 1,2";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount + 1];
                row[0] = table;
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[i + 1] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }
        }

        return JsonSerializer.Serialize(rows);
    }

    private sealed class SeededStore : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("harness-import-test-").FullName;

        public SeededStore()
        {
            Database = HarnessDatabase.Open(Path.Combine(_directory, "h.db"), cancellationToken: Token);
            Tasks = new(Database);
            Tasks.ImportBacklog(BacklogCodec.Parse(Seed), "seed", cancellationToken: Token);
            Tasks.ReorderBlueprints(["M2", "M1"], Token);
        }

        public HarnessDatabase Database { get; }
        public TaskStore Tasks { get; }

        [SuppressMessage(
            "Security",
            "CA2100:Review SQL queries for security vulnerabilities",
            Justification = "Fixture SQL is constant, test-owned fault injection; no external data."
        )]
        public void Sql(string text)
        {
            using var connection = Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        public void Dispose()
        {
            Database.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
