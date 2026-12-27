using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Problems of charts as findings (TASK-0307): each kind, and what must stay silent.</summary>
public sealed class ChartProblemTests
{
    private const string Chart = "name: shop\nversion: 1.0.0\n";

    private static async Task<ChartFindings> ReadAsync(HelmFixture fixture, DeploymentConfiguration? settings = null) =>
        await new ChartProblems(
            new HelmRenderer(),
            new HelmChartCache(Path.Combine(fixture.Root, "no-cache")),
            settings ?? new()
        ).ReadAsync(fixture.Repository, TestContext.Current.CancellationToken);

    private static async Task<IReadOnlyList<ArchitectureFinding>> FindAsync(
        HelmFixture fixture,
        DeploymentConfiguration? settings = null
    ) => (await ReadAsync(fixture, settings)).Findings;

    private static HelmFixture Shop(string template, string chart = Chart, string folder = "deploy/")
    {
        var fixture = new HelmFixture();
        fixture.Write(folder + "Chart.yaml", chart);
        fixture.Write(folder + "templates/web.yaml", template);
        return fixture;
    }

    private static string Web(string container, string name = "web") => $$$"""
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: {{{name}}}}
        spec: {template: {metadata: {labels: {app: {{{name}}}}}, spec: {containers: [{name: web, {{{container}}}}]} } }

        """;

    private const string Ingress = """
        apiVersion: networking.k8s.io/v1
        kind: Ingress
        metadata: {name: web}
        spec: {defaultBackend: {service: {name: base, port: {number: 80}}}}
        """;

    private const string Limits = "resources: {limits: {memory: 1Gi}}";

    [Fact]
    public async Task ATemplateTheChartMakesFailIsOneFindingThatNamesItsEnvironments()
    {
        using var fixture = Shop("a: {{ required \"web.host is required\" .Values.host }}\n");
        fixture.Write("deploy/values-dev.yaml", "x: 1\n");
        fixture.Write("deploy/values-prod.yaml", "x: 2\n");
        fixture.Write("deploy/values-test.yaml", "host: shop.example\n");

        var found = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        found.Kind.Should().Be("chart-template");
        found.Level.Should().Be("problem");
        found.Project.Should().Be("deploy");
        found.Key.Should().Be("chart-template:deploy/Chart.yaml#deploy/templates/web.yaml");
        found
            .Title.Should()
            .Be("deploy/templates/web.yaml: does not render in dev and prod, it says \"web.host is required\"");
        found.Evidence.Should().Equal("deploy/templates/web.yaml:1 (it says \"web.host is required\", in dev, prod)");

        // the same problem further down keeps its key
        fixture.Write("deploy/templates/web.yaml", "\n\n\na: {{ required \"web.host is required\" .Values.host }}\n");
        var moved = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        moved.Key.Should().Be(found.Key);
        moved.Evidence![0].Should().StartWith("deploy/templates/web.yaml:4 ");
    }

    [Fact]
    public async Task AMissingIncludedTemplateIsAProblemWithAnyValues()
    {
        using var fixture = Shop("a: {{ include \"shop.labels\" . }}\n");
        var found = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        found.Level.Should().Be("problem");
        found.Title.Should().EndWith("does not render, the template shop.labels is not defined");
    }

    [Fact]
    public async Task ATemplateThatIsNoTemplateIsAProblemAtItsLine()
    {
        using var fixture = Shop("a: 1\nb: {{ if }}\n");
        var found = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        found.Level.Should().Be("problem");
        found.Evidence.Should().Equal("deploy/templates/web.yaml:2 (its template syntax is wrong)");
    }

    /// <summary>Ten templates that include one helper that fails have one problem.</summary>
    [Fact]
    public async Task AHelperThatFailsIsOneFindingForAllThatIncludeIt()
    {
        using var fixture = Shop("a: {{ include \"host\" . }}\n");
        fixture.Write("deploy/templates/other.yaml", "b: {{ include \"host\" . }}\n");
        fixture.Write(
            "deploy/templates/_all.tpl",
            "{{ define \"host\" }}{{ required \"host is required\" .Values.host }}{{ end }}\n"
        );
        fixture.Write("deploy/values-dev.yaml", "x: 1\n");
        var found = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        found.Title.Should().StartWith("deploy/templates/_all.tpl: 2 templates stop there in dev");
        found.Measure.Should().Be(2);
    }

    [Fact]
    public async Task WhatTheChartsOwnValuesLackIsOnlyANote()
    {
        using var fixture = Shop("a: {{ required \"host is required\" .Values.host }}\n");
        var found = (await FindAsync(fixture)).Should().ContainSingle().Subject;
        found.Level.Should().Be("info");
        found.Title.Should().Contain("with the chart's own values alone");
    }

    /// <summary>A reason can quote a value, or a piece of a long one: only what stands in a template is repeated.</summary>
    [Fact]
    public async Task AReasonThatCouldHoldAValueIsNotRepeated()
    {
        using var fixture = Shop("a: {{ fail (printf \"cannot use %s\" .Values.host) }}\n");
        fixture.Write("deploy/values.yaml", "host: planted-value-7\n");
        var found = JsonSerializer.Serialize(await FindAsync(fixture));
        found.Should().Contain("chart-template").And.NotContain("plant").And.NotContain("cannot use");
    }

    /// <summary>Valid Helm that harness cannot evaluate, and a Service that the same template may have made.</summary>
    [Fact]
    public async Task UnsupportedHelmIsNoProblem()
    {
        using var fixture = Shop("a: {{ derivePassword 1 \"long\" \"master\" \"user\" \"example.com\" }}\n");
        fixture.Write("deploy/templates/ingress.yaml", Ingress);
        var rendered = await new HelmDeploymentReader(
            new HelmRenderer(),
            new HelmChartCache(Path.Combine(fixture.Root, "no-cache"))
        ).ReadAsync(fixture.Repository, "deploy", "default", TestContext.Current.CancellationToken);
        rendered.Deployment.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Unsupported);
        (await FindAsync(fixture)).Should().BeEmpty();
    }

    [Fact]
    public async Task WhatAMissingDependencyLeavesUnknownIsNoProblem()
    {
        using var fixture = Shop(
            "a: {{ include \"base.name\" . }}\n",
            Chart + "dependencies: [{name: base, version: 1.2.3, repository: 'https://charts.example.com'}]\n"
        );
        // the missing chart may have the Service
        fixture.Write("deploy/templates/ingress.yaml", Ingress);
        (await FindAsync(fixture)).Should().BeEmpty();
        // with nothing missing the same reference is one
        fixture.Write("deploy/Chart.yaml", Chart);
        fixture.Write("deploy/templates/web.yaml", "");
        (await FindAsync(fixture)).Should().ContainSingle().Which.Kind.Should().Be("resource-reference");
    }

    [Theory]
    [InlineData("1.4.x", null, "the dependency base is a version range without a Chart.lock")]
    [InlineData("~1.4.0", "2.0.0", "Chart.lock does not fit the dependency base")]
    [InlineData("1.4.2", "1.4.1", "Chart.lock does not fit the dependency base")]
    [InlineData("1.4.x", "1.4.7", null)]
    [InlineData("1.4.2", null, null)]
    public async Task ADependencyNeedsAVersionThatStaysTheSame(string range, string? locked, string? problem)
    {
        using var fixture = Shop(
            "",
            Chart + $"dependencies:\n- name: base\n  version: {range}\n  repository: https://charts.example.com\n"
        );
        if (locked is not null)
        {
            fixture.Write(
                "deploy/Chart.lock",
                $"dependencies:\n- name: base\n  version: {locked}\n  repository: https://charts.example.com\n"
            );
        }

        var found = await FindAsync(fixture);
        if (problem is null)
        {
            found.Should().BeEmpty();
            return;
        }

        found.Should().ContainSingle().Which.Title.Should().Be("Chart shop: " + problem);
        found[0].Kind.Should().Be("chart-dependency");
        found[0].Evidence.Should().Equal($"deploy/Chart.yaml:4 (base {range})");
    }

    /// <summary>A chart in Git is always the same one, and a folder has no versions.</summary>
    [Fact]
    public async Task ADependencyThatIsInTheRepositoryNeedsNoLock()
    {
        using var fixture = Shop(
            "",
            Chart
                + "dependencies: [{name: base, version: 1.x, repository: 'https://charts.example.com'}, "
                + "{name: near, version: 1.x, repository: 'file://../near'}]\n"
        );
        fixture.Write("deploy/charts/base/Chart.yaml", "name: base\nversion: 1.2.0\n");
        (await FindAsync(fixture)).Should().BeEmpty();
    }

    [Fact]
    public async Task AChartAtTheRootNeedsAHelmignore()
    {
        using var fixture = Shop("", folder: "");
        (await FindAsync(fixture)).Should().ContainSingle().Which.Kind.Should().Be("chart-package");
        fixture.Write(".helmignore", ".git/\n");
        (await FindAsync(fixture)).Should().BeEmpty();

        using var inside = Shop("");
        (await FindAsync(inside)).Should().BeEmpty("only the chart's folder gets packaged");
    }

    [Fact]
    public async Task ACredentialIsNamedByItsKeyWithEveryFileThatHasIt()
    {
        using var fixture = Shop("a: {{ .Values.mail.password }}\n");
        fixture.Write("deploy/values-dev.yaml", "mail: {password: planted-value-7}\n");
        fixture.Write("deploy/values-prod.yaml", "mail: {password: planted-value-8}\n");
        fixture.Write("deploy/values-test.yaml", "mail: {password: changeme}\n");

        var found = await FindAsync(fixture);
        var one = found.Should().ContainSingle().Subject;
        one.Kind.Should().Be("chart-credential");
        one.Key.Should().Be("chart-credential:deploy/Chart.yaml#mail.password");
        one.Title.Should().Be("mail.password: looks like a plain credential in 2 value files");
        one.Evidence.Should()
            .Equal("deploy/values-dev.yaml (mail.password)", "deploy/values-prod.yaml (mail.password)");
        JsonSerializer.Serialize(found).Should().NotContain("plant");
    }

    [Fact]
    public async Task WorkloadsOfOneTemplateAreOneFindingPerKind()
    {
        using var fixture = Shop("{{ range .Values.apps }}\n---\n" + Web("image: web", "{{ . }}") + "{{ end }}\n");
        fixture.Write("deploy/values-dev.yaml", "apps: [web, api]\n");
        fixture.Write("deploy/values-prod.yaml", "apps: [web, api, mail]\n");

        var found = await FindAsync(fixture);
        found
            .Select(one => (one.Key, one.Title, one.Measure))
            .Should()
            .BeEquivalentTo([
                (
                    "container-image:deploy/templates/web.yaml#Deployment",
                    "3 Deployments in deploy/templates/web.yaml: web has no tag in every environment",
                    3
                ),
                (
                    "container-resources:deploy/templates/web.yaml#Deployment",
                    "3 Deployments in deploy/templates/web.yaml: no resource requests or limits in every environment",
                    3
                ),
            ]);
        found[0]
            .Evidence.Should()
            .Contain("deploy/templates/web.yaml (Deployment web, container web: web has no tag, in dev, prod)")
            .And.Contain("deploy/templates/web.yaml (Deployment mail, container web: web has no tag, in prod)");
    }

    [Fact]
    public async Task AServiceInFrontNeedsAReadinessProbe()
    {
        const string Service =
            "---\napiVersion: v1\nkind: Service\nmetadata: {name: web}\nspec: {selector: {app: web}}\n";
        using var fixture = Shop(Web("image: 'web:1', " + Limits) + Service);
        (await FindAsync(fixture)).Should().ContainSingle().Which.Kind.Should().Be("container-probe");
        using var probed = Shop(Web("image: 'web:1', readinessProbe: {exec: {}}, " + Limits) + Service);
        (await FindAsync(probed)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("existingConfigMap: settings", 0)]
    [InlineData("externalServices: {main: settings}", 0)]
    [InlineData("config: {create: false, name: settings}", 0)]
    [InlineData("config: {create: true, name: settings}", 1)]
    public async Task AReferenceToNothingIsAProblemUnlessTheChartCallsItExternal(string values, int count)
    {
        using var fixture = Shop(Web("image: 'web:1', envFrom: [{configMapRef: {name: settings}}], " + Limits));
        fixture.Write("deploy/values.yaml", values + "\n");
        var found = await FindAsync(fixture);
        found.Should().HaveCount(count);
        if (count > 0)
        {
            found[0]
                .Key.Should()
                .Be("resource-reference:deploy/templates/web.yaml#Deployment.apps/web|uses|ConfigMap/settings");
            found[0].Title.Should().Be("Deployment web: ConfigMap settings is not there");
        }
    }

    [Fact]
    public async Task WhatAnotherChartOfTheRepositoryDeclaresIsThere()
    {
        using var fixture = Shop(Web("image: 'web:1', envFrom: [{configMapRef: {name: settings}}], " + Limits));
        fixture.Write("base/Chart.yaml", "name: base\nversion: 1.0.0\n");
        fixture.Write("base/templates/a.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: settings}\n");
        (await FindAsync(fixture)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("test/deploy/")]
    [InlineData("ci/fixtures/shop/")]
    [InlineData("examples/shop/")]
    public async Task ChartsOfTestsAndExamplesAreNotLookedAt(string folder)
    {
        using var fixture = Shop(Web("image: web"), folder: folder);
        (await FindAsync(fixture)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheConfigurationSetsTheLevelsAndSwitchesKindsOff()
    {
        using var fixture = Shop(Web("image: web"));
        (await FindAsync(fixture, new() { Image = "problem", Resources = "off" }))
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<ArchitectureFinding>(one => one.Kind == "container-image" && one.Level == "problem");
        (await FindAsync(fixture, new() { Image = "off", Resources = "off" })).Should().BeEmpty();
    }

    /// <summary>A chart that never ends costs a part of the time, and the others are read all the same.</summary>
    [Fact]
    public async Task ASlowChartIsBoundedAndKeepsWhatWasFoundInItBefore()
    {
        using var fixture = Shop(
            "{{ range $a := until 100000 }}{{ range $b := until 100000 }}{{ $c := add $a $b }}{{ end }}{{ end }}\n"
        );
        fixture.Write("other/Chart.yaml", "name: other\nversion: 1.0.0\n");
        fixture.Write("other/templates/web.yaml", Web("image: web, " + Limits));

        var clock = new SlowChart("deploy");
        var read = await new ChartProblems(
            clock.Renderer,
            new HelmChartCache(Path.Combine(fixture.Root, "no-cache")),
            new() { TimeoutMs = 2_000_000 },
            clock
        ).ReadAsync(fixture.Repository, TestContext.Current.CancellationToken);
        read.Findings.Should().ContainSingle().Which.Project.Should().Be("other");
        read.Findings.Should().NotContain(one => one.Kind == "chart-template", "a limit is harness's, not the chart's");
        read.Unread.Should().Equal("deploy");
        read.Stands(new() { Kind = "container-image", Project = "deploy" }).Should().BeTrue();
        read.Stands(new() { Kind = "chart-credential", Project = "deploy" }).Should().BeFalse();
        read.Stands(new() { Kind = "container-image", Project = "other" }).Should().BeFalse();
    }

    /// <summary>When the time is over before a chart's own files are read, what was found in them stands too.</summary>
    [Fact]
    public async Task AChartWithoutTimeToReadItsFilesKeepsWhatWasFoundInThem()
    {
        using var fixture = Shop(Web("image: 'web:1', " + Limits));
        var clock = new SlowChart("deploy");
        clock.Run();
        var read = await new ChartProblems(
            new HelmRenderer(),
            new HelmChartCache(Path.Combine(fixture.Root, "no-cache")),
            new() { TimeoutMs = 1 },
            clock
        ).ReadAsync(fixture.Repository, TestContext.Current.CancellationToken);
        read.Unread.Should().Equal("deploy");
        read.Stands(new() { Kind = "chart-credential", Project = "deploy" }).Should().BeTrue();
        read.Stands(new() { Kind = "chart-credential", Project = "other" }).Should().BeFalse();
    }

    /// <summary>
    /// A clock for one chart that takes long, however fast or busy the machine is: time stands still until another chart
    /// is rendered, then every look at it is 50 s later than the last. The limit is as long, because a regular expression
    /// gets what is left of it as a timeout in real time.
    /// </summary>
    private sealed class SlowChart(string slow) : TimeProvider
    {
        private readonly TaskCompletionSource _other = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _now;
        private int _runs;

        public IHelmRenderer Renderer => new Charts(this);

        public void Run() => Volatile.Write(ref _runs, 1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() =>
            Volatile.Read(ref _runs) is 0
                ? Volatile.Read(ref _now)
                : Interlocked.Add(ref _now, 50 * TimeSpan.TicksPerSecond);

        private sealed class Charts(SlowChart clock) : IHelmRenderer
        {
            private readonly HelmRenderer _renderer = new();

            IReadOnlyList<HelmChartInfo> IHelmRenderer.Charts(AnalysisRepository repository) =>
                _renderer.Charts(repository);

            public async Task<HelmRenderResult> RenderAsync(
                AnalysisRepository repository,
                HelmRenderRequest request,
                CancellationToken token
            ) => await clock.RenderAsync(_renderer, repository, request, token);
        }

        private async Task<HelmRenderResult> RenderAsync(
            HelmRenderer renderer,
            AnalysisRepository repository,
            HelmRenderRequest request,
            CancellationToken token
        )
        {
            if (request.Chart == slow)
            {
                await _other.Task.WaitAsync(token);
                Run();
                return await renderer.RenderAsync(repository, request, token);
            }

            var rendered = await renderer.RenderAsync(repository, request, token);
            _other.TrySetResult();
            return rendered;
        }
    }
}
