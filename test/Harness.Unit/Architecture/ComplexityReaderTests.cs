using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Architecture.Complexity;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Findings;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class ComplexityReaderTests
{
    // Expected values are what Roslyn-Backed-MCP 5.5.0's get_complexity_metrics reports (as 5.4.1 did, TASK-0245).
    private const string Samples = """
        using System;
        using System.Linq;

        namespace Example;

        public class Samples
        {
            public void One() { Console.WriteLine("x"); }

            public void Two(bool a) { if (a) { Console.WriteLine("x"); } }

            public void Three(bool a, bool b) { if (a || b) { Console.WriteLine("x"); } }

            public void Eight(DayOfWeek day)
            {
                switch (day)
                {
                    case DayOfWeek.Monday: break;
                    case DayOfWeek.Tuesday: break;
                    case DayOfWeek.Wednesday: break;
                    case DayOfWeek.Thursday: break;
                    case DayOfWeek.Friday: break;
                    case DayOfWeek.Saturday: goto case DayOfWeek.Friday;
                    case DayOfWeek.Sunday: break;
                }
            }

            public int Lambda(int[] xs) => xs.Count(x => x > 0 && x < 10);

            public int Local(int x)
            {
                return Inner(x);
                static int Inner(int y)
                {
                    if (y > 0) { return 1; }
                    if (y < 0) { return -1; }
                    return 0;
                }
            }

            public string SwitchExpr(int x) => x switch { 0 => "a", 1 => "b", _ => "c" };

            public int? Nulls(string? s, int? d) => s?.Length ?? d;

            public void Loops(int[] xs)
            {
                foreach (var x in xs) { }
                for (var i = 0; i < 3; i++) { }
                while (false) { }
                do { } while (false);
            }

            public void Catch()
            {
                try { Console.WriteLine(); }
                catch (InvalidOperationException e) when (e.Message.Length > 0) { }
                catch (Exception) { }
            }

            public bool Pattern(object o) => o is int or long and not 0;

            public int Ternary(bool a) => a ? 1 : 2;

            public void Coalesce(string? s) { s ??= "x"; }

            public T Generic<T>(T? value) where T : class => value ?? throw new ArgumentNullException(nameof(value));

            public (string Name, int Count) Tuple(int[]? xs) => (xs?[0] > 0 ? "some" : "none", xs?.Length ?? 0);

            public string Interpolated(bool a, string? b) => $"{(a ? 1 : 0)} {b?.Length ?? 0} {{literal}}";

            public int Nullable(int? a, string?[] names)
            {
                int? copy = a;
                string? Name(int? i) { return i is null ? null : names[i.Value]; }
                return copy ?? Name(a)?.Length ?? 0;
            }

            public string[] Collection(bool a, string[] b) => a ? ["x"] : b;

            public string Nested(bool a, int?[] xs) => $"{(a ? "x" : "y")} {xs?[0]}";

            public Samples(bool a) : this(a ? 1 : 2) { }

            private Samples(int x) { }
        }
        """;

    [Theory]
    [InlineData("Samples.One", 1)]
    [InlineData("Samples.Two", 2)]
    [InlineData("Samples.Three", 3)]
    [InlineData("Samples.Eight", 8)]
    [InlineData("Samples.Lambda", 2)]
    [InlineData("Samples.Local", 3)]
    [InlineData("Samples.SwitchExpr", 4)]
    [InlineData("Samples.Nulls", 2)]
    [InlineData("Samples.Loops", 5)]
    [InlineData("Samples.Catch", 3)]
    [InlineData("Samples.Pattern", 1)]
    [InlineData("Samples.Ternary", 2)]
    [InlineData("Samples.Coalesce", 1)]
    [InlineData("Samples.Generic", 2)]
    [InlineData("Samples.Tuple", 3)]
    [InlineData("Samples.Interpolated", 3)]
    [InlineData("Samples.Nullable", 4)]
    [InlineData("Samples.Collection", 2)]
    [InlineData("Samples.Nested", 2)]
    public void MembersCountBranchesAsRoslynBackedMcpDoes(string name, int complexity)
    {
        using var tree = new ReaderTree(new() { ["src/Samples.cs"] = Samples });
        var members = new CloneExtractor(tree.Repository()).Complexity();
        members.Should().ContainSingle(member => member.Name == name).Which.Complexity.Should().Be(complexity);
    }

    [Fact]
    public void LocalFunctionsFoldIntoTheirMemberAndOverloadsKeepTheirLines()
    {
        using var tree = new ReaderTree(new() { ["src/Samples.cs"] = Samples });
        var members = new CloneExtractor(tree.Repository()).Complexity();
        members.Should().NotContain(member => member.Name.EndsWith(".Inner") || member.Name.EndsWith(".Name"));
        members
            .Where(member => member.Name == "Samples.Samples")
            .Select(member => (member.Parameters, member.Complexity))
            .Should()
            .BeEquivalentTo(new[] { (1, 2), (1, 1) });
        members.Single(member => member.Name == "Samples.Eight").Cases.Should().Be(7);
    }

    [Fact]
    public void FindingsFollowThresholdsAndKeepTheirKeyAcrossLevels()
    {
        var code =
            "namespace Example;\npublic class Router\n{\n"
            + Method("Small", 4)
            + Method("Medium", 14)
            + Method("Large", 30)
            + Method("Huge", 60)
            + Switch("Map", 24)
            + Method("Twice", 12, "int a")
            + Method("Twice", 2, "int a, int b")
            + "}\n";
        using var tree = new ReaderTree(
            new() { ["src/Router.cs"] = code, ["test/Router.Tests/RouterTests.cs"] = code }
        );
        var reader = new ComplexityReader(new CloneExtractor(tree.Repository()));

        var findings = reader.Read(Languages(new(), "csharp"));

        findings
            .Select(finding => (finding.Title, finding.Level))
            .Should()
            .Equal(
                ("Router.Huge has cyclomatic complexity 60", "problem"),
                ("Router.Large has cyclomatic complexity 30", "warn"),
                ("Router.Map has cyclomatic complexity 25", "warn"),
                ("Router.Medium has cyclomatic complexity 14", "info"),
                ("Router.Twice has cyclomatic complexity 12", "info")
            );
        var large = findings.Single(finding => finding.Title.StartsWith("Router.Large", StringComparison.Ordinal));
        large.Kind.Should().Be("complexity");
        large.Key.Should().Be("complexity:src/Router.cs#Router.Large");
        large.Measure.Should().Be(30);
        large.Rank.Should().Be(30);
        large.Basis.Should().Be("fact");
        large.Source.Should().Be(new FindingSource("harness", "internal/complexity"));
        large.Evidence.Should().Equal($"src/Router.cs:{LineOf(code, "Large")} (Router.Large)");
        large.Fix.Should().Contain("guard clauses");
        large.Why.Should().Contain("as Roslyn-Backed-MCP counts it");
        large.Language.Should().Be("csharp");
        findings
            .Single(finding => finding.Title.StartsWith("Router.Map", StringComparison.Ordinal))
            .Fix.Should()
            .Contain("lookup table");
        findings
            .Single(finding => finding.Title.StartsWith("Router.Twice", StringComparison.Ordinal))
            .Key.Should()
            .Be("complexity:src/Router.cs#Router.Twice/1");

        var stricter = reader.Read(Languages(new(Note: 5, Warn: 10, Problem: 25), "csharp"));
        var moved = stricter.Single(finding => finding.Key == large.Key);
        moved.Level.Should().Be("problem");
        FindingStore.Hash(moved).Should().NotBe(FindingStore.Hash(large));
        stricter.Should().HaveCount(5);
    }

    // Expected values are what gocyclo's rules give: closures count toward their function.
    private const string GoSamples = """
        package sample

        func One() int { return 1 }

        func Branches(a, b bool) int {
        	if a && b || !a {
        		return 1
        	}
        	for i := 0; i < 3; i++ {
        	}
        	return 0
        }

        func Choose(day int, ch chan int) string {
        	switch day {
        	case 0, 1:
        		return "a"
        	case 2:
        		return "b"
        	default:
        	}
        	select {
        	case v := <-ch:
        		_ = v
        	default:
        	}
        	return "c"
        }

        func (s *Server[T]) Handle(r Request) (int, error) {
        	run := func(x int) bool {
        		if x > 0 {
        			return true
        		}
        		return false
        	}
        	if run(1) {
        		return 1, nil
        	}
        	return 0, nil
        }

        func Typed() interface{} {
        	if true {
        		return nil
        	}
        	return struct{}{}
        }
        """;

    // Expected values are what ESLint 9.39 reports with its complexity rule for the same functions.
    private const string ScriptSamples = """
        export function one() { return 1; }

        export function branches(a, b) {
          if (a) { return 1; } else if (b) { return 2; }
          return a && b || !a;
        }

        export function loops(xs) {
          for (const x of xs) { }
          for (const k in xs) { }
          for (let i = 0; i < 3; i++) { }
          while (false) { }
          do { } while (false);
        }

        export function choose(day) {
          switch (day) {
            case 0: return "a";
            case 1: return "b";
            case 2: return "c";
            default: return "d";
          }
        }

        export function guard(fn) {
          try { fn(); } catch (error) { return error; } finally { fn(); }
          return null;
        }

        export function nulls(a, b) {
          const x = a?.b?.c ?? b;
          return x ? x : b;
        }

        export function assigns(o) {
          o.a ||= 1;
          o.b &&= 2;
          o.c ??= 3;
          return o;
        }

        export function template(a, b) {
          return `${a ? "yes" : "no"} ${b ?? "-"}`;
        }

        export class Widget {
          render(state) {
            if (state.open && state.items) { return state.items.length; }
            return 0;
          }

          get label() { return this.name ?? "none"; }
        }

        export const arrow = (a) => a > 0 ? a : -a;

        export const block = async (a) => {
          if (a) { return await a; }
          return null;
        };

        const obj = {
          method(a) { return a || 0; },
        };
        """;

    // Nested arrows and function expressions count toward their function, as lambdas do in C#.
    private const string TypedSamples = """
        export function outer(items: string[], strict?: boolean): number {
          const check = (x: string) => x.length > 0 && !!strict;
          const visit = function (x: string) { if (x) { return 1; } return 0; };
          return items.filter(check).map(visit).length;
        }

        export async function load(url: string): Promise<string | null> {
          const res = await fetch(url).catch(() => null);
          return res?.ok ? "ok" : null;
        }
        """;

    [Theory]
    [InlineData("One", 1)]
    [InlineData("Branches", 5)]
    [InlineData("Choose", 4)]
    [InlineData("Server.Handle", 3)]
    [InlineData("Typed", 2)]
    public void GoFunctionsCountAsGocycloDoes(string name, int complexity)
    {
        using var tree = new ReaderTree(new() { ["server/sample.go"] = GoSamples });
        var members = new CloneExtractor(tree.Repository()).Complexity();
        members.Should().OnlyContain(member => member.Language == "go");
        members.Should().ContainSingle(member => member.Name == name).Which.Complexity.Should().Be(complexity);
        members.Single(member => member.Name == "Choose").Cases.Should().Be(3);
    }

    [Theory]
    [InlineData("web/sample.js", "one", 1)]
    [InlineData("web/sample.js", "branches", 5)]
    [InlineData("web/sample.js", "loops", 6)]
    [InlineData("web/sample.js", "choose", 4)]
    [InlineData("web/sample.js", "guard", 2)]
    [InlineData("web/sample.js", "nulls", 5)]
    [InlineData("web/sample.js", "assigns", 4)]
    [InlineData("web/sample.js", "template", 3)]
    [InlineData("web/sample.js", "Widget.render", 3)]
    [InlineData("web/sample.js", "Widget.label", 2)]
    [InlineData("web/sample.js", "arrow", 2)]
    [InlineData("web/sample.js", "block", 2)]
    [InlineData("web/sample.js", "method", 2)]
    [InlineData("web/typed.ts", "outer", 3)]
    [InlineData("web/typed.ts", "load", 3)]
    public void ScriptFunctionsCountAsEslintDoes(string path, string name, int complexity)
    {
        using var tree = new ReaderTree(new() { ["web/sample.js"] = ScriptSamples, ["web/typed.ts"] = TypedSamples });
        var members = new CloneExtractor(tree.Repository()).Complexity().Where(member => member.Path == path);
        members.Should().OnlyContain(member => member.Language == "typescript");
        members.Should().ContainSingle(member => member.Name == name).Which.Complexity.Should().Be(complexity);
        members.Should().NotContain(member => member.Name == "check" || member.Name == "visit");
    }

    [Fact]
    public void ScriptMembersAreFoundInEveryDeclarationForm()
    {
        const string Forms = """
            function* steps() { if (a) { } }
            export default function () { }
            class Box<T> extends Base {
              static *items() { if (a) { } }
              map<U>(x) { if (x) { } }
            }
            const named = async function helper(x) { if (x) { } };
            const star = function* (x) { if (x) { } };
            const object = { key: (x) => { return x || 1; }, typed: (a ? b : c) };
            const quick = async x => x ?? 1;
            type Handler = (x: string) => void;
            const value = compute(1);
            run(x);
            if (x) { }
            const cut = async
            """;
        using var tree = new ReaderTree(new() { ["web/forms.ts"] = Forms });

        new CloneExtractor(tree.Repository())
            .Complexity()
            .Select(member => $"{member.Line} {member.Name} {member.Complexity}")
            .Should()
            .Equal(
                "1 steps 2",
                // A generator is read both as a function and as a * method, a named function expression under both names.
                "1 steps 2",
                "4 Box.items 2",
                "5 Box.map 2",
                "7 named 2",
                "7 helper 2",
                "8 star 2",
                "9 key 2",
                "10 quick 2"
            );
    }

    [Fact]
    public void OnlyEnabledLanguagesAreReportedWithTheirOwnThresholds()
    {
        var go =
            "package sample\n\nfunc Busy(a int) int {\n"
            + string.Concat(Enumerable.Repeat("\tif a > 0 {\n\t\ta--\n\t}\n", 13))
            + "\treturn a\n}\n";
        var script =
            "export function busy(a) {\n"
            + string.Concat(Enumerable.Repeat("  if (a > 0) { a--; }\n", 13))
            + "  return a;\n}\n";
        using var tree = new ReaderTree(new() { ["server/busy.go"] = go, ["web/busy.ts"] = script });
        var reader = new ComplexityReader(new CloneExtractor(tree.Repository()));

        // Without a languages setting TypeScript/JavaScript is counted too.
        reader
            .Read(new ComplexityConfiguration().Thresholds())
            .Select(finding => (finding.Key, finding.Language))
            .Should()
            .BeEquivalentTo(
                new[] { ("complexity:server/busy.go#Busy", "go"), ("complexity:web/busy.ts#busy", "typescript") }
            );

        // An explicit list still wins: csharp and go alone leave TypeScript/JavaScript out.
        var explicitList = new ComplexityConfiguration { Languages = ["csharp", "go"] };
        var busy = reader.Read(explicitList.Thresholds()).Should().ContainSingle().Which;
        busy.Key.Should().Be("complexity:server/busy.go#Busy");
        busy.Language.Should().Be("go");
        busy.Level.Should().Be("info");
        busy.Measure.Should().Be(14);
        busy.Why.Should().Contain("gocyclo");

        var all = reader.Read(
            new Dictionary<string, ComplexityThresholds> { ["go"] = new(Warn: 12), ["typescript"] = new() }
        );
        all.Select(finding => (finding.Key, finding.Level, finding.Language))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("complexity:server/busy.go#Busy", "warn", "go"),
                    ("complexity:web/busy.ts#busy", "info", "typescript"),
                }
            );
        all.Single(finding => finding.Language == "typescript").Why.Should().Contain("ESLint");
    }

    private static Dictionary<string, ComplexityThresholds> Languages(
        ComplexityThresholds thresholds,
        params string[] languages
    ) => languages.ToDictionary(language => language, _ => thresholds, StringComparer.Ordinal);

    private static string Method(string name, int complexity, string parameters = "int a") =>
        $"    public int {name}({parameters})\n    {{\n"
        + string.Concat(Enumerable.Repeat("        if (a > 0) { a--; }\n", complexity - 1))
        + "        return a;\n    }\n";

    private static string Switch(string name, int cases) =>
        $"    public int {name}(int a)\n    {{\n        switch (a)\n        {{\n"
        + string.Concat(Enumerable.Range(0, cases).Select(value => $"            case {value}: return {value + 1};\n"))
        + "            default: return 0;\n        }\n    }\n";

    private static int LineOf(string code, string name) =>
        code.Split('\n').ToList().FindIndex(line => line.Contains($" {name}(", StringComparison.Ordinal)) + 1;
}
