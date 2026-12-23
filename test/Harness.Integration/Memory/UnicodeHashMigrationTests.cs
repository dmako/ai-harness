using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Memory;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Harness.Integration.Memory;

/// <summary>
/// Migration 0029 (TASK-0269): content hashes written with the Unicode 17.0.0 tables are recomputed with the 18.0.0
/// ones, so duplicate detection and shared knowledge merges keep matching statements holding characters new in 18.0.0.
/// </summary>
public sealed class UnicodeHashMigrationTests
{
    // U+A7DD LATIN CAPITAL LETTER CLOSED OMEGA lowercases to U+0277 from Unicode 18.0.0; under 17.0.0 it was unassigned
    // and normalization kept it as it was.
    private const string Capital = "Mark sounds with \uA7DD";
    private const string Small = "mark sounds with \u0277";
    private const string Ascii = "Integration tests name the behaviour they check";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void StoredHashesAreRecomputedSoDuplicatesAndSharedEntriesStillMatch()
    {
        var directory = Path.Combine(Path.GetTempPath(), "harness-unicode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "h.db");
            string capital,
                ascii,
                proposal,
                shared;
            using (
                var database = HarnessDatabase.Open(
                    path,
                    new StorageOptions(),
                    MigrationCatalog.All.Take(28).ToArray(),
                    Token
                )
            )
            {
                var store = new MemoryStore(database);
                capital = store.Put(Input("decision", Capital), Token).Memory!.Id;
                ascii = store.Put(Input("convention", Ascii), Token).Memory!.Id;
                shared = store.Put(Input("warning", Capital), Token).Memory!.Id;
                proposal = store
                    .Propose(
                        new MemoryProposalInput("fact", Capital, Source: new MemorySource("agent", "", "test")),
                        Token
                    )
                    .Proposal!.Id;
                using var connection = database.OpenConnection();
                // as harness with the Unicode 17.0.0 tables hashed them: U+A7DD not lowercased
                Execute(
                    connection,
                    "UPDATE memories SET content_hash=$hash WHERE content=$content",
                    Legacy(Capital),
                    Capital
                );
                Execute(
                    connection,
                    "UPDATE memory_proposals SET content_hash=$hash WHERE content=$content",
                    Legacy(Capital),
                    Capital
                );
            }

            using (var database = HarnessDatabase.Open(path, cancellationToken: Token))
            {
                database.SchemaVersion().Should().Be(30);
                using var connection = database.OpenConnection();
                Hash(connection, "memories", capital).Should().Be(MemoryText.Hash(Small));
                Hash(connection, "memories", shared).Should().Be(MemoryText.Hash(Small));
                Hash(connection, "memories", ascii).Should().Be(MemoryText.Hash(Ascii));
                Hash(connection, "memory_proposals", proposal).Should().Be(MemoryText.Hash(Small));

                var store = new MemoryStore(database);
                var again = store.Put(Input("decision", Small + "."), Token);
                again.Status.Should().NotBe("created");
                again.Memory!.Id.Should().Be(capital);
                store
                    .Propose(
                        new MemoryProposalInput("fact", Small, Source: new MemorySource("agent", "", "test")),
                        Token
                    )
                    .Status.Should()
                    .Be("already_proposed");
                var merge = store.MergeShared(
                    Path.Combine(directory, "knowledge.toml"),
                    KnowledgeFile.Parse(
                        KnowledgeFile.Format([
                            new SharedMemory("mem_unicode00001", "warning", Small, MemoryScope.Project),
                        ])
                    ),
                    Token
                );
                merge.Linked.Should().Equal("mem_unicode00001");
                store.Get(shared, Token).SupersededBy.Should().Be("mem_unicode00001");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ARecomputedHashThatWouldDuplicateAnotherCurrentMemoryKeepsItsOldHash()
    {
        var directory = Path.Combine(Path.GetTempPath(), "harness-unicode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "h.db");
            string capital,
                small;
            using (
                var database = HarnessDatabase.Open(
                    path,
                    new StorageOptions(),
                    MigrationCatalog.All.Take(28).ToArray(),
                    Token
                )
            )
            {
                var store = new MemoryStore(database);
                small = store.Put(Input("decision", Small), Token).Memory!.Id;
                using var connection = database.OpenConnection();
                // under Unicode 17.0.0 these two statements were different memories
                Execute(
                    connection,
                    "INSERT INTO memories(id,type,content,content_hash,scope_kind,scope_value,source_type,source_ref,created_by,confidence,valid_from,valid_until,created_at,updated_at) SELECT 'mem_capital00001',type,$content,$hash,scope_kind,scope_value,source_type,source_ref,created_by,confidence,valid_from,valid_until,created_at,updated_at FROM memories WHERE type='decision'",
                    Legacy(Capital),
                    Capital
                );
                capital = "mem_capital00001";
            }

            using (var database = HarnessDatabase.Open(path, cancellationToken: Token))
            {
                database.SchemaVersion().Should().Be(30);
                using var connection = database.OpenConnection();
                Hash(connection, "memories", capital).Should().Be(Legacy(Capital));
                Hash(connection, "memories", small).Should().Be(MemoryText.Hash(Small));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static MemoryInput Input(string type, string content) =>
        new()
        {
            Type = type,
            Content = content,
            Source = new MemorySource("agent", "TASK-0269", "test"),
            Force = true,
        };

    // MemoryText.Hash under the Unicode 17.0.0 tables, for text whose only non-ASCII character is new in 18.0.0.
    private static string Legacy(string content)
    {
        var lowered = new StringBuilder();
        foreach (var rune in content.EnumerateRunes())
        {
            lowered.Append(rune.IsAscii ? Rune.ToLowerInvariant(rune) : rune);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lowered.ToString())));
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test fixtures pass constant statements and table names; values are parameters."
    )]
    private static string Hash(SqliteConnection connection, string table, string id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT content_hash FROM {table} WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return (string)command.ExecuteScalar()!;
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test fixtures pass constant statements and table names; values are parameters."
    )]
    private static void Execute(SqliteConnection connection, string sql, string hash, string content)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$content", content);
        command.ExecuteNonQuery();
    }
}
