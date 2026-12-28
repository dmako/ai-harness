using System.Diagnostics;
using System.Globalization;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class HelmRendererTests
{
    private const string Chart = "name: probe\nversion: 1.0.0\n";

    private static Task<HelmRenderResult> Render(HelmFixture fixture, HelmRenderRequest request) =>
        new HelmRenderer().RenderAsync(fixture.Repository, request, TestContext.Current.CancellationToken);

    /// <summary>Renders one template, and another beside it that always renders.</summary>
    private static async Task<HelmFailure> Fail(
        string template,
        HelmLimits? limits = null,
        params (string Path, string Text)[] files
    )
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/failing.yaml", template);
        fixture.Write("templates/other.yaml", "b: 1\n");
        foreach (var (path, text) in files)
        {
            fixture.Write(path, text);
        }

        var result = await Render(fixture, new("") { Limits = limits ?? new() });

        result.Manifests.Should().Equal(new HelmManifest("templates/other.yaml", "b: 1"));
        var failure = result.Failures.Should().ContainSingle().Subject;
        failure.File.Should().Be("templates/failing.yaml");
        return failure;
    }

    [Theory]
    [InlineData("constructs")]
    [InlineData("context-copy")]
    [InlineData("files")]
    [InlineData("values-layers")]
    [InlineData("values-scalars")]
    [InlineData("values-switches")]
    public async Task AChartRendersAsHelmRendersIt(string name)
    {
        using var fixture = HelmFixture.Recorded(name);
        var chart = fixture.Prepare(new("chart")).Chart.Name;

        var result = await Render(
            fixture,
            new("chart")
            {
                ReleaseName = "release",
                Namespace = "fixtures",
                ValueFiles = fixture.ValueFiles,
            }
        );

        result.Failures.Should().BeEmpty();
        result
            .Manifests.Select(one => ($"{chart}/{one.Template}", one.Text + "\n"))
            .Should()
            .BeEquivalentTo(fixture.RecordedDocuments());
    }

    [Fact]
    public async Task ManifestsNameTheirTemplateAndNotesAreNoManifest()
    {
        using var fixture = new HelmFixture();
        fixture.Write("app/Chart.yaml", Chart);
        fixture.Write("app/values.yaml", "a: 1\nb: 1\nc: 1\n");
        fixture.Write("one.yaml", "b: 2\nc: 2\n");
        fixture.Write("two.yaml", "c: 3\n");
        fixture.Write("app/templates/_part.tpl", """{{ define "part" }}x{{ end }}""");
        fixture.Write("app/templates/NOTES.txt", "not a manifest: {{ .Values.a }}");
        fixture.Write("app/templates/empty.yaml", "{{ if false }}a: 1{{ end }}\n");
        fixture.Write("app/templates/sub/two.yaml", "a: {{ .Values.a }}{{ .Values.b }}{{ .Values.c }}\n---\nb: x\n");

        var result = await Render(fixture, new("app") { ValueFiles = ["one.yaml", "two.yaml"] });

        result.Failures.Should().BeEmpty();
        result
            .Manifests.Should()
            .Equal(new("templates/sub/two.yaml", "a: 123"), new HelmManifest("templates/sub/two.yaml", "b: x"));
        result.Rendered.Should().Be(3);
    }

    [Theory]
    [InlineData("""a: {{ required "a name is needed" .Values.name }}""", HelmFailureKinds.Chart, "a name is needed")]
    [InlineData("""a: {{ fail "not like this" }}""", HelmFailureKinds.Chart, "not like this")]
    [InlineData("""a: {{ include "missing" . }}""", HelmFailureKinds.Chart, "missing")]
    [InlineData("a: {{ .Values.a.b.c }}", HelmFailureKinds.Chart, "nil pointer")]
    [InlineData("a: {{ if }}", HelmFailureKinds.Chart, "line 1")]
    [InlineData("""a: {{ derivePassword 1 "long" "a" "b" "c" }}""", HelmFailureKinds.Unsupported, "derivePassword")]
    [InlineData("""a: {{ regexMatch "(a|)*" "a" }}""", HelmFailureKinds.Unsupported, "regular expression")]
    [InlineData("a: {{ noSuchFunction 1 }}", HelmFailureKinds.Unknown, "noSuchFunction")]
    [InlineData("a: b: c", HelmFailureKinds.Unknown, "not YAML")]
    [InlineData("- a", HelmFailureKinds.Unknown, "not YAML")]
    public async Task AFailingTemplateSaysWhoseFaultItIsAndKeepsTheOthers(string text, string kind, string reason)
    {
        var failure = await Fail(text);

        failure.Kind.Should().Be(kind);
        failure.Reason.Should().Contain(reason);
    }

    [Fact]
    public async Task ADocumentThatIsNoYamlKeepsTheOthersOfItsFile()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", "a: 1\n---\nb: c: d\n---\ne: 1\n");

        var result = await Render(fixture, new(""));

        result.Manifests.Select(one => one.Text).Should().Equal("a: 1", "e: 1");
        result.Failures.Should().ContainSingle().Which.Reason.Should().Contain("document 2");
    }

    [Fact]
    public async Task AnUnreadableFileDoesNotMakeAMissingTemplateTheChartsFault()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/_a.tpl", """{{ define "a" }}{{ 1i }}{{ end }}""");
        fixture.Write("templates/b.yaml", """b: {{ include "a" . }}""");

        var result = await Render(fixture, new(""));

        result
            .Failures.Select(one => (one.File, one.Kind))
            .Should()
            .Equal(("templates/_a.tpl", HelmFailureKinds.Unsupported), ("templates/b.yaml", HelmFailureKinds.Unknown));
    }

    [Fact]
    public async Task WhatNeedsAMissingDependencySaysSo()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "Chart.yaml",
            Chart + "dependencies:\n- name: common\n  version: 1.x\n  repository: https://charts.example/x\n"
        );
        fixture.Write("templates/a.yaml", """a: {{ include "common.name" . }}""");
        fixture.Write("templates/b.yaml", "b: {{ .Values.common.port.number }}");
        fixture.Write("templates/c.yaml", "c: 1");

        var missing = await Render(fixture, new(""));

        missing.Dependencies.Should().ContainSingle().Which.State.Should().Be(HelmDependencyStates.Missing);
        missing.Failures.Select(one => one.Kind).Should().OnlyContain(kind => kind == HelmFailureKinds.Dependency);
        missing.Failures.Should().HaveCount(2);
        missing.Manifests.Should().ContainSingle();

        var supplied = await Render(
            fixture,
            new("")
            {
                Archives =
                [
                    HelmFixture.Pack(
                        ("common/Chart.yaml", "name: common\nversion: 1.2.0\n"),
                        ("common/values.yaml", "port: {number: 80}\n"),
                        ("common/templates/_a.tpl", """{{ define "common.name" }}supplied{{ end }}""")
                    ),
                ],
            }
        );

        supplied.Failures.Should().BeEmpty();
        supplied.Manifests.Select(one => one.Text).Should().Equal("a: supplied", "b: 80", "c: 1");
    }

    [Theory]
    [InlineData("""{{ define "a" }}{{ include "a" . }}{{ end }}a: {{ include "a" . }}""", "deep")]
    [InlineData("""{{ define "a" }}{{ template "a" . }}{{ end }}a: {{ template "a" . }}""", "deep")]
    [InlineData("""{{ $d := dict }}{{ $_ := set $d "t" "{{ tpl .t . }}" }}a: {{ tpl $d.t $d }}""", "deep")]
    [InlineData("""{{ $d := dict }}{{ $_ := set $d "d" $d }}a: {{ toYaml $d }}""", "harness allows")]
    [InlineData("""{{ $d := dict }}{{ $_ := set $d "d" $d }}a: {{ toJson $d }}""", "harness allows")]
    [InlineData("""{{ $d := dict }}{{ $_ := set $d "d" $d }}a: {{ $d }}""", "harness allows")]
    [InlineData("""{{ $d := dict }}{{ $_ := set $d "d" $d }}a: {{ deepCopy $d }}""", "harness allows")]
    [InlineData(
        """{{ $d := dict }}{{ $_ := set $d "d" $d }}a: {{ merge (dict "d" (dict "d" (dict))) $d $d }}""",
        "harness allows"
    )]
    [InlineData(
        """{{ $d := dict }}{{ $_ := set $d "d" $d }}{{ $e := dict }}{{ $_ := set $e "d" $e }}a: {{ deepEqual $d $e }}""",
        "harness allows"
    )]
    [InlineData(
        """{{ $s := "xxxxxxxxxx" }}{{ range until 100 }}{{ $s = print $s $s }}{{ end }}a: {{ $s }}""",
        "harness allows"
    )]
    [InlineData("""{{ $l := list 1 }}{{ range until 100 }}{{ $l = concat $l $l }}{{ end }}a: 1""", "harness allows")]
    [InlineData("a: {{ range until 100000 }}{{ range until 100000 }}{{ end }}{{ end }}", "harness allows")]
    [InlineData("a: {{ range 9000000000000000000 }}{{ end }}", "longer than")]
    [InlineData("a: {{ range 9000000000000000000 }}{{ $x := 1 }}{{ end }}", "longer than")]
    [InlineData("""a: {{ repeat 2000000000 "x" }}""", "harness allows")]
    [InlineData("""a: {{ repeat 9000000000000000000 "xx" }}""", "harness allows")]
    [InlineData("""a: {{ indent 2000000000 "x" }}""", "harness allows")]
    [InlineData("""a: {{ nindent 100000 (repeat 100000 "\n") }}""", "harness allows")]
    [InlineData("""a: {{ replace "" (repeat 100000 "x") (repeat 100000 "y") }}""", "harness allows")]
    [InlineData("""a: {{ regexReplaceAll "" (repeat 100000 "y") (repeat 100000 "x") }}""", "harness allows")]
    [InlineData("""a: {{ join (repeat 100000 "x") (until 100000) }}""", "harness allows")]
    [InlineData("a: {{ until 9000000000000000000 }}", "harness allows")]
    [InlineData("a: {{ untilStep -9000000000000000000 9000000000000000000 1 }}", "harness allows")]
    [InlineData("a: {{ seq 9000000000000000000 }}", "harness allows")]
    [InlineData("a: {{ randAlphaNum 2000000000 }}", "harness allows")]
    [InlineData("a: {{ randBytes 2000000000 }}", "harness allows")]
    [InlineData("""a: {{ range until 1000 }}{{ printf "%999999d" 1 }}{{ end }}""", "harness allows")]
    [InlineData("""a: {{ range until 1000 }}{{ repeat 100000 "x" }}{{ end }}""", "harness allows")]
    public async Task ARenderThatNeverEndsOrGrowsWithoutEndStops(string template, string reason)
    {
        var watch = Stopwatch.StartNew();
        // depth stops it, not time, so a busy machine may take longer than the limit to get there
        var clock = reason is "deep" ? new LateClock(new TaskCompletionSource().Task) : TimeProvider.System;

        var failure = await Fail(template, new() { Time = TimeSpan.FromSeconds(3), Clock = clock });

        failure.Kind.Should().Be(HelmFailureKinds.Limit);
        failure.Reason.Should().Contain(reason);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task AWidthOverWhatGoTakesIsUnsupported() =>
        (await Fail("""a: {{ printf "%2000000d" 1 }}""")).Kind.Should().Be(HelmFailureKinds.Unsupported);

    [Fact]
    public async Task ARegularExpressionCannotBacktrackWithoutEnd()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write(
            "templates/a.yaml",
            """a: {{ regexMatch "^(a+)+$" (print (repeat 100000 "a") "b") }}{{ regexMatch "^(a|aa)+$" (print (repeat 100000 "a") "b") }}"""
        );
        var watch = Stopwatch.StartNew();

        var result = await Render(fixture, new(""));

        result.Manifests.Should().ContainSingle().Which.Text.Should().Be("a: falsefalse");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ManifestsTooLongTogetherStopAndTheEarlierOnesStay()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", """a: {{ repeat 600 "x" }}""");
        fixture.Write("templates/b.yaml", """a: {{ repeat 600 "x" }}""");

        var result = await Render(fixture, new("") { Limits = new() { Output = 1000 } });

        result.Manifests.Should().ContainSingle();
        var failure = result.Failures.Should().ContainSingle().Subject;
        failure.Kind.Should().Be(HelmFailureKinds.Limit);
        failure.Reason.Should().Contain("1000");
    }

    [Fact]
    public async Task ACancelledRenderEndsItsThread()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", "a: {{ range 9000000000000000000 }}{{ end }}");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var repository = fixture.Repository;

        // the task ends only where the thread of the render does, so a cancelled one leaves nothing running
        var render = () =>
            new HelmRenderer().RenderAsync(
                repository,
                new("") { Limits = new() { Time = TimeSpan.FromMinutes(5) } },
                cancellation.Token
            );

        await render.Should().ThrowAsync<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task NothingIsLookedUp()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write(
            "templates/a.yaml",
            """a: "{{ getHostByName "localhost" }}{{ lookup "v1" "Secret" "x" "y" | len }}" """
        );

        var result = await Render(fixture, new(""));

        result.Manifests.Should().ContainSingle().Which.Text.Should().Be("a: \"0\"");
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("../../secret.txt")]
    [InlineData("files/../../secret.txt")]
    [InlineData("/secret.txt")]
    [InlineData("files/linked.txt")]
    [InlineData("linked/secret.txt")]
    public async Task ATemplateReadsNothingOutsideItsChart(string path)
    {
        using var fixture = new HelmFixture();
        fixture.Write("secret.txt", "outside");
        fixture.Write("outside/secret.txt", "outside", listed: false);
        fixture.Write("app/Chart.yaml", Chart);
        fixture.Write("app/files/a.txt", "inside");
        fixture.Write(
            "app/templates/a.yaml",
            $$$"""a: "{{ .Files.Get "{{{path}}}" }}{{ range $p, $_ := .Files.Glob "**secret*" }}{{ $p }}{{ end }}{{ .Files.Get "files/a.txt" }}" """
        );
        try
        {
            File.CreateSymbolicLink(
                Path.Combine(fixture.Root, "app/files/linked.txt"),
                Path.Combine(fixture.Root, "secret.txt")
            );
            Directory.CreateSymbolicLink(
                Path.Combine(fixture.Root, "app/linked"),
                Path.Combine(fixture.Root, "outside")
            );
            fixture.List("app/files/linked.txt");
            fixture.List("app/linked/secret.txt");
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            Assert.SkipWhen(
                path.Contains("linked", StringComparison.Ordinal),
                "links need a right Windows does not give"
            );
        }

        var result = await Render(fixture, new("app"));

        result.Manifests.Should().ContainSingle().Which.Text.Should().Be("a: \"inside\"");
    }

    [Fact]
    public async Task ARepositoryWhoseDatabaseIsInUseRenders()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", "a: {{ len .Files }}");
        fixture.Write(".harness/harness.db-shm", "locked", listed: false);
        using var locked = new FileStream(
            Path.Combine(fixture.Root, ".harness/harness.db-shm"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None
        );

        var result = await Render(fixture, new(""));

        result.Failures.Should().BeEmpty();
        result.Manifests.Should().ContainSingle().Which.Text.Should().Be("a: 0");
    }

    [Fact]
    public async Task RandomValuesAreMarkedPlaceholdersAndAlwaysTheSame()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write(
            "templates/a.yaml",
            """
            password: {{ randAlphaNum 11 }}
            id: {{ uuidv4 }}
            year: {{ now | date "2006" | quote }}
            ca: {{ (genCA "a" 1).Cert | b64enc }}
            """
        );

        var first = await Render(fixture, new(""));
        var second = await Render(fixture, new(""));

        first.Manifests.Should().Equal(second.Manifests);
        first.Manifests[0].Text.Should().Contain("password: PLACEHOLDER").And.Contain("year: \"2000\"");
        first.Notes.Should().HaveCount(4).And.Contain(note => note.StartsWith("genCA ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChartForAnotherKubernetesIsNoted()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart + "kubeVersion: '>=99.0.0'\n");
        fixture.Write("templates/a.yaml", "a: 1");

        var result = await Render(fixture, new(""));

        result.Manifests.Should().ContainSingle();
        result.Notes.Should().ContainSingle().Which.Should().Contain("99.0.0");
    }

    [Fact]
    public async Task AFolderWithoutAChartIsRefused()
    {
        using var fixture = new HelmFixture();
        fixture.Write("values.yaml", "a: 1");

        var repository = fixture.Repository;

        var render = () =>
            new HelmRenderer().RenderAsync(repository, new("nope"), TestContext.Current.CancellationToken);

        await render.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RendersRunBesideOneAnother()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("templates/a.yaml", "a: {{ .Release.Name }}");
        var repository = fixture.Repository;
        List<string> names = [];

        await Parallel.ForAsync(0, 16, TestContext.Current.CancellationToken, async (at, token) =>
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"r{at}");
            var result = await new HelmRenderer().RenderAsync(repository, new("") { ReleaseName = name }, token);
            result.Manifests[0].Text.Should().Be($"a: {name}");
            lock (names)
            {
                names.Add(name);
            }
        });

        names.Should().HaveCount(16);
    }
}
