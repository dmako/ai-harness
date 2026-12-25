using System.Formats.Tar;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Finding a repository's Helm charts and loading one into memory (TASK-0303).</summary>
public sealed class HelmChartReaderTests
{
    private const string Chart = "apiVersion: v2\nname: app\nversion: 1.0.0\n";

    [Fact]
    public void ChartsAtTheRootAndInFoldersAreFoundAndSubchartsAreNot()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "Chart.yaml",
            """
            name: root
            version: 1.10
            appVersion: 2.5
            description: Everything
            dependencies:
            - name: sub
              version: 1.x
              repository: https://charts.example.test
            - name: packed
              version: ^3.0.0
              repository: https://charts.example.test
            - name: gone
              version: 1.x
              repository: https://charts.example.test
            """
        );
        fixture.Write("charts/sub/Chart.yaml", "name: sub\nversion: 1.2.0\n");
        fixture.Write("charts/sub/charts/deeper/Chart.yaml", "name: deeper\nversion: 1.0.0\n");
        fixture.Write(
            "charts/packed-3.1.0.tgz",
            HelmFixture.Pack(("packed/Chart.yaml", "name: packed\nversion: 3.1.0\n"))
        );
        fixture.Write("deploy/api/Chart.yaml", Chart + "type: library\n");
        // a folder that is called charts and belongs to no chart
        fixture.Write("tools/charts/one/Chart.yaml", Chart);
        fixture.Write("broken/Chart.yaml", "version: 1.0.0\n");
        fixture.Write("ignored/Chart.yaml", Chart, listed: false);

        var charts = HelmChartReader.Find(fixture.Repository, new(), TestContext.Current.CancellationToken);

        charts.Select(chart => chart.Path).Should().Equal("", "broken", "deploy/api", "tools/charts/one");
        charts[0]
            .Should()
            .BeEquivalentTo(
                new
                {
                    Name = "root",
                    Version = "1.1",
                    AppVersion = "2.5",
                    Description = "Everything",
                    Library = false,
                    Error = (string?)null,
                }
            );
        charts[0]
            .Dependencies.Select(one => (one.Name, one.Version, one.State))
            .Should()
            .Equal(
                ("sub", "1.2.0", HelmDependencyStates.Available),
                ("packed", "3.1.0", HelmDependencyStates.Available),
                ("gone", null, HelmDependencyStates.Missing)
            );
        charts[1].Error.Should().Be("Chart.yaml: the chart has no name");
        charts[2].Library.Should().BeTrue();
    }

    [Fact]
    public void FilesAreThoseOfHelm()
    {
        using var fixture = HelmFixture.Recorded("files");

        var chart = Load(fixture, "chart").Chart;

        chart
            .Files.Keys.Should()
            .Equal(".helmignore", "files/app.conf", "files/deep/more.conf", "files/settings.json", "notes/a.md");
        chart.Templates.Keys.Should().Equal("templates/config.yaml", "templates/list.yaml");
    }

    [Theory]
    [InlineData("*.bak", "a/b.bak", true)]
    [InlineData("/a/*.bak", "a/b.bak", true)]
    [InlineData("a/*", "a/b/c", true)]
    [InlineData("/*.bak", "a/b.bak", false)]
    [InlineData("a/*.bak", "x/a/b.bak", false)]
    [InlineData("b", "a/b/c", true)]
    [InlineData("b/", "a/b", false)]
    [InlineData("[a-c]?", "bz", true)]
    [InlineData("[^a-c]?", "bz", false)]
    [InlineData("a*c*e", "abcde", true)]
    [InlineData("a*c*f", "abcde", false)]
    [InlineData("templates/none", "templates/.hidden", true)]
    [InlineData("!keep", "other", true)]
    [InlineData("# a comment", "# a comment", false)]
    public void IgnoreRulesAreHelmsNotGits(string rule, string path, bool ignored) =>
        new HelmIgnore(Encoding.UTF8.GetBytes(rule)).Ignores(path).Should().Be(ignored);

    [Theory]
    [InlineData("**/a")]
    [InlineData("[a")]
    public void AnIgnoreRuleHelmRefusesFailsTheChart(string rule)
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write(".helmignore", rule);

        var error = ((Action)(() => Load(fixture, ""))).Should().Throw<HelmException>().Which;

        error
            .Failure.Should()
            .Be(new HelmFailure(".helmignore", HelmFailureKinds.Chart, $"Helm refuses the rule '{rule}'"));
    }

    /// <summary>harness's own database, open without sharing while harness runs, broke HelmSharp's loader.</summary>
    [Fact]
    public void ALockedFileOutsideTheListIsNeverOpened()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", "a: 1\n");
        fixture.Write(".harness/harness.db-shm", "x", listed: false);
        fixture.Write("locked.txt", "x");
        using var database = Lock(".harness/harness.db-shm");
        using var listed = Lock("locked.txt");

        var (chart, reader) = Load(fixture, "");

        chart.Templates.Should().ContainKey("templates/a.yaml");
        chart.Files.Keys.Should().NotContain(file => file.StartsWith(".harness", StringComparison.Ordinal));
        reader.Notes.Should().NotContain(note => note.Contains("harness.db", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows())
        {
            // and one that is listed costs only itself
            reader.Notes.Should().ContainSingle().Which.Should().Be("locked.txt is left out: it cannot be read");
        }

        FileStream Lock(string file) =>
            new(Path.Combine(fixture.Root, file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void LinksOutOfTheChartAreNotFollowed()
    {
        using var fixture = new HelmFixture();
        using var elsewhere = new HelmFixture();
        elsewhere.Write("secret.txt", "outside the repository");
        fixture.Write("app/Chart.yaml", Chart);
        fixture.Write("app/inside.txt", "inside");
        fixture.Write("other.txt", "outside the chart");
        fixture.Write("app/unlisted.txt", "ignored by Git", listed: false);
        try
        {
            Link("app/files/repository.txt", Path.Combine(fixture.Root, "other.txt"));
            Link("app/files/disk.txt", Path.Combine(elsewhere.Root, "secret.txt"));
            Link("app/files/ignored.txt", Path.Combine(fixture.Root, "app", "unlisted.txt"));
            Link("app/templates/linked.yaml", Path.Combine(fixture.Root, "other.txt"));
            Link("app/files/fine.txt", Path.Combine(fixture.Root, "app", "inside.txt"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this account may not create symbolic links: " + error.Message);
        }

        var (chart, reader) = Load(fixture, "app");

        chart.Files.Keys.Should().Equal("files/fine.txt", "inside.txt");
        chart.Files["files/fine.txt"].Should().Equal(Encoding.UTF8.GetBytes("inside"));
        reader
            .Notes.Should()
            .HaveCount(3)
            .And.NotContain(note => note.Contains(elsewhere.Root, StringComparison.Ordinal));
        reader.Failures.Should().ContainSingle().Which.File.Should().Be("templates/linked.yaml");

        void Link(string path, string target)
        {
            var full = Path.Combine(fixture.Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.CreateSymbolicLink(full, target);
            fixture.List(path);
        }
    }

    [Fact]
    public void ABrokenDependencyIsReportedAndTheChartStillLoads()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("charts/bad/Chart.yaml", "name: bad\n");
        fixture.Write("charts/bad.tgz", "not packed");
        fixture.Write("charts/README.md", "no chart");
        fixture.Write("charts/_partial/x.yaml", "no chart");
        fixture.Write("charts/good/Chart.yaml", "name: good\nversion: 1.0.0\n");

        var (chart, reader) = Load(fixture, "");

        chart.Subcharts.Should().ContainSingle().Which.Name.Should().Be("good");
        reader
            .Failures.Select(failure => (failure.File, failure.Kind))
            .Should()
            .Equal(("charts/bad/Chart.yaml", HelmFailureKinds.Chart), ("charts/bad.tgz", HelmFailureKinds.Unknown));
    }

    [Theory]
    [InlineData("app/../../secret.yaml")]
    [InlineData("app\\..\\secret.yaml")]
    [InlineData("app/c:/secret.yaml")]
    [InlineData("Chart.yaml")]
    public void APackedFileOutsideItsFolderRefusesTheArchive(string name)
    {
        using var fixture = new HelmFixture();
        var archive = HelmFixture.Pack(("app/Chart.yaml", Chart), (name, "x"));

        var unpack = () => Reader(fixture, new()).Unpack(archive);

        unpack.Should().Throw<HelmException>().Which.Kind.Should().Be(HelmFailureKinds.Chart);
    }

    [Fact]
    public void LinksInAnArchiveAreLeftOut()
    {
        using var fixture = new HelmFixture();
        var archive = HelmFixture.Pack(
            new PaxTarEntry(TarEntryType.RegularFile, "app/Chart.yaml")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(Chart)),
            },
            new PaxTarEntry(TarEntryType.SymbolicLink, "app/files/link") { LinkName = "/etc/passwd" },
            new PaxTarEntry(TarEntryType.HardLink, "app/files/hard") { LinkName = "app/Chart.yaml" }
        );

        Reader(fixture, new()).Unpack(archive).Files.Should().BeEmpty();
    }

    [Fact]
    public void AnArchiveThatUnpacksToTooMuchStopsWhileUnpacking()
    {
        using var fixture = new HelmFixture();
        // 40 MB of zeros in a few kilobytes
        var archive = HelmFixture.Pack([
            .. Enumerable
                .Range(0, 10)
                .Select(at => new PaxTarEntry(TarEntryType.RegularFile, $"app/{at}")
                {
                    DataStream = new MemoryStream(new byte[4 * 1024 * 1024]),
                }),
        ]);

        var unpack = () => Reader(fixture, new() { ChartBytes = 10 * 1024 * 1024 }).Unpack(archive);

        archive.Length.Should().BeLessThan(100_000);
        unpack.Should().Throw<HelmException>().Which.Kind.Should().Be(HelmFailureKinds.Limit);
    }

    [Fact]
    public void AChartOverALimitSaysWhichOne()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("a.txt", new string('a', 1000));
        fixture.Write("b.txt", "b");

        Limited(new() { Files = 2 }).Should().Contain("more than the 2 files");
        Limited(new() { ChartBytes = 500 }).Should().Contain("larger than the 500 bytes");
        Limited(new() { Time = TimeSpan.Zero }).Should().Contain("0 s for a chart");
        var reader = Reader(fixture, new() { FileBytes = 500 });
        reader.Load("").Files.Keys.Should().Equal("b.txt");
        reader.Notes.Should().Equal("a.txt is left out: the file is larger than its limit");

        string Limited(HelmLimits limits)
        {
            var error = ((Action)(() => Reader(fixture, limits).Load(""))).Should().Throw<HelmException>().Which;
            error.Kind.Should().Be(HelmFailureKinds.Limit);
            return error.Message;
        }
    }

    [Fact]
    public void ACancelledRequestStopsLoading()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        using var source = new CancellationTokenSource();
        source.Cancel();

        var load = () => new HelmChartReader(fixture.Repository, new(new(), source.Token)).Load("");

        load.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void ARenderedManifestDoesNotPrintItsText() =>
        new HelmManifest("templates/secret.yaml", "password: hunter2").ToString().Should().NotContain("hunter2");

    private static HelmChartReader Reader(HelmFixture fixture, HelmLimits limits) =>
        new(fixture.Repository, HelmValuesTests.Budget(limits));

    private static (HelmChart Chart, HelmChartReader Reader) Load(HelmFixture fixture, string folder)
    {
        var reader = Reader(fixture, new());
        return (reader.Load(folder), reader);
    }
}
