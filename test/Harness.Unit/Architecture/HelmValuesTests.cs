using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The values and subcharts a chart renders with (TASK-0303), against what the real helm printed for the charts in
/// Fixtures/Helm (<c>scripts/record_helm.py</c>).
/// </summary>
public sealed class HelmValuesTests
{
    [Theory]
    [InlineData("values-scalars")]
    [InlineData("values-layers")]
    [InlineData("values-switches")]
    public void ValuesAndSubchartsAreThoseOfHelm(string name)
    {
        using var fixture = HelmFixture.Recorded(name);
        var prepared = fixture.Prepare(new("chart") { ValueFiles = fixture.ValueFiles });

        Dictionary<string, JsonNode?> ours = new(StringComparer.Ordinal);
        Collect(prepared.Chart, prepared.Values, prepared.Chart.Name);

        ours.Keys.Should().BeEquivalentTo(fixture.RecordedDocuments().Select(document => document.Source));
        foreach (var (source, text) in fixture.RecordedDocuments())
        {
            var table = HelmYamlReader.Table(System.Text.Encoding.UTF8.GetBytes(text), Budget());
            var recorded = JsonNode.Parse((string)table["values"]!);
            JsonNode
                .DeepEquals(ours[source], recorded)
                .Should()
                .BeTrue($"{source} is {ours[source]}, helm says {recorded}");
        }

        void Collect(HelmChart chart, Dictionary<string, object?> values, string path)
        {
            ours[$"{path}/templates/values.yaml"] = Json(values);
            foreach (var subchart in chart.Subcharts)
            {
                Collect(
                    subchart,
                    (Dictionary<string, object?>)values[subchart.Name]!,
                    $"{path}/charts/{subchart.Name}"
                );
            }
        }
    }

    [Fact]
    public void DependenciesSayWhereTheyStand()
    {
        using var fixture = HelmFixture.Recorded("values-switches");

        var states = fixture
            .Prepare(new("chart") { ValueFiles = fixture.ValueFiles })
            .Dependencies.ToDictionary(one => $"{one.Parent}/{one.Name}", one => one.State, StringComparer.Ordinal);

        states["/started"].Should().Be(HelmDependencyStates.Available);
        states["/stopped"].Should().Be(HelmDependencyStates.Disabled);
        states["/tagged"].Should().Be(HelmDependencyStates.Disabled);
        states["/older"].Should().Be(HelmDependencyStates.WrongVersion);
        states["charts/started/inner"].Should().Be(HelmDependencyStates.Disabled);
    }

    [Fact]
    public void AMissingDependencyIsNamedAndASuppliedArchiveTakesItsPlace()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "app/Chart.yaml",
            """
            name: app
            version: 1.0.0
            dependencies:
            - name: store
              version: 2.x
              repository: https://charts.example.test
              alias: db
            - name: unused
              version: 1.x
              repository: https://charts.example.test
              condition: unused.enabled
            """
        );
        fixture.Write("app/values.yaml", "db: {size: 5}\nunused: {enabled: false}\n");

        var without = fixture.Prepare(new("app"));
        without.Chart.Subcharts.Should().BeEmpty();
        without
            .Dependencies.Select(one => (one.Name, one.Range, one.State))
            .Should()
            .Equal(("store", "2.x", HelmDependencyStates.Missing), ("unused", "1.x", HelmDependencyStates.Disabled));

        var archive = HelmFixture.Pack(
            ("store/Chart.yaml", "name: store\nversion: 2.4.0\n"),
            ("store/values.yaml", "size: 1\nkept: yes\n"),
            ("store/templates/a.yaml", "a: 1\n")
        );
        var older = HelmFixture.Pack(("store/Chart.yaml", "name: store\nversion: 1.0.0\n"));
        var with = fixture.Prepare(new("app") { Archives = [older, archive] });

        with.Dependencies[0].Should().Match<HelmDependency>(one => one.State == "available" && one.Version == "2.4.0");
        with.Chart.Subcharts.Should().ContainSingle().Which.Name.Should().Be("db");
        var values = (Dictionary<string, object?>)with.Values["db"]!;
        values["size"].Should().Be(5d);
        values["kept"].Should().Be(true);
    }

    [Fact]
    public void ALinkedValueFileMustStayInTheRepository()
    {
        using var fixture = new HelmFixture();
        fixture.Write("app/Chart.yaml", "name: app\nversion: 1.0.0\n");

        var outside = () => fixture.Prepare(new("app") { ValueFiles = ["../secret.yaml"] });
        var unlisted = () => fixture.Prepare(new("app") { ValueFiles = ["app/ignored.yaml"] });

        File.WriteAllText(Path.Combine(fixture.Root, "app", "ignored.yaml"), "a: 1");
        outside.Should().Throw<HelmException>().Which.File.Should().Be("../secret.yaml");
        unlisted.Should().Throw<HelmException>().Which.Kind.Should().Be(HelmFailureKinds.Unknown);
    }

    [Fact]
    public void ValuesThatAreNoTableForADependencyAreTheChartsFault()
    {
        using var fixture = new HelmFixture();
        fixture.Write("app/Chart.yaml", "name: app\nversion: 1.0.0\n");
        fixture.Write("app/values.yaml", "sub: s3cret\n");
        fixture.Write("app/charts/sub/Chart.yaml", "name: sub\nversion: 1.0.0\n");

        var error = ((Action)(() => fixture.Prepare(new("app")))).Should().Throw<HelmException>().Which;

        error.Kind.Should().Be(HelmFailureKinds.Chart);
        error.Message.Should().Contain("'sub'").And.NotContain("s3cret");
    }

    [Theory]
    [InlineData("a: [1", HelmFailureKinds.Unknown)]
    [InlineData("- 1", HelmFailureKinds.Chart)]
    [InlineData("a: .inf", HelmFailureKinds.Chart)]
    [InlineData("a: *none", HelmFailureKinds.Chart)]
    [InlineData("a: &a [*a]", HelmFailureKinds.Chart)]
    [InlineData("? [1]\n: 2", HelmFailureKinds.Chart)]
    public void UnreadableYamlSaysWhoseFaultItIs(string text, string kind)
    {
        var read = () => HelmYamlReader.Table(System.Text.Encoding.UTF8.GetBytes(text), Budget());

        read.Should().Throw<HelmException>().Which.Kind.Should().Be(kind);
    }

    /// <summary>Nine lines that stand for 9^12 values, and brackets that would overflow the stack.</summary>
    [Fact]
    public void ValuesBuiltToExplodeEndAtALimit()
    {
        using var fixture = new HelmFixture();
        fixture.Write("app/Chart.yaml", "name: app\nversion: 1.0.0\n");
        var bomb = "a0: &a0 [1, 1, 1, 1, 1, 1, 1, 1, 1]\n";
        for (var at = 1; at < 12; at++)
        {
            bomb += $"a{at}: &a{at} [{string.Join(", ", Enumerable.Repeat($"*a{at - 1}", 9))}]\n";
        }

        fixture.Write("app/values.yaml", bomb);
        ((Action)(() => fixture.Prepare(new("app") { Limits = new() { Work = 4_000_000 } })))
            .Should()
            .Throw<HelmException>()
            .Which.Kind.Should()
            .Be(HelmFailureKinds.Limit);

        fixture.Write("app/values.yaml", "a: " + new string('[', 200_000) + new string(']', 200_000));
        ((Action)(() => fixture.Prepare(new("app")))).Should().Throw<HelmException>();
    }

    [Theory]
    [InlineData("1.x", "1.9.0", true)]
    [InlineData("1.x", "2.0.0", false)]
    [InlineData("1.4.x", "1.4.12", true)]
    [InlineData("~1.4", "1.5.0", false)]
    [InlineData("~1", "1.5.0", true)]
    [InlineData("^1.2.3", "1.9.0", true)]
    [InlineData("^1.2.3", "1.2.0", false)]
    [InlineData("^0.2.3", "0.3.0", false)]
    [InlineData("^0.0.3", "0.0.4", false)]
    [InlineData("^0", "0.9.0", true)]
    [InlineData(">=1.0.0, <2.0.0", "1.5.0", true)]
    [InlineData(">= 1.0.0 <2", "2.0.0", false)]
    [InlineData("1.0 - 2.0", "2.0.5", true)]
    [InlineData("1.0 - 2.0", "2.1.0", false)]
    [InlineData("<1 || >3", "4.0.0", true)]
    [InlineData(">3", "3.5.0", false)]
    [InlineData(">1.2", "1.2.9", false)]
    [InlineData("<=1.2", "1.2.9", true)]
    [InlineData("!=1.0.0", "1.0.1", true)]
    [InlineData("!=1.x", "1.0.1", false)]
    [InlineData("*", "1.0.0", true)]
    [InlineData("*", "1.0.0-rc.1", false)]
    [InlineData(">=1.0.0", "1.1.0-beta", false)]
    [InlineData(">=1.0.0-0", "1.1.0-beta", true)]
    [InlineData(">=1.0.0-0, <2", "1.1.0-beta", true)]
    [InlineData("1.2.3", "v1.2.3", true)]
    [InlineData("1.2.3", "1.2.3+build", true)]
    [InlineData("1.2", "1.2", true)]
    [InlineData("nonsense", "1.0.0", false)]
    [InlineData("", "1.0.0", false)]
    public void RangesAreReadAsHelmReadsThem(string range, string version, bool fits) =>
        HelmVersionRange.Fits(range, version).Should().Be(fits);

    internal static HelmBudget Budget(HelmLimits? limits = null) => new(limits ?? new(), CancellationToken.None);

    private static JsonNode? Json(object? value) =>
        value switch
        {
            Dictionary<string, object?> table => new JsonObject(
                table.Select(entry => KeyValuePair.Create(entry.Key, Json(entry.Value)))
            ),
            List<object?> list => new JsonArray([.. list.Select(Json)]),
            // as in the recording: 7 and 7.0 are one number
            double number => JsonNode.Parse(
                double.IsInteger(number) && Math.Abs(number) < 1e15
                    ? ((long)number).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : JsonValue.Create(number).ToJsonString()
            ),
            bool flag => JsonValue.Create(flag),
            string text => JsonValue.Create(text),
            _ => null,
        };
}

/// <summary>A repository on disk with charts in it; the files listed are the ones written.</summary>
internal sealed class HelmFixture : IDisposable
{
    private readonly List<string> _files = [];

    public string Root { get; } = Directory.CreateTempSubdirectory("harness-helm-").FullName;

    public AnalysisRepository Repository => new(Root, _files);

    public IReadOnlyList<string> ValueFiles =>
        [.. _files.Where(file => file.StartsWith("values-", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    /// <summary>A case of Fixtures/Helm; its files get the line ends the recording was made with.</summary>
    public static HelmFixture Recorded(string name)
    {
        var fixture = new HelmFixture();
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Helm", name);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            fixture.Write(
                Path.GetRelativePath(source, file).Replace('\\', '/'),
                File.ReadAllText(file).ReplaceLineEndings("\n")
            );
        }

        return fixture;
    }

    public IReadOnlyList<(string Source, string Text)> RecordedDocuments() =>
        [
            .. File.ReadAllText(Path.Combine(Root, "recorded.yaml"))
                .Split("---\n# Source: ", StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('\n', 2))
                .Select(parts => (parts[0], parts[1])),
        ];

    public void Write(string path, string text, bool listed = true)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        List(path, listed);
    }

    public void Write(string path, byte[] content)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        List(path, true);
    }

    public void List(string path, bool listed = true)
    {
        if (listed && !_files.Contains(path))
        {
            _files.Add(path);
        }
    }

    public HelmPrepared Prepare(HelmRenderRequest request)
    {
        var repository = Repository;
        var budget = HelmValuesTests.Budget(request.Limits);
        return HelmValues.Prepare(repository, new HelmChartReader(repository, budget), request, budget);
    }

    public static byte[] Pack(params (string Name, string Text)[] files) =>
        Pack([
            .. files.Select(file => new System.Formats.Tar.PaxTarEntry(
                System.Formats.Tar.TarEntryType.RegularFile,
                file.Name
            )
            {
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(file.Text)),
            }),
        ]);

    public static byte[] Pack(params System.Formats.Tar.TarEntry[] entries)
    {
        using var output = new MemoryStream();
        using (
            var gzip = new System.IO.Compression.GZipStream(
                output,
                System.IO.Compression.CompressionLevel.Optimal,
                leaveOpen: true
            )
        )
        using (var tar = new System.Formats.Tar.TarWriter(gzip))
        {
            foreach (var entry in entries)
            {
                tar.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
