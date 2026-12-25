using System.Text;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Kubernetes;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Credentials written as plain text (TASK-0307): which keys are named, and that no value is ever shown.</summary>
public sealed class PlainCredentialTests
{
    private const string Jwt = "eyJhbGciOiJI.eyJzdWIiOiIx.c2lnbmF0dXJl";

    private static IReadOnlyList<string> Keys(string yaml) =>
        PlainCredentials.Keys(
            HelmYamlReader.Table(
                Encoding.UTF8.GetBytes(yaml.ReplaceLineEndings("\n")),
                new HelmBudget(new(), TestContext.Current.CancellationToken)
            )
        );

    [Theory]
    [InlineData("mail: {password: hunter2}", "mail.password")]
    [InlineData("adminPassword: admin", "adminPassword")]
    [InlineData("db: {pass: 12345}", "db.pass")]
    [InlineData("DB_PWD: s3cr3t", "DB_PWD")]
    [InlineData("env: [{name: LOG, value: a}, {name: DB_PASSWORD, value: hunter2}]", "env[DB_PASSWORD]")]
    [InlineData("apiKey: 9f3aB17cD2e84F6a01Bc", "apiKey")]
    [InlineData("url: 'postgres://shop:hunter2@db/shop'", "url")]
    [InlineData("db: 'Server=db;User Id=sa;Password=hunter2;'", "db")]
    [InlineData("anything: ghp_abcdefghijklmnopqrstuvwxyz0123456789", "anything")]
    [InlineData("raw: 'Bearer " + Jwt + "'", "raw")]
    [InlineData("tls: \"-----BEGIN PRIVATE KEY-----\\nMIIEvQIBADANBgkqhkiG9w0B\\n-----END PRIVATE KEY-----\"", "tls")]
    [InlineData("accounts: {ghp_abcdefghijklmnopqrstuvwxyz0123456789: {password: hunter2}}", "accounts.….password")]
    public void AValueThatLooksLikeACredentialIsNamedByItsKey(string yaml, string key) =>
        Keys(yaml).Should().Equal(key);

    [Theory]
    [InlineData("password: ''")]
    [InlineData("password: changeme")]
    [InlineData("password: <your password>")]
    [InlineData("password: ${DB_PASSWORD}")]
    [InlineData("password: $oidc.secret")]
    [InlineData("password: '{{ .Values.other }}'")]
    [InlineData("password: ENC[AES256_GCM,data:abc]")]
    [InlineData("password: vault:secret/data/shop#password")]
    [InlineData("password: {secretName: shop, key: password}")]
    [InlineData("password: DB_PASSWORD")]
    [InlineData("passwordKey: admin-password")]
    [InlineData("passwordSecretName: login")]
    [InlineData("passwordFile: /run/secrets/password")]
    [InlineData("existingSecret: shop-login-2")]
    [InlineData("auth: {existingSecret: shop, secretKeys: {password: pg-password}}")]
    [InlineData("imagePullSecrets: [{name: registry}]")]
    [InlineData("tokenUrl: https://login.example/token")]
    [InlineData("token: true")]
    [InlineData("secret: shop-web-tls-certificate")]
    [InlineData("automountServiceAccountToken: false")]
    [InlineData("env: [{name: DB_PASSWORD, valueFrom: {secretKeyRef: {name: shop, key: password}}}]")]
    [InlineData("url: 'postgres://shop:$(DB_PASSWORD)@db/shop'")]
    [InlineData("bypass: some-text")]
    public void WhatOnlyNamesACredentialOrStandsForOneIsNone(string yaml) => Keys(yaml).Should().BeEmpty();

    /// <summary>A finding's place opens as a piece of the file, in harness ui and for an agent.</summary>
    [Fact]
    public void APieceOfAValueFileIsShownWithoutTheCredentials()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "values.yaml",
            $$"""
            replicas: 2
            mail: {user: shop, password: hunter2}
            old: {pin: 1, password: z9}
            admin:
              password: "planted-one" # planted-one is new
            env:
              - name: API_TOKEN
                value: planted9A1b2C3d4E5f
              - name: LOG_LEVEL
                value: debug
            tls: |
              -----BEGIN PRIVATE KEY-----
              MIIEvQIBADANBgkqhkiG9w0Bplanted
              -----END PRIVATE KEY-----
            url: postgres://shop:planted-two@db/shop
            token: {{Jwt}}
            password: |
              planted-three
              x
            last: yes
            """.ReplaceLineEndings("\n")
        );
        fixture.Write(
            "templates/a.yaml",
            "{{ if .Values.on }}\npassword: planted-four\nkeep: {{ .Values.x }}\n{{ end }}\n"
        );

        var shown = string.Join('\n', Lines("values.yaml") ?? []);
        shown
            .Should()
            .NotContain("hunter2")
            .And.NotContain("z9")
            .And.NotContain("planted")
            .And.NotContain("MIIE")
            .And.NotContain(Jwt[..20]);
        shown
            .Should()
            .Contain("replicas: 2")
            .And.Contain("user: shop")
            .And.Contain("name: API_TOKEN")
            .And.Contain("value: debug")
            .And.Contain("last: yes");
        var template = string.Join('\n', Lines("templates/a.yaml") ?? []);
        template.Should().NotContain("planted").And.Contain("keep: {{ .Values.x }}");

        IReadOnlyList<string>? Lines(string file) =>
            EvidenceSnippets.Read(fixture.Repository, EvidenceSnippets.Parse(file + " (mail.password)")!).Lines;
    }
}
