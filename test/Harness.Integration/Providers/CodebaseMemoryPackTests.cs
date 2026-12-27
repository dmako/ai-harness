using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

public sealed class CodebaseMemoryPackTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("23-60", 0, 23, 60, "", "symbol", "WriteAtomic")]
    [InlineData(" 23 - +60 ", 0, 23, 60, "", "symbol", "WriteAtomic")]
    [InlineData("23-60", 80, 23, 80, "", "symbol", "WriteAtomic")]
    [InlineData("23-invalid", 80, 0, 80, "", "symbol", "WriteAtomic")]
    [InlineData("1-2-3", 0, 0, 0, "", "symbol", "WriteAtomic")]
    [InlineData("23", 0, 23, 0, "", "symbol", "WriteAtomic")]
    [InlineData("23-60", 0, 23, 60, "explicit", "symbol", "explicit")]
    [InlineData("23-60", 0, 23, 60, "", "file", "file.cs")]
    public async Task GenericRowsPreserveExplicitFieldsAndHandleLineRanges(
        string line,
        int endLine,
        int expectedStart,
        int expectedEnd,
        string name,
        string kind,
        string expectedName
    )
    {
        using var fixture = new ProviderFixture();
        fixture.Write(
            "answer.json",
            JsonSerializer.Serialize(
                new[]
                {
                    new
                    {
                        line,
                        endLine,
                        name,
                        qualifiedName = "proj.internal.fsutil.WriteAtomic",
                        path = "src/file.cs",
                    },
                }
            )
        );
        var configuration = new ProviderConfiguration
        {
            Type = "mcp",
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "normal", fixture.Root],
            Capabilities = new(StringComparer.Ordinal)
            {
                [Capabilities.SymbolSearch] = new()
                {
                    Tool = "answer",
                    Kind = kind,
                    Fields = new(StringComparer.Ordinal)
                    {
                        ["name"] = "name",
                        ["qualified_name"] = "qualifiedName",
                        ["path"] = "path",
                        ["start_line"] = "line",
                        ["end_line"] = "endLine",
                    },
                },
            },
        };
        await using var provider = GenericMcpProvider.Build(
            "fixture",
            configuration,
            fixture.Root,
            new ProviderProcessFactory()
        );
        var result = await provider.ExecuteAsync(new(Capabilities.SymbolSearch), Token);
        result.Error.Should().BeNull();
        var item = result.Items.Should().ContainSingle().Which;
        item.Name.Should().Be(expectedName);
        item.StartLine.Should().Be(expectedStart);
        item.EndLine.Should().Be(expectedEnd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmbeddedPackRequestsJsonAndMapsModernRowsOrLegacyResults(bool legacy)
    {
        using var fixture = new ProviderFixture();
        fixture.Write("config.toml", "[providers.codebase-memory]\n");
        var configuration = ConfigurationLoader
            .LoadFiles("", Path.Combine(fixture.Root, "config.toml"))
            .Value.Providers["codebase-memory"];
        configuration.Only.Should().NotContain(Capabilities.TextSearch);
        fixture.Write(
            "list_projects.json",
            JsonSerializer.Serialize(
                new { projects = new[] { new { root_path = fixture.Root, name = "mapped-project" } } }
            )
        );
        fixture.Write(
            "search_graph.json",
            legacy
                ? """
                {"results":[{"name":"WriteAtomic","qualified_name":"proj.internal.fsutil.WriteAtomic",
                "label":"Function","file_path":"internal/fsutil/fsutil.cs","start_line":23,"end_line":60,"rank":-49.5}],"has_more":true}
                """
                : """
                {"cols":["qn","label","file","lines","rank"],
                "rows":[["proj.internal.fsutil.WriteAtomic","Function","internal/fsutil/fsutil.cs","23-60",-49.5]],"has_more":true}
                """
        );
        fixture.Write(
            "search_code.json",
            legacy
                ? """
                {"results":[{"node":"WriteAtomic","qualified_name":"proj.internal.fsutil.WriteAtomic",
                "label":"Function","file":"internal/fsutil/fsutil.cs","match_lines":[34,40],"start_line":23}]}
                """
                : """
                {"rows":[["proj.internal.fsutil.WriteAtomic","Function","internal/fsutil/fsutil.cs","23-60",[34,40]]]}
                """
        );
        fixture.Write("get_architecture.json", """{"modules":2}""");
        fixture.Write(
            "query_graph.json",
            """{"rows":[["WriteAtomic","proj.WriteAtomic","file.cs",23,60,"Other","other.cs",0.9]]}"""
        );
        await using var provider = GenericMcpProvider.Build(
            "codebase-memory",
            configuration with
            {
                Command = "dotnet",
                Args = [ProviderFixture.Worker, "normal", fixture.Root],
                TimeoutMs = ProviderFixture.HangGuardMs,
            },
            fixture.Root,
            new ProviderProcessFactory()
        );

        var symbols = await provider.ExecuteAsync(new(Capabilities.SymbolSearch, "WriteAtomic", Limit: 5), Token);
        symbols.Error.Should().BeNull();
        symbols.Truncated.Should().BeTrue();
        symbols
            .Items.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new ProviderItem
                {
                    Kind = "symbol",
                    Name = "WriteAtomic",
                    QualifiedName = "proj.internal.fsutil.WriteAtomic",
                    Label = "Function",
                    Path = "internal/fsutil/fsutil.cs",
                    StartLine = 23,
                    EndLine = 60,
                    Score = -49.5,
                    Provider = "codebase-memory",
                    Tool = "search_graph",
                }
            );
        var text = await provider.ExecuteAsync(new(Capabilities.TextSearch, "WriteAtomic"), Token);
        text.Error.Should().BeNull();
        var match = text.Items.Should().ContainSingle().Which;
        match.Name.Should().Be("WriteAtomic");
        match.StartLine.Should().Be(34);
        match.EndLine.Should().Be(0);
        match.Snippet.Should().Be("[34,40]");
        (await provider.ExecuteAsync(new(Capabilities.Overview), Token)).Error.Should().BeNull();
        (await provider.ExecuteAsync(new(Capabilities.ArchDuplicates), Token)).Items.Should().HaveCount(2);
        foreach (
            var tool in new[] { "list_projects", "search_graph", "search_code", "get_architecture", "query_graph" }
        )
        {
            using var arguments = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(fixture.Root, tool + ".args"), Token)
            );
            arguments.RootElement.GetProperty("format").GetString().Should().Be("json", tool);
            if (tool is not "list_projects")
            {
                arguments.RootElement.GetProperty("project").GetString().Should().Be("mapped-project", tool);
            }
        }
    }

    /// <summary>
    /// codebase-memory-mcp 0.13.0's answers (TASK-0279), cut from a real run against a test repository: the same
    /// shapes as 0.12.1's plus fields harness does not read (raw_matches, files_indexed, unresolved_calls_count); the
    /// refresh passes no option its watcher does not (TASK-0323).
    /// </summary>
    [Fact]
    public async Task EmbeddedPackMapsVersion013AnswersAndRefreshesTheIndex()
    {
        using var fixture = new ProviderFixture();
        fixture.Write("config.toml", "[providers.codebase-memory]\n");
        var configuration = ConfigurationLoader
            .LoadFiles("", Path.Combine(fixture.Root, "config.toml"))
            .Value.Providers["codebase-memory"];
        fixture.Write(
            "list_projects.json",
            JsonSerializer.Serialize(
                new
                {
                    projects = new[]
                    {
                        new
                        {
                            name = "C-repo",
                            root_path = fixture.Root,
                            branch = "master",
                        },
                    },
                    total = 1,
                    offset = 0,
                    limit = 50,
                    returned = 1,
                    has_more = false,
                }
            )
        );
        fixture.Write(
            "search_graph.json",
            """
            {"cols":["qn","label","file","lines","rank"],"rows":[["C-repo.dup.total_price","Function","dup.py","1-6",-52.50213625152109]],
            "total":1,"total_relation":"eq","search_mode":"bm25","returned":1,"count":1,"has_more":false,"truncated":false}
            """
        );
        fixture.Write(
            "search_code.json",
            """
            {"cols":["qn","label","file","lines","matches","matches_omitted","in","out"],
            "rows":[["C-repo.dup.total_cost","Function","dup.py","8-13",[8],0,0,0]],
            "raw_matches":{"cols":["file","line","content"],"rows":[]},"directories":{"dup.py":1},"total_grep_matches":1,
            "total_results":1,"has_more":false,"truncated":false,"elapsed_ms":30,"dedup_ratio":"1.0x"}
            """
        );
        fixture.Write(
            "get_architecture.json",
            """
            {"project":"C-repo","total_nodes":2701,"total_edges":6700,
            "node_labels":{"cols":["label","count"],"rows":[["Method",436],["Function",4]]},
            "edge_types":{"cols":["type","count"],"rows":[["CALLS",449],["SIMILAR_TO",3]]},
            "languages":{"cols":["language","files"],"rows":[["C#",81],["Python",1]]}}
            """
        );
        fixture.Write(
            "query_graph.json",
            """
            {"columns":["a.name","a.qualified_name","a.file_path","a.start_line","a.end_line","b.name","b.file_path","r.jaccard"],
            "rows":[["PathFor","C-repo.Harness.Core.Providers.ProviderObservations.PathFor","Harness.Core/Providers/ProviderObservations.cs",
            "185","192","PathFor","Harness.Core/Providers/ProviderWorkspaces.cs","1.000"]],
            "returned":1,"total":1,"total_relation":"eq","has_more":false,"truncated":false}
            """
        );
        fixture.Write(
            "index_repository.json",
            """
            {"project":"C-repo","skipped_count":0,"unresolved_calls_count":0,"parse_partial_count":0,"files_indexed":93,
            "parse_partial_pct":0.0,"nodes":2701,"edges":6700,"status":"indexed"}
            """
        );
        await using var provider = GenericMcpProvider.Build(
            "codebase-memory",
            configuration with
            {
                Command = "dotnet",
                Args = [ProviderFixture.Worker, "normal", fixture.Root],
                TimeoutMs = ProviderFixture.HangGuardMs,
            },
            fixture.Root,
            new ProviderProcessFactory()
        );

        var symbols = await provider.ExecuteAsync(new(Capabilities.SymbolSearch, "total_price", Limit: 5), Token);
        symbols.Error.Should().BeNull();
        symbols.Truncated.Should().BeFalse();
        var symbol = symbols.Items.Should().ContainSingle().Which;
        symbol.QualifiedName.Should().Be("C-repo.dup.total_price");
        symbol.Label.Should().Be("Function");
        symbol.Path.Should().Be("dup.py");
        symbol.StartLine.Should().Be(1);
        symbol.EndLine.Should().Be(6);
        var text = await provider.ExecuteAsync(new(Capabilities.TextSearch, "total_cost"), Token);
        text.Error.Should().BeNull();
        text.Items.Should().ContainSingle().Which.StartLine.Should().Be(8);
        var overview = await provider.ExecuteAsync(new(Capabilities.Overview), Token);
        overview.Error.Should().BeNull();
        overview.Summary.Should().ContainKey("node_labels");
        var duplicates = await provider.ExecuteAsync(new(Capabilities.ArchDuplicates), Token);
        duplicates.Error.Should().BeNull();
        var pair = duplicates.Items.Should().HaveCount(2).And.Subject.First();
        pair.Path.Should().Be("Harness.Core/Providers/ProviderObservations.cs");
        pair.StartLine.Should().Be(185);
        pair.EndLine.Should().Be(192);

        var refresh = await ((IProviderRefresher)provider).RefreshAsync(new(Full: true), Token);
        refresh.Skipped.Should().BeFalse(refresh.Detail);
        using var arguments = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "index_repository.args"), Token)
        );
        arguments.RootElement.GetProperty("repo_path").GetString().Should().Be(fixture.Root);
        arguments.RootElement.TryGetProperty("index_worktree", out _).Should().BeFalse("this is no linked worktree");
    }

    [Fact]
    public async Task ASecureCoordinationStartFailureSaysHowToSetCbmRuntimeDir()
    {
        using var fixture = new ProviderFixture();
        var configuration = new ProviderConfiguration
        {
            Type = "mcp",
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "acl-start", fixture.Root],
            TimeoutMs = ProviderFixture.HangGuardMs,
            Capabilities = new(StringComparer.Ordinal)
            {
                [Capabilities.SymbolSearch] = new() { Tool = "answer", Kind = "symbol" },
            },
        };
        await using var provider = GenericMcpProvider.Build(
            "codebase-memory",
            configuration,
            fixture.Root,
            new ProviderProcessFactory()
        );

        var health = await provider.HealthAsync(true, Token);
        health.State.Should().Be("unavailable");
        health.Detail.Should().Contain("secure CLI coordination could not be created");
        health.Fix.Should().Be(CodebaseMemoryRuntime.Hint, "the start failure is explained, not generic");
        (await provider.HealthAsync(false, Token)).Fix.Should().Be(CodebaseMemoryRuntime.Hint);

        var result = await provider.ExecuteAsync(new(Capabilities.SymbolSearch, "x"), Token);
        var error = result.Error.Should().BeOfType<ProviderException>().Which;
        error.Hint.Should().Be(CodebaseMemoryRuntime.Hint);
        error.Message.Should().Contain("CBM_RUNTIME_DIR").And.Contain("issues/2023");
    }
}
