using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.Kubernetes;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>No value of a Secret gets into what is kept or answered, wherever the Secret stands (TASK-0305).</summary>
public sealed class KubernetesSecretTests
{
    private const string Planted = "Pl4nted-Value-9";

    private static readonly string Encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Planted));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Everything(KubernetesSet set) =>
        JsonSerializer.Serialize(set.Resources)
        + JsonSerializer.Serialize(set.Links)
        + JsonSerializer.Serialize(set.Failures)
        + string.Concat(set.Yaml.Values.Select(Encoding.UTF8.GetString));

    [Theory]
    [InlineData("data", "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\ndata: {password: ENC}\n")]
    [InlineData("string data", "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\nstringData: {password: RAW}\n")]
    [InlineData(
        "nested data",
        "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\nstringData: {password: {deep: RAW}}\n"
    )]
    [InlineData("data that is no table", "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\ndata: [password, RAW]\n")]
    [InlineData("a misspelt field", "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\nStringdata: {password: RAW}\n")]
    [InlineData("a misspelt kind", "apiVersion: v1\nkind: secret\nmetadata: {name: a}\ndata: {password: ENC}\n")]
    [InlineData("an unknown kind", "apiVersion: v1\nkind: Secrett\nmetadata: {name: a}\nstringData: {password: RAW}\n")]
    [InlineData("a comment", "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\ndata: {password: x} # RAW\n")]
    [InlineData(
        "an anchor",
        "apiVersion: v1\nkind: Secret\nmetadata: {name: a}\ndata: {password: &p RAW, other: *p}\n"
    )]
    [InlineData(
        "a list",
        "apiVersion: v1\nkind: List\nitems: [{apiVersion: v1, kind: Secret, metadata: {name: a}, data: {password: ENC}}]\n"
    )]
    [InlineData(
        "a typed list",
        "apiVersion: v1\nkind: SecretList\nitems: [{metadata: {name: a}, data: {password: ENC}}]\n"
    )]
    [InlineData(
        "kubectl's annotation",
        "apiVersion: v1\nkind: Secret\nmetadata: {name: a, annotations: {kubectl.kubernetes.io/last-applied-configuration: '{\"kind\":\"Secret\",\"data\":{\"password\":\"ENC\"}}'}}\ndata: {password: ENC}\n"
    )]
    [InlineData(
        "that annotation elsewhere",
        "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: a, annotations: {kubectl.kubernetes.io/last-applied-configuration: 'password RAW'}}\n"
    )]
    [InlineData(
        "text in a ConfigMap",
        "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: a}\ndata: {secret.yaml: \"kind: Secret\\nstringData:\\n  password: RAW\\n\"}\n"
    )]
    [InlineData(
        "a resource an operator creates",
        "apiVersion: example.test/v1\nkind: Object\nmetadata: {name: a}\nspec: {manifests: [{apiVersion: v1, kind: Secret, metadata: {name: password}, data: {password: ENC}}]}\n"
    )]
    [InlineData(
        "a list in a resource",
        "apiVersion: example.test/v1\nkind: Object\nmetadata: {name: a}\nspec: {manifest: {kind: SecretList, items: [{data: {password: ENC}}]}}\n"
    )]
    [InlineData(
        "an ExternalSecret's template",
        "apiVersion: external-secrets.io/v1\nkind: ExternalSecret\nmetadata: {name: a}\nspec: {target: {template: {data: {password: 'user:RAW'}, templateFrom: [{literal: RAW}]}}}\n"
    )]
    [InlineData(
        "a SealedSecret's template",
        "apiVersion: bitnami.com/v1alpha1\nkind: SealedSecret\nmetadata: {name: a}\nspec: {template: {data: {password: RAW}}}\n"
    )]
    [InlineData("YAML that cannot be read", "apiVersion: v1\nkind: Secret\nstringData: {password: \"RAW\n")]
    [InlineData("an unquoted asterisk", "apiVersion: v1\nkind: Secret\nstringData:\n  password: *RAW\n")]
    public void AValueIsGoneWhereverTheSecretStands(string where, string text)
    {
        var set = KubernetesReaderTests.Read(
            text.Replace("RAW", Planted, StringComparison.Ordinal).Replace("ENC", Encoded, StringComparison.Ordinal)
        );

        Everything(set).Should().NotContain(Planted, where).And.NotContain(Encoded, where);
        (set.Resources.Count + set.Failures.Count).Should().BePositive();
    }

    [Fact]
    public void TheKeysStayAndOtherResourcesKeepTheirValues()
    {
        var set = KubernetesReaderTests.Read(
            """
            apiVersion: v1
            kind: Secret
            metadata: {name: a, labels: {app: web}}
            type: kubernetes.io/basic-auth
            data: {username: eA==, password: ""}
            stringData: {extra: x}
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: b}
            data: {secretName: visible, note: "kind: Secretive"}
            ---
            apiVersion: gateway.networking.k8s.io/v1
            kind: Gateway
            metadata: {name: c}
            spec: {listeners: [{tls: {certificateRefs: [{kind: Secret, name: cert}]}}]}
            """
        );

        set.Resources[0].Keys.Should().Equal("extra", "password", "username");
        set.Resources[0].Type.Should().Be("kubernetes.io/basic-auth");
        Encoding
            .UTF8.GetString(set.Yaml["Secret/a"])
            .Should()
            .Be(
                """
                apiVersion: v1
                data:
                  password: (hidden)
                  username: (hidden)
                kind: Secret
                metadata:
                  labels:
                    app: web
                  name: a
                stringData:
                  extra: (hidden)
                type: kubernetes.io/basic-auth
                """.ReplaceLineEndings("\n")
            );
        Encoding.UTF8.GetString(set.Yaml["ConfigMap/b"]).Should().Contain("visible").And.Contain("Secretive");
        set.Links.Should().ContainSingle().Which.To.Should().Be("Secret/cert");
    }

    [Fact]
    public void AComparisonSaysThatASecretsValuesWereNotCompared()
    {
        static KubernetesSet Set(string data) =>
            KubernetesReaderTests.Read($"apiVersion: v1\nkind: Secret\nmetadata: {{name: a}}\ndata: {{{data}}}\n");

        var (changes, same, secrets) = KubernetesComparer.Compare(Set("p: eA=="), Set("p: eQ=="), Token);
        changes.Should().BeEmpty();
        same.Should().Be(1);
        secrets.Should().Equal("Secret/a");

        KubernetesComparer
            .Compare(Set("p: eA=="), Set($"p: eA==, q: {Encoded}"), Token)
            .Changes.Should()
            .ContainSingle()
            .Which.Fields.Should()
            .Equal(new KubernetesFieldChange("data.q", null, KubernetesSecrets.Hidden));
    }

    [Theory]
    [InlineData("fail", """{{ fail (printf "no: %s" .Values.db.password) }}""")]
    [InlineData("a part of it", """{{ fail (printf "no: %s" (trunc 9 .Values.db.password)) }}""")]
    [InlineData("encoded", """{{ fail (printf "no: %s" (b64enc .Values.db.password)) }}""")]
    [InlineData("in capitals", """{{ fail (printf "no: %s" (upper .Values.db.password)) }}""")]
    [InlineData("tpl", """{{ tpl (printf "{{ %s }}" (.Values.db.password | quote)) . | fail }}""")]
    [InlineData(
        "a template that writes a Secret",
        """{{/* the Secret */}}{{ fail (printf "no: %s" .Values.db.plain) }}"""
    )]
    [InlineData(
        "not YAML",
        "kind: Secret\nstringData:\n  a: {{ .Values.db.password }}: {{ .Values.db.password }}: x\n"
    )]
    [InlineData("an asterisk", "kind: Secret\nstringData:\n  a: *{{ .Values.db.password }}\n")]
    [InlineData("a login in an address", """{{ fail .Values.db.url }}""")]
    [InlineData("a value of a Secret that rendered", """{{ fail .Values.db.other }}""")]
    public async Task AReasonQuotesNoValueThatMayBeSecret(string how, string template)
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", "name: shop\nversion: 1.0.0\n");
        fixture.Write(
            "values.yaml",
            $"db: {{password: {Planted}, plain: {Planted}, other: {Planted}, url: 'amqp://me:{Planted}@db'}}\n"
        );
        fixture.Write("templates/failing.yaml", template);
        fixture.Write(
            "templates/kept.yaml",
            "apiVersion: v1\nkind: Secret\nmetadata: {name: kept}\nstringData: {p: {{ .Values.db.other }}}\n"
        );

        var read = await new HelmDeploymentReader(
            new HelmRenderer(),
            new HelmChartCache(Path.Combine(fixture.Root, "no-cache"))
        ).ReadAsync(fixture.Repository, "", "", Token);

        var failure = read.Deployment.Failures.Should().ContainSingle(how).Subject;
        failure.File.Should().Be("templates/failing.yaml");
        failure.Reason.Should().NotBeEmpty();
        var answer = JsonSerializer.Serialize(read.Deployment) + read.Resource("Secret/kept")!.Yaml;
        answer
            .Should()
            .NotContainEquivalentOf(Planted)
            .And.NotContain(Encoded)
            .And.NotContainEquivalentOf(Planted[..9]);
    }

    [Theory]
    [InlineData("""{{ fail (printf "unknown mode %s" .Values.mode) }}""", "unknown mode sideways")]
    [InlineData("""{{ required "set db.password first" .Values.db.missing }}""", "set db.password first")]
    [InlineData("""{{/* writes a Secret */}}{{ required "set sideways" .Values.db.missing }}""", "set sideways")]
    public async Task AReasonInTheChartsOwnWordsStays(string template, string reason)
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", "name: shop\nversion: 1.0.0\n");
        fixture.Write("values.yaml", "mode: sideways\ndb: {password: set db.password first}\n");
        fixture.Write("templates/failing.yaml", template);

        var result = await new HelmRenderer().RenderAsync(fixture.Repository, new(""), Token);

        result.Failures.Should().ContainSingle().Which.Reason.Should().Contain(reason);
    }

    [Fact]
    public async Task AValueFileThatCannotBeReadIsNotQuoted()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", "name: shop\nversion: 1.0.0\n");
        fixture.Write("values-dev.yaml", $"password: *{Planted}\n");
        var cache = new HelmChartCache(Path.Combine(fixture.Root, "no-cache"));

        var read = await new HelmDeploymentReader(new HelmRenderer(), cache).ReadAsync(
            fixture.Repository,
            "",
            "values-dev.yaml",
            Token
        );
        var report = new HelmDependencyReader(cache).Read(
            fixture.Repository,
            new("") { ValueFiles = ["values-dev.yaml"] },
            Token
        );

        read.Deployment.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Chart);
        report.Failures.Should().ContainSingle();
        (JsonSerializer.Serialize(read.Deployment) + JsonSerializer.Serialize(report)).Should().NotContain(Planted);
    }

    [Fact]
    public void ADocumentDoesNotPrintItsText() =>
        new KubernetesDocument("a.yaml", Planted).ToString().Should().NotContain(Planted);
}
