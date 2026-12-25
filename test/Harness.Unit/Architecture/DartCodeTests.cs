using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Architecture.Complexity;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Dart in the clone extractor and the complexity count (TASK-0312): tokens, declarations, branches, copies.</summary>
public sealed class DartCodeTests
{
    [Fact]
    public void LexesEveryStringForm()
    {
        const string Source = """"
            a('it\'s', "x", '', r'\', r"c:\$d");
            b('''one
            'two' "quotes"
            ''', """three
            """, r'''\''', 'left' "right"
              'below');
            c('${names.map((n) => '<${n["a"]}>').join("}")} $id \${no}');
            d;
            """";

        Texts(Source, 's')
            .Should()
            .Equal(
                @"1 'it\'s'",
                "1 \"x\"",
                "1 ''",
                @"1 r'\'",
                "1 r\"c:\\$d\"",
                "2 '''one\n'two' \"quotes\"\n'''",
                "4 \"\"\"three\n\"\"\"",
                @"5 r'''\'''",
                "5 'left'",
                "5 \"right\"",
                "6 'below'",
                "7 '${names.map((n) => '<${n[\"a\"]}>').join(\"}\")} $id \\${no}'"
            );
        Texts(Source, 'i').Should().Equal("1 a", "2 b", "7 c", "8 d");
        DartLexer
            .Holes("'${names.map((n) => '<${n[\"a\"]}>').join(\"}\")} $id \\${no} ${b}'")
            .Should()
            .Equal("names.map((n) => '<${n[\"a\"]}>').join(\"}\")", "b");
        DartLexer.Holes("r'${raw}'").Should().BeEmpty();
    }

    [Fact]
    public void LexesCommentsSymbolsOperatorsNumbersAndAnnotations()
    {
        const string Source = """
            #!/usr/bin/env dart
            /* one /* nested */
               still ' a comment */ a ??= b ?? c?.d; // it's
            e?[0]; f ? [1] : g; h?..i()..j = [...?k, ...l];
            #name; #lib.name; #==; #[]=;
            24.w(x) + 1.5e-3 + 0xFFe - .5;
            @JsonKey(name: ')', fromJson: f(1)) @override (int, int) m;
            @Deprecated
            n >= o ~/ p;
            """;

        Texts(Source, 'p')
            .Should()
            .ContainInOrder("3 ??=", "3 ??", "3 ?.", "4 [", "4 ]", "4 ?", "4 :", "4 ?..", "4 ..", "4 ...?", "4 ...")
            .And.EndWith(["9 >=", "9 ~/", "9 ;"]);
        Texts(Source, 'c').Should().Equal("4 ?");
        Texts(Source, 's').Should().Equal("5 #name", "5 #lib.name", "5 #==", "5 #[]=");
        Texts(Source, 'n').Should().Equal("4 0", "4 1", "6 24", "6 1.5e-3", "6 0xFFe", "6 .5");
        // An annotation's arguments follow it directly; after a space the parentheses are a record type.
        Texts(Source, 'a').Should().Equal("7 @JsonKey", "7 @override", "8 @Deprecated");
        Texts(Source, 'i').Should().ContainInOrder("7 int", "7 int", "7 m", "9 n", "9 o", "9 p").And.NotContain("7 f");
    }

    [Theory]
    [InlineData("final x = 'abc\n;\nint y() { return 1; }\n")]
    [InlineData("final x = \"${a['b']\n}\";\nint y() { return 1; }\n")]
    [InlineData("final x = '''a\\'''\nb''';\nint y() { return 1; }\n")]
    [InlineData("final x = '''a\r\nb''';\r\nint y() { return 1; }\r\n")]
    public void DeclarationsKeepTheirLineAfterAnyString(string code)
    {
        var expected =
            code[..code.IndexOf("int y", StringComparison.Ordinal)].Count(character => character is '\n') + 1;

        Members(code).Should().ContainSingle(member => member.Name == "y").Which.Line.Should().Be(expected);
    }

    private const string Declarations = """
        import 'dart:async' show Future;
        part 'shop.g.dart';
        typedef Check = bool Function(int value);

        void main() => run();
        (int, String) pair() { return (1, 'a'); }
        Map<String, List<int>>? table(int a, [int b = 2]) async { return null; }
        T first<T extends Object>(List<T> all) => all.first;
        int get answer => 42;
        set answer(int value) { print(value); }
        final double Function(int)? scale = (value) => value * 2.0;
        final total = (int a, int b) { return a + b; };
        final router = Router(routes: [Route(builder: (context) { return Page(); })]);

        abstract class Shape { double area(); String get name; }
        class Alias = Shape with Named;
        final class Order<T> extends Shape with Named implements Shape {
          final int id;
          final Map<String, int> lines = {'a': 1};
          static const none = Order._(0);
          Order(this.id) { check(id); }
          Order._(this.id);
          Order.empty({this.id = 0, required void Function(int) onDone}) : assert(id == 0), super() { check(id); }
          Order.keyed(int key) : id = key, lines = {'k': key}, done = (x) { return x; } { check(key); }
          factory Order.parse(String text) => Order(int.parse(text));
          const factory Order.other(int id) = Other<int>;
          external int native();
          @override
          double area() => 1;
          @JsonKey(name: 'x') @override String get name { return 'order'; }
          set label(String value) => print(value);
          bool operator ==(Object other) => other is Order && other.id == id;
          int operator [](int index) => index;
          void operator []=(int index, int value) { print(index); }
          Order operator -() => this;
          Stream<int> watch() async* { yield 1; }
          Iterable<int> count() sync* { yield* [1, 2]; }
          Future<void> save() async => print(1);
          T get<T>(String key) { return read<T>(key); }
          late final String cached = compute();
        }

        mixin Named on Object { void rename() { } }
        enum Size {
          small('s'), large('l', scale: 2);
          const Size(this.code);
          final String code;
          bool get big => this == large;
        }
        enum Plain { a, b }
        extension on String { String twice() => this + this; }
        extension Numbers on num { num half() => this / 2; }
        extension type const Id(int value) implements int { Id next() => Id(value + 1); }

        class _PageState extends State<Page> {
          @override
          Widget build(BuildContext context) {
            final size = Theme.of(context).size;
            String label(int count) { return '$count'; }
            void tap() => Navigator.of(context).pop();
            for (final item in items) { use(item); }
            switch (size) { case 1: use(1); default: use(2); }
            final text = switch (size) { Size(:var code) => code, _ => '' };
            return Column(
              children: [
                Text(label(1), style: TextStyle(fontSize: 12)),
                Button(onTap: () { tap(); }, builder: (context, child) { return Card(child: child); }),
                if (size == 1) ...[Padding(padding: EdgeInsets.all(1))],
              ],
            );
          }
        }
        """;

    [Fact]
    public void FindsEveryDeclarationWithABodyAndNoCall()
    {
        Members(Declarations)
            .Select(member => $"{member.Line} {member.Name}/{member.Parameters}")
            .Should()
            .Equal(
                "5 main/0",
                "6 pair/0",
                "7 table/2",
                "8 first/1",
                "9 answer/0",
                "10 answer/1",
                "11 scale/1",
                "12 total/2",
                "21 Order.Order/1",
                "23 Order.empty/2",
                "24 Order.keyed/1",
                "25 Order.parse/1",
                "29 Order.area/0",
                "30 Order.name/0",
                "31 Order.label/1",
                "32 Order.operator==/1",
                "33 Order.operator[]/1",
                "34 Order.operator[]=/2",
                "35 Order.operator-/0",
                "36 Order.watch/0",
                "37 Order.count/0",
                "38 Order.save/0",
                "39 Order.get/1",
                "43 Named.rename/0",
                "48 Size.big/0",
                "51 String.twice/0",
                "52 Numbers.half/0",
                "53 Id.next/0",
                "57 _PageState.build/1"
            );
    }

    [Fact]
    public void ExtractsLocalFunctionsAndMarksOverridesForTheComparison()
    {
        var functions = Functions(new() { ["lib/shop.dart"] = Declarations });

        functions
            .Where(function => function.Line > 53)
            .Select(function => function.Name)
            .Should()
            .Equal("_PageState.build", "label", "tap");
        functions
            .Where(function => function.Override)
            .Select(function => function.Name)
            .Should()
            .Equal("Order.area", "Order.name", "_PageState.build");
        functions
            .Single(function => function.Name == "table")
            .Signature.Should()
            .Equal("Map<String,List<int>>?", "|", "int", "int");
        functions
            .Single(function => function.Name == "Order.empty")
            .Signature.Should()
            .Equal("Order.", "|", "this.", "voidFunction(int)");
    }

    // Each value is counted by hand from ESLint's rule; the comments name what adds.
    [Theory]
    [InlineData("if (a) { } else if (b) { } return a && b || !a;", 5)]
    [InlineData("for (var i = 0; i < 3; i++) { } for (final x in xs) { } await for (final x in s) { }", 4)]
    [InlineData("while (a) { } do { } while (b);", 3)]
    [InlineData("switch (a) { case 1: case 2: return; case > 3 when b: break; default: break; }", 4)]
    [InlineData("try { } on StateError catch (e) { } on FormatException { } catch (e, s) { } finally { }", 4)]
    [InlineData("return a ? b : c ? d : e;", 3)]
    [InlineData("x ??= a ?? b; return c?.d?[0]?..e();", 6)]
    // A switch expression's arms, but its _, as the cases of a statement but its default.
    [InlineData("return switch (a) { 1 || 2 => 'x', Foo(:var b) when b > 1 => 'y', _ => 'z' };", 4)]
    [InlineData("return switch (a) { A() => (x) => x, B<int, int>() => {1: 2}, _ when b => 1, _ => 0 };", 4)]
    // Collections: if, for, if-case (one branch), a null-aware spread and element.
    [InlineData("return [if (a) b else c, for (final x in xs) x, if (a case final y?) y, ...?d, ?e, ...f];", 6)]
    [InlineData("return {'a': ?b, if (c) 'd': e};", 3)]
    // Cascades, ! and guards add nothing.
    [InlineData("a..b()..c = d!..e(); return a!.b;", 1)]
    // Nullable types and case patterns are no conditionals.
    [InlineData("int? x = a as int?; final y = (b as List<int?>?)?.length; String? f(int? z) => null;", 2)]
    [InlineData("String? x; Map<int, String?>? y = a is int? ? b : c; return x == null ? y : z;", 3)]
    [InlineData("switch (a) { case int? x: use(x); case (var y?, _): use(y); case [String? z] when z != null: }", 4)]
    [InlineData("return a ? <String, int>{} : b ? {1: 2} : foo(c: d ? 1 : 2, e: f);", 4)]
    [InlineData("foo(a < b, c > d); return n < m ? a : b;", 2)]
    // Closures and local functions belong to the member around them; so do the branches in a string.
    [InlineData("onTap(() { if (a) { } }); int g(int x) => x > 0 ? 1 : 2; xs.map((x) => x ?? 1);", 4)]
    [InlineData("return 'a ? b : c ${a ? 'x' : '${b ?? c}'} $d';", 3)]
    [InlineData("return r'${a ? b : c}';", 1)]
    [InlineData("a.if_(); label: for (;;) { break label; }", 2)]
    public void CountsAsEslintDoes(string body, int complexity)
    {
        Members("Object? f(int? a, {bool b = c ? d : e}) async { " + body + " }")
            .Should()
            .ContainSingle()
            .Which.Complexity.Should()
            .Be(complexity);
    }

    [Fact]
    public void CountsExpressionBodiesAndInitializers()
    {
        Members("class A { A(int? x) : y = x ?? 1 { if (y > 0) { } } int get z => y > 0 ? y : 0; }")
            .Select(member => (member.Name, member.Complexity, member.Language))
            .Should()
            .Equal(("A.A", 3, "dart"), ("A.z", 2, "dart"));
        Members("f(x) => switch (x) { 1 => 'a', 2 => 'b', _ => 'c' };").Single().Cases.Should().Be(2);
    }

    [Theory]
    [InlineData("lib/order.dart", true)]
    [InlineData("bin/server.dart", true)]
    [InlineData("tool/release.dart", true)]
    [InlineData("lib/build/plan.dart", true)]
    [InlineData("lib/order.g.dart", false)]
    [InlineData("test/order_test.dart", false)]
    [InlineData("test/helpers/pump.dart", false)]
    [InlineData("test_driver/app.dart", false)]
    [InlineData("integration_test/app.dart", false)]
    [InlineData("packages/ui/example/lib/main.dart", false)]
    [InlineData(".dart_tool/build/entrypoint.dart", false)]
    [InlineData("build/app.dart", false)]
    [InlineData("bin/Debug/Program.cs", false)]
    [InlineData("bin/run.js", false)]
    public void ReadsHandWrittenFilesOnly(string path, bool expected) =>
        CloneExtractor.Reads(path).Should().Be(expected);

    [Fact]
    public void ReportsACopyWhicheverWayItsBodyAndCommasAreWritten()
    {
        var findings = Findings(
            new()
            {
                ["lib/a.dart"] = """
                String label(Order order) => format(order.id, order.customer.name, separator: ' / ');
                """,
                ["lib/b.dart"] = """
                class Tile {
                  String title(Order it) {
                    return format(
                      it.id,
                      it.customer.name,
                      separator: ' / ',
                    );
                  }
                }
                """,
                // The same shape under other names is no copy.
                ["lib/c.dart"] = """
                String total(Order order) => amount(order.sum, order.currency.code, digits: '2');
                """,
            }
        );

        findings
            .Should()
            .ContainSingle(finding => finding.Kind == "duplicate")
            .Which.Evidence.Should()
            .Equal("lib/a.dart:1 (label)", "lib/b.dart:2 (Tile.title)");
    }

    [Fact]
    public void KeepsWhatFlutterAndDataClassesRepeatOut()
    {
        static string Screen(string name) =>
            $$"""
                class {{name}} extends StatefulWidget {
                  @override
                  State<{{name}}> createState() => _{{name}}State();
                }
                class _{{name}}State extends State<{{name}}> {
                  @override
                  void initState() {
                    super.initState();
                    _controller.addListener(_changed);
                  }
                  @override
                  Widget build(BuildContext context) {
                    final theme = Theme.of(context);
                    final l10n = AppLocalizations.of(context);
                    final styles = theme.extension<Styles>();
                    return {{name}}View(title: l10n.title{{name}}, color: theme.primaryColor);
                  }
                }
                class {{name}}Data extends Equatable {
                  factory {{name}}Data.fromJson(Map<String, dynamic> json) =>
                      {{name}}Data(id: json['id'] as int, name: json['name'] as String, tags: json['tags'] as List);
                  Map<String, dynamic> toJson() => {'id': id, 'name': name, 'tags': tags, 'kind': 'data'};
                  {{name}}Data copyWith({int? id, String? name, List? tags}) {
                    return {{name}}Data(id: id ?? this.id, name: name ?? this.name, tags: tags ?? this.tags);
                  }
                  @override
                  List<Object?> get props => [id, name, tags, owner, created, updated, version];
                  @override
                  String toString() => 'Data(id: $id, name: $name)' + tags.join(', ') + owner.toString();
                }
                """;

        Findings(
                new()
                {
                    ["lib/order.dart"] = Screen("Order"),
                    ["lib/stock.dart"] = Screen("Stock"),
                    ["lib/route.dart"] = Screen("Route"),
                    ["lib/track.dart"] = Screen("Track"),
                }
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void ReportsOneWidgetWrittenTwiceAndStatementsRepeated()
    {
        static string Row(string name) =>
            $$"""
                class {{name}} extends StatelessWidget {
                  @override
                  Widget build(BuildContext context) {
                    return Padding(
                      padding: EdgeInsets.all(16),
                      child: Row(children: [Expanded(child: Text(label)), Icon(Icons.chevron_right), child]),
                    );
                  }
                }
                """;
        static string Save(string name, string around) =>
            $$"""
                Future<void> {{name}}() async {
                  {{around}}
                  final token = await storage.read(key: 'access-token');
                  client.options.headers['Authorization'] = 'Bearer $token';
                  await client.refresh(retries: 3);
                }
                """;

        var findings = Findings(
            new()
            {
                ["lib/rows.dart"] = Row("InfoRow") + "\n" + Row("CardRow"),
                ["lib/api.dart"] =
                    Save(
                        "orders",
                        "for (final o in orders) { await push(o); } if (orders.isEmpty) { log('none'); return; }"
                    )
                    + Save("stock", "stock = [for (final s in shelves) ...s.items.map((i) => i.id)];")
                    + Save("routes", "try { routes.sort((a, b) => a.at.compareTo(b.at)); } catch (_) { rethrow; }"),
                ["lib/rows.g.dart"] = Row("Generated"),
                ["test/rows_test.dart"] = Row("Tested"),
            }
        );

        findings
            .Should()
            .ContainSingle(finding => finding.Kind == "duplicate")
            .Which.Evidence.Should()
            .Equal("lib/rows.dart:3 (InfoRow.build)", "lib/rows.dart:12 (CardRow.build)");
        findings
            .Should()
            .ContainSingle(finding => finding.Kind == "repeated-sequence")
            .Which.Evidence.Should()
            .HaveCount(3);
    }

    [Fact]
    public void ChecksProviderPairsAgainstTheDartBodies()
    {
        static ArchitectureFinding Pair(string left, string right) =>
            new()
            {
                Kind = "duplicate",
                Key = left + right,
                Level = "info",
                Basis = "heuristic",
                Confidence = 0.9,
                Source = new("fixture", "dups"),
                Evidence = [left, right],
            };
        const string Body = "{ log(x); return client.get('/orders/$x', timeout: 30, retry: x > 1); }";
        using var tree = new ReaderTree(
            new()
            {
                ["lib/a.dart"] = "class A { Future load(int x) " + Body + " }",
                ["lib/b.dart"] =
                    "class B { Future load(int x) "
                    + Body.Replace("log(x);", "trace(x);", StringComparison.Ordinal)
                    + " }",
                ["lib/c.dart"] = "class C { Future load(int x) { return cache.find(x) ?? missing(x); } }",
            }
        );

        new RepeatedCodeReader(tree.Repository())
            .Read([
                Pair("lib/a.dart:1 (load)", "lib/b.dart:1 (load)"),
                Pair("lib/a.dart:1 (load)", "lib/c.dart:1 (load)"),
            ])
            .Should()
            .NotContain(finding => finding.Source.Provider == "fixture", "neither pair is one body");
    }

    [Fact]
    public void DartIsCountedByDefaultWithItsOwnThresholds()
    {
        var code =
            "int busy(int a) {\n"
            + string.Concat(Enumerable.Repeat("  if (a > 0) { a--; }\n", 13))
            + "  return a;\n}\n";
        using var tree = new ReaderTree(new() { ["lib/busy.dart"] = code });
        var reader = new ComplexityReader(new CloneExtractor(tree.Repository()));

        var busy = reader
            .Read(new Harness.Infrastructure.Configuration.ComplexityConfiguration().Thresholds())
            .Should()
            .ContainSingle()
            .Which;

        (busy.Key, busy.Language, busy.Measure, busy.Level)
            .Should()
            .Be(("complexity:lib/busy.dart#busy", "dart", 14, "info"));
        busy.Why.Should().Contain("ESLint").And.Contain("null-aware");
        reader
            .Read(
                new Harness.Infrastructure.Configuration.ComplexityConfiguration
                {
                    Dart = new() { Note = 15 },
                }.Thresholds()
            )
            .Should()
            .BeEmpty();
    }

    private static string[] Texts(string source, char kind) =>
        CloneLexer
            .Tokenize(source.ReplaceLineEndings("\n"), "dart")
            .Where(token => token.Kind == kind)
            .Select(token => $"{token.Line} {token.Text}")
            .ToArray();

    private static IReadOnlyList<ComplexityMember> Members(string code)
    {
        using var tree = new ReaderTree(new() { ["lib/a.dart"] = code });
        return new CloneExtractor(tree.Repository()).Complexity();
    }

    private static IReadOnlyList<CloneFunction> Functions(Dictionary<string, string> files)
    {
        using var tree = new ReaderTree(files);
        return new CloneExtractor(tree.Repository()).Extract();
    }

    private static IReadOnlyList<ArchitectureFinding> Findings(Dictionary<string, string> files)
    {
        using var tree = new ReaderTree(files);
        return new RepeatedCodeReader(tree.Repository()).Read();
    }
}
