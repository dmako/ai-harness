using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Core.Telemetry;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Harness.Integration.Telemetry;

/// <summary>A provider's call statistics (TASK-0265): results, daily aggregates, per-provider retention, migration.</summary>
public sealed class ProviderStatsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProviderObservation Call(
        DateTimeOffset at,
        string provider,
        string kind,
        int items = 1,
        long ms = 10,
        string error = "",
        bool timeout = false,
        bool truncated = false,
        bool skipped = false
    ) => new(at, provider, kind, "Run", items, 100, ms, timeout, error, truncated, Skipped: skipped);

    [Theory]
    [InlineData("code.callers", 3, false, false, "", "items")]
    [InlineData("code.callers", 20, true, false, "", "truncated")]
    [InlineData("code.callers", 0, false, false, "", "empty")]
    [InlineData("harness:workspace.load", 0, false, false, "", "ok")]
    [InlineData("code.callers", 0, false, false, "symbol 'Run' not found", "not_found")]
    [InlineData("code.callers", 0, false, false, "the server failed", "error")]
    [InlineData("code.callers", 0, false, true, "timed out", "timeout")]
    public void ACallIsClassifiedByHowItTurnedOut(
        string kind,
        int items,
        bool truncated,
        bool timeout,
        string error,
        string expected
    ) => ProviderCallResults.Classify(kind, items, truncated, timeout, error).Should().Be(expected);

    [Fact]
    public void AQuestionHarnessDidNotAskIsSkippedWhateverItsReasonSaysAndTheSameTextOfARealCallIsNot()
    {
        const string Reason = "this repository is not known to cm (/a/not found)";
        ProviderCallResults.Classify("arch.duplicates", 0, false, false, Reason, skipped: true).Should().Be("skipped");
        ProviderCallResults
            .Classify("arch.duplicates", 0, false, false, "provider process exited")
            .Should()
            .Be("error");
        ProviderCallResults
            .Classify("arch.duplicates", 0, false, true, "timed out", skipped: true)
            .Should()
            .Be("timeout", "a call that ran out of time was made");
        ProviderCallResults.All.Should().Contain(ProviderCallResults.Skipped);
        new ProviderResult { Error = new ProviderNotIndexedException("no index") }
            .Skipped.Should()
            .BeTrue();
        new ProviderResult { Error = new IOException("no index") }
            .Skipped.Should()
            .BeFalse();
    }

    [Fact]
    public void SkippedQuestionsCountOnlyAsSkippedInTheStatisticsTheMetricsTheTrendsAndTheDegradedRule()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        var now = DateTimeOffset.UtcNow;
        const string Kind = "harness:sync.arch.dead_code";
        store.RecordProvider(Call(now.AddMinutes(-9), "roslyn", Kind, items: 4, ms: 900), Token);
        store.RecordProvider(Call(now.AddMinutes(-8), "roslyn", Kind, items: 0, ms: 700, error: "exited"), Token);
        for (var i = 0; i < 6; i++)
        {
            store.RecordProvider(
                Call(now.AddMinutes(-i), "roslyn", Kind, items: 0, ms: 0, error: "no server " + i, skipped: true),
                Token
            );
        }

        store.RecordProvider(Call(now, "roslyn", "arch.duplicates", 0, 0, "no index", skipped: true), Token);

        var stats = store.ProviderStats("roslyn", now.AddDays(-7));
        var asked = stats.Kinds.Single(k => k.Kind == Kind);
        asked.Calls.Should().Be(2);
        asked
            .Results.Should()
            .BeEquivalentTo(
                new Dictionary<string, int>
                {
                    ["items"] = 1,
                    ["error"] = 1,
                    ["skipped"] = 6,
                }
            );
        (asked.Sampled, asked.MedianMs, asked.P95Ms, asked.AverageItems).Should().Be((2, 700, 900, 2));
        asked.Last.Should().Be(HarnessDatabase.FormatTime(now.AddMinutes(-8)));
        asked.SkipReason.Should().Be("no server 5", "the one recorded last");
        var never = stats.Kinds.Single(k => k.Kind == "arch.duplicates");
        (never.Calls, never.Sampled, never.Last, never.SkipReason).Should().Be((0, 0, null, "no index"));
        stats.Recent[0].Should().BeEquivalentTo(new { Result = "skipped", Error = "no index" });

        var metrics = store.Metrics(now.AddDays(-7)).Providers.Should().ContainSingle().Which;
        (metrics.Calls, metrics.Errors, metrics.ErrorRate, metrics.P95MS).Should().Be((2, 1, 0.5, 900));
        var trend = store.Trends(now.AddDays(-7), now).Should().ContainSingle().Which;
        (trend.Days.Sum(d => d.Calls), trend.Days.Sum(d => d.Errors), trend.CallsAfterError).Should().Be((2, 1, 0));
        store.Degraded(now).Should().BeEmpty();
        ProjectLifecycle.DegradedProviders(database).Should().BeEmpty();
    }

    [Fact]
    public void TheUpgradeMovesTheRecordedSkipsAndTheirDaysOnceAndLeavesTheRest()
    {
        // TASK-0324: provider_calls and provider_call_days as schema 30 recorded them, skips as errors
        using var directory = new Scratch();
        var day = new DateTimeOffset(DateTimeOffset.UtcNow.AddDays(-3).UtcDateTime.Date.AddHours(8), TimeSpan.Zero);
        const string DeadCode = "harness:sync.arch.dead_code";
        const string Duplicates = "harness:sync.arch.duplicates";
        const string NoServer = "roslyn: no running server holds the workspace; a later sync reads the dead code";
        const string Unknown = "this repository is not known to code_memory (/work/app)";
        using (
            var old = HarnessDatabase.Open(
                directory.DatabasePath,
                new StorageOptions(),
                MigrationCatalog.All.Take(30).ToArray(),
                Token
            )
        )
        {
            var store = new TelemetryStore(old);
            void Failed(int hour, string provider, string kind, string error, long ms = 0, bool timeout = false) =>
                store.RecordProvider(Call(day.AddHours(hour), provider, kind, 0, ms, error, timeout), Token);

            store.RecordProvider(Call(day, "roslyn", DeadCode, items: 3, ms: 800), Token);
            Failed(1, "roslyn", DeadCode, "roslyn (workspace_load): internal error", 50);
            Failed(2, "roslyn", DeadCode, NoServer);
            Failed(3, "roslyn", DeadCode, NoServer, 3);
            // a day of nothing but skips, one asked, one remembered, and a worktree's
            Failed(1, "code_memory", Duplicates, Unknown, 400);
            Failed(2, "code_memory", Duplicates, Unknown + " (answered 2026-12-20 10:00 UTC; asked again ...)");
            Failed(
                3,
                "code_memory",
                Duplicates,
                "this worktree is not indexed by code_memory (/work/app-2); live providers answered"
            );
            // real failures, and texts that only resemble a skip
            Failed(4, "code_memory", "code.symbol_search", "code_memory: list_projects: provider process exited");
            Failed(5, "code_memory", "code.symbol_search", "this repository is not known to codeXmemory (/work/app)");
            Failed(6, "code_memory", "code.symbol_search", "failed: " + Unknown);
            Failed(7, "code_memory", "code.symbol_search", Unknown, timeout: true);

            // a skip whose raw call is no longer kept cannot be told apart from an error
            Failed(-24, "roslyn", DeadCode, NoServer);
            using var connection = old.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM provider_calls WHERE at < $day";
            command.Parameters.AddWithValue("$day", HarnessDatabase.FormatTime(day));
            command.ExecuteNonQuery().Should().Be(1);
        }

        for (var open = 0; open < 2; open++)
        {
            using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
            if (open > 0)
            {
                // the ledger runs it once; were it run again, it would change nothing
                RunAgain(database, MigrationCatalog.All[30]);
            }

            string[] days =
            [
                $"{TelemetryStore.Day(day.AddDays(-1))}|roslyn|{DeadCode}|error|1|0|{At(-24)}",
                $"{TelemetryStore.Day(day)}|code_memory|code.symbol_search|error|3|0|{At(6)}",
                $"{TelemetryStore.Day(day)}|code_memory|code.symbol_search|timeout|1|0|{At(7)}",
                $"{TelemetryStore.Day(day)}|code_memory|{Duplicates}|skipped|3|400|{At(3)}",
                $"{TelemetryStore.Day(day)}|roslyn|{DeadCode}|error|1|50|{At(1)}",
                $"{TelemetryStore.Day(day)}|roslyn|{DeadCode}|items|1|800|{At(0)}",
                $"{TelemetryStore.Day(day)}|roslyn|{DeadCode}|skipped|2|3|{At(3)}",
            ];
            Rows(
                    database,
                    "SELECT day||'|'||provider||'|'||kind||'|'||result||'|'||calls||'|'||duration_ms||'|'||last_at FROM provider_call_days ORDER BY 1"
                )
                .Should()
                .Equal(days);
            Rows(
                    database,
                    "SELECT provider||'|'||result||'|'||COUNT(*) FROM provider_calls GROUP BY provider,result ORDER BY 1"
                )
                .Should()
                .Equal(
                    "code_memory|error|3",
                    "code_memory|skipped|3",
                    "code_memory|timeout|1",
                    "roslyn|error|1",
                    "roslyn|items|1",
                    "roslyn|skipped|2"
                );
        }

        string At(int hour) => HarnessDatabase.FormatTime(day.AddHours(hour));
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The statements are this test's own."
    )]
    private static List<string> Rows(HarnessDatabase database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        List<string> rows = [];
        while (reader.Read())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    [Fact]
    public void StatisticsCountEachQueryTypeByResultPerDayWithDurationsAndRecentCalls()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        var now = DateTimeOffset.UtcNow;
        var yesterday = now.AddDays(-1);
        for (var i = 1; i <= 10; i++)
        {
            store.RecordProvider(Call(yesterday, "roslyn", "code.callers", ms: i * 10), Token);
        }

        store.RecordProvider(Call(now, "roslyn", "code.callers", items: 0), Token);
        store.RecordProvider(Call(now, "roslyn", "code.callers", items: 0, error: "No symbol named Run"), Token);
        store.RecordProvider(Call(now, "roslyn", "code.callers", items: 0, timeout: true, error: "timed out"), Token);
        store.RecordProvider(Call(now, "roslyn", "harness:workspace.load", items: 0, ms: 4000), Token);
        store.RecordProvider(Call(now, "other", "code.callers"), Token);
        store.RecordProvider(Call(now.AddDays(-40), "roslyn", "code.callers"), Token);

        var stats = store.ProviderStats("roslyn", now.AddDays(-30));

        stats.Kinds.Select(k => k.Kind).Should().Equal(new List<string> { "code.callers", "harness:workspace.load" });
        var callers = stats.Kinds[0];
        callers.Internal.Should().BeFalse();
        callers.Calls.Should().Be(13);
        callers
            .Results.Should()
            .BeEquivalentTo(
                new Dictionary<string, int>
                {
                    ["items"] = 10,
                    ["empty"] = 1,
                    ["not_found"] = 1,
                    ["timeout"] = 1,
                }
            );
        callers.Sampled.Should().Be(13);
        callers.P95Ms.Should().Be(100);
        callers.AverageBytes.Should().Be(100);
        var load = stats.Kinds[1];
        load.Internal.Should().BeTrue();
        load.Results.Should().BeEquivalentTo(new Dictionary<string, int> { ["ok"] = 1 });
        load.MedianMs.Should().Be(4000);
        stats
            .Days.Where(d => d.Kind == "code.callers" && d.Result == "items")
            .Should()
            .ContainSingle()
            .Which.Calls.Should()
            .Be(10);
        stats
            .Days.Sum(d => d.Calls)
            .Should()
            .Be(14, "the call 40 days ago is outside the window, the other provider's is not its");
        stats.Recent.Should().HaveCount(14);
        stats.Recent[0].Kind.Should().Be("harness:workspace.load");
        stats.Recent.Should().Contain(r => r.Result == "not_found" && r.Error == "No symbol named Run");
        store.ProviderStats("nobody", now.AddDays(-30)).Kinds.Should().BeEmpty();
    }

    [Fact]
    public void ABusyProviderKeepsItsOwnRawCallsAndDoesNotPushOutTheOthersWhileTheDailyCountsKeepEveryCall()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            store.RecordProvider(Call(now.AddDays(-20), "quiet", "code.symbol_search"), Token);
        }

        const int Busy = TelemetryStore.ProviderCallsKept + 300;
        for (var i = 0; i < Busy; i++)
        {
            store.RecordProvider(Call(now.AddDays(-(i % 10)), "busy", "code.callers"), Token);
        }

        var quiet = store.ProviderStats("quiet", now.AddDays(-30));
        quiet.Kinds.Should().ContainSingle().Which.Calls.Should().Be(5);
        quiet.Recent.Should().HaveCount(5, "another provider's traffic does not push out its calls");
        var stats = store.ProviderStats("busy", now.AddDays(-30), recent: 5000);
        stats.Kinds.Should().ContainSingle().Which.Calls.Should().Be(Busy, "the daily counts keep every call");
        stats.Kinds[0].Sampled.Should().BeLessThanOrEqualTo(TelemetryStore.ProviderCallsKept + 100);
        stats.Recent.Count.Should().BeLessThan(Busy);
        stats.SampledSince.Should().NotBeNull();
    }

    [Fact]
    public void ForgettingAProviderDropsItsDailyCountsToo()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        store.RecordProvider(Call(DateTimeOffset.UtcNow, "gone", "code.callers"), Token);
        store.ForgetProviders(["gone"], countOnly: false, Token).Should().Be(1);
        store.ProviderStats("gone", DateTimeOffset.UtcNow.AddDays(-7)).Kinds.Should().BeEmpty();
    }

    [Fact]
    public void TheMigrationClassifiesTheCallsRecordedBeforeAndCountsTheirDays()
    {
        using var directory = new Scratch();
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        using (
            var old = HarnessDatabase.Open(
                directory.DatabasePath,
                new StorageOptions(),
                MigrationCatalog.All.Take(27).ToArray(),
                Token
            )
        )
        {
            using var connection = old.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO provider_calls(at,provider,capability,query,items,response_bytes,duration_ms,error,timeout) VALUES
                ($at,'roslyn','code.callers','Run',2,10,5,NULL,0),
                ($at,'roslyn','code.callers','Run',0,10,5,NULL,0),
                ($at,'roslyn','code.callers','Run',0,10,5,'Symbol not found',0),
                ($at,'roslyn','code.callers','Run',0,10,5,'boom',0),
                ($at,'roslyn','code.callers','Run',0,10,5,'timed out',1)
                """;
            command.Parameters.AddWithValue("$at", HarnessDatabase.FormatTime(at));
            command.ExecuteNonQuery();
        }

        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var stats = new TelemetryStore(database).ProviderStats("roslyn", at.AddDays(-1));
        stats
            .Kinds.Should()
            .ContainSingle()
            .Which.Results.Should()
            .BeEquivalentTo(
                new Dictionary<string, int>
                {
                    ["items"] = 1,
                    ["empty"] = 1,
                    ["not_found"] = 1,
                    ["error"] = 1,
                    ["timeout"] = 1,
                }
            );
        stats.Days.Sum(d => d.Calls).Should().Be(5);
        stats.Recent.Select(r => r.Result).Should().NotContain("");
    }

    [Fact]
    public void ACallAnsweredWithTextAndNoItemsIsOk() =>
        ProviderCallResults.Classify("package.info", 0, false, false, "", text: true).Should().Be("ok");

    [Fact]
    public void TheUpgradeDropsTheRetiredNuGetPacksCallsOnceAndKeepsTheBuiltInProvidersAndTheOthers()
    {
        // TASK-0276: the built-in NuGet provider shipped with migration 0029; nuget calls before it are the pack's
        using var directory = new Scratch();
        var upgraded = new DateTimeOffset(
            DateTimeOffset.UtcNow.AddDays(-5).UtcDateTime.Date.AddHours(12),
            TimeSpan.Zero
        );
        using (
            var old = HarnessDatabase.Open(
                directory.DatabasePath,
                new StorageOptions(),
                MigrationCatalog.All.Take(29).ToArray(),
                Token
            )
        )
        {
            using (var connection = old.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE schema_migrations SET applied_at=$at WHERE version=29";
                command.Parameters.AddWithValue("$at", HarnessDatabase.FormatTime(upgraded));
                command.ExecuteNonQuery();
            }

            var store = new TelemetryStore(old);
            // the pack's: days before the upgrade, earlier on its day, and a kind of its own after it
            store.RecordProvider(Call(upgraded.AddDays(-2), "nuget", "package.info"), Token);
            store.RecordProvider(Call(upgraded.AddDays(-1), "nuget", "package.type_definition", items: 0), Token);
            store.RecordProvider(Call(upgraded.AddHours(-1), "nuget", "package.search"), Token);
            store.RecordProvider(Call(upgraded.AddHours(2), "nuget", "harness:nuget.get_package_info"), Token);
            // the built-in provider's, on the upgrade's day and after it
            store.RecordProvider(Call(upgraded.AddHours(1), "nuget", "package.search", items: 2, ms: 30), Token);
            store.RecordProvider(Call(upgraded.AddDays(1), "nuget", "package.types"), Token);
            // another provider's, before the upgrade
            store.RecordProvider(Call(upgraded.AddDays(-2), "roslyn", "code.callers"), Token);
        }

        var since = upgraded.AddDays(-10);
        for (var open = 0; open < 2; open++)
        {
            using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
            database.SchemaVersion().Should().Be(31);
            if (open > 0)
            {
                // the ledger runs it once; were it run again, it would change nothing
                RunAgain(database, MigrationCatalog.All[29]);
            }

            var store = new TelemetryStore(database);
            var nuget = store.ProviderStats("nuget", since);
            nuget.Kinds.Select(kind => kind.Kind).Should().BeEquivalentTo("package.search", "package.types");
            var search = nuget.Kinds.Single(kind => kind.Kind == "package.search");
            search.Calls.Should().Be(1);
            search.MedianMs.Should().Be(30);
            nuget.Recent.Should().HaveCount(2);
            nuget
                .Days.Should()
                .BeEquivalentTo(
                    new[]
                    {
                        new ProviderDayCount(TelemetryStore.Day(upgraded), "package.search", "items", 1),
                        new ProviderDayCount(TelemetryStore.Day(upgraded.AddDays(1)), "package.types", "items", 1),
                    },
                    "the upgrade's day counts only the built-in provider's call"
                );
            var roslyn = store.ProviderStats("roslyn", since);
            roslyn.Kinds.Should().ContainSingle().Which.Calls.Should().Be(1);
            roslyn.Days.Sum(day => day.Calls).Should().Be(1);
        }
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The statements are the shipped migration's."
    )]
    private static void RunAgain(HarnessDatabase database, Migration migration)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = migration.Sql;
        command.ExecuteNonQuery();
    }

    private static void Seed(TelemetryStore store, string provider, params string[] outcomes)
    {
        // oldest first; "" is a success
        var now = DateTimeOffset.UtcNow;
        foreach (var outcome in outcomes)
        {
            store.RecordProvider(Call(now, provider, "code.callers", error: outcome), Token);
        }
    }

    [Fact]
    public void AProviderWhoseCallsMostlyFailIsDegradedWithItsDominantError()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        Seed(store, "cm", "", "HOME", "HOME", "other", "HOME", "HOME", "", "HOME");

        var degraded = store.Degraded(DateTimeOffset.UtcNow).Should().ContainSingle().Which;

        degraded.Key.Should().Be("cm");
        degraded.Value.Error.Should().Be("HOME");
        degraded.Value.ErrorCount.Should().Be(5);
        degraded.Value.Failures.Should().Be(6);
        degraded.Value.Calls.Should().Be(8);
        ProjectLifecycle
            .DegradedProviders(database)
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(new { Name = "cm", Level = "warn" });
        ProjectLifecycle.DegradedProviders(database)[0].Detail.Should().Contain("HOME").And.Contain("6 of 8");
    }

    [Fact]
    public void AProviderBelowTheThresholdOrWithTooFewCallsIsNotDegraded()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        Seed(store, "half", "x", "", "x", "", "x", "", "x", "");
        Seed(store, "few", "x", "x", "x", "x");

        store.Degraded(DateTimeOffset.UtcNow).Should().BeEmpty();
    }

    [Fact]
    public void AProviderIsReadyAgainOnceItsLatestCallsSucceed()
    {
        using var directory = new Scratch();
        using var database = HarnessDatabase.Open(directory.DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        Seed(store, "cm", "x", "x", "x", "x", "x", "x", "x", "");
        store.Degraded(DateTimeOffset.UtcNow).Should().ContainKey("cm");

        Seed(store, "cm", "", "");

        store.Degraded(DateTimeOffset.UtcNow).Should().BeEmpty();
    }

    private sealed class Scratch : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("harness-provider-stats-").FullName;

        public string DatabasePath => Path.Combine(_path, "harness.db");

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_path, true);
            }
            catch (IOException)
            {
                // a file still open on Windows: the temp folder is cleaned later
            }
        }
    }
}
