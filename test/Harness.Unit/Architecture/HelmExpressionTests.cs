using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The evaluator against what the real helm makes of one-line templates, recorded by scripts/record_helm.py.
/// </summary>
public sealed class HelmExpressionTests
{
    /// <summary>
    /// What harness does not evaluate and says so: helm gives a result here. Everything else must be the same.
    /// </summary>
    private static readonly string[] Unsupported =
    [
        """{{ fromYaml "a: [1" }}""",
        """{{ (fromYaml "a: [1").Error | upper }}""",
        """{{ (fromYaml "a: [1").Error | trunc 5 | quote }}""",
        """{{ 1i }}""",
        """{{ 0x1p4i }}""",
        """{{ 1+2i }}""",
        """{{ float64 "inf" }}""",
        """{{ float64 "nan" }} {{ float64 "-Infinity" }} {{ float64 "infin" }} {{ float64 "+nan" }}""",
        """{{ toYaml (deepCopy .Capabilities) }}""",
        """{{ printf "%q|%+v|%20v|%x" .Capabilities.KubeVersion .Capabilities.KubeVersion .Capabilities.KubeVersion .Capabilities.KubeVersion }}""",
        """{{ printf "%#v" "b" }}""",
        """{{ printf "% x" "abc" }}""",
        """{{ printf "%#q" "ab" }}""",
        """{{ b64dec "a" }}""",
        """{{ b32dec "1" }}""",
        """{{ fromYaml "[1]" }}""",
        """{{ fromYamlArray "a: 1" }}""",
        """{{ fromJson "[1]" }}""",
        """{{ fromJson "x" }}""",
        """{{ fromJsonArray "{}" }}""",
        """{{ toToml .Values.m }}""",
        """{{ fromToml "a = " }}""",
        """{{ fromYaml "a: 'x'\nb: \"y\\n\"\nc: >\n  f\n  g\nd: {a: 1, b: [2, 3]}\ne: 0755\nf: 1_000\ng: 0b11\nh: .5\ni: -.inf\nj: 12:30\nk: on\nl: 2001-12-14t21:59:43.10-05:00" | toJson }}""",
        """{{ fromYaml "a: 9223372036854775808\nb: 1.0\nc: 1e400\nd: 0o7\ne: 08\nf: 1.\ng: +1\nh: 0x" | toJson }}""",
        """{{ fromYaml "true: a\n1.5: b\nnull: c" | toJson }}""",
        """{{ fromJson "{\"a\":1e2,\"b\":12345678901234567890,\"c\":\"\\ud83d\\ude00\",\"d\":\"\\ud800\"}" | toJson }}""",
        """{{ (fromToml "a = 5").a | typeOf }} {{ fromToml "[[x]]\na = 1\n[[x]]\na = 2" }} {{ fromToml "a = 1979-05-27" }}""",
        """{{ toToml (list 1) }}""",
        """{{ toToml "a" }}""",
        """{{ encryptAES "k" "a" | len }}""",
        """{{ derivePassword 1 "long" "p" "u" "s" | len }}""",
    ];

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "HelmExpressions");

    [Fact]
    public async Task EveryOneLineTemplateGivesWhatHelmGives()
    {
        using var fixture = new HelmFixture();
        var chart = Path.Combine(Folder, "chart");
        foreach (var file in Directory.EnumerateFiles(chart, "*", SearchOption.AllDirectories))
        {
            fixture.Write(
                "chart/" + Path.GetRelativePath(chart, file).Replace('\\', '/'),
                (await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n")
            );
        }

        using var recorded = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(Folder, "recorded.json"), TestContext.Current.CancellationToken)
        );
        List<string> differences = [];
        foreach (var row in recorded.RootElement.EnumerateArray())
        {
            var text = row.GetProperty("case").GetString()!;
            var expected = row.TryGetProperty("output", out var output) ? output.GetString() : null;
            var difference = await Compare(fixture, text, expected);
            var refused =
                difference?.Contains($"\n  {HelmFailureKinds.Unsupported}: ", StringComparison.Ordinal) is true;
            if (difference is null ? Unsupported.Contains(text) : !refused || !Unsupported.Contains(text))
            {
                differences.Add($"{text}\n  {difference ?? "is supported now"}");
            }
        }

        differences.Should().BeEmpty();
    }

    private static async Task<string?> Compare(HelmFixture fixture, string text, string? expected)
    {
        var whole = text is ['!', ..];
        var body = (whole ? text[1..] : text).Replace("⏎", "\n", StringComparison.Ordinal);
        fixture.Write(
            "chart/templates/t.yaml",
            whole ? body : $$$"""{{- define "case" }}{{{body}}}{{ end }}""" + "\nr: {{ include \"case\" . | toJson }}\n"
        );
        var result = await new HelmRenderer().RenderAsync(
            fixture.Repository,
            new("chart") { ReleaseName = "release", Namespace = "fixtures" },
            TestContext.Current.CancellationToken
        );
        if (result.Failures is [var failure, ..])
        {
            // whatever helm renders, harness may not blame on the chart
            return expected is null ? null : $"helm: {expected}\n  {failure.Kind}: {failure.Reason}";
        }

        var actual = whole
            ? string.Concat(result.Manifests.Select(one => $"---\n# Source: probe/{one.Template}\n{one.Text}\n"))
            : JsonElement.Parse(result.Manifests[0].Text.Split("r: ", 2)[1]).GetString();
        // helm ends what it prints with an empty line, also when nothing was rendered
        (actual, expected) = whole ? (actual?.TrimEnd('\n'), expected?.TrimEnd('\n')) : (actual, expected);
        return string.Equals(actual, expected, StringComparison.Ordinal)
            ? null
            : $"helm: {expected ?? "fails"}\n  harness: {actual}";
    }

    [Fact]
    public async Task EveryFunctionHasARecordedCase()
    {
        var cases = await File.ReadAllTextAsync(
            Path.Combine(Folder, "cases.txt"),
            TestContext.Current.CancellationToken
        );

        HelmFunctions
            .Names()
            .Where(name => !System.Text.RegularExpressions.Regex.IsMatch(cases, $@"(?<![\w.$""]){name}(?!\w)"))
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task WhatHarnessDoesNotEvaluateIsNamedAndNoFaultOfTheChart()
    {
        foreach (var name in HelmFunctions.Unsupported)
        {
            using var fixture = new HelmFixture();
            fixture.Write("Chart.yaml", "name: x\nversion: 1.0.0\n");
            fixture.Write("templates/a.yaml", "a: {{ " + name + " }}\n");
            fixture.Write("templates/b.yaml", "b: 1\n");

            var result = await new HelmRenderer().RenderAsync(
                fixture.Repository,
                new(""),
                TestContext.Current.CancellationToken
            );

            result.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Unsupported);
            result.Failures[0].Reason.Should().Contain(name);
            result.Manifests.Should().ContainSingle();
        }
    }
}
