using System.Diagnostics;
using AwesomeAssertions;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Workspaces;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class ImportEvidenceTests
{
    private static async Task<(int Files, string Namespaces, string Imports)> ImportsAsync(
        Dictionary<string, string> library,
        Dictionary<string, string> consumer
    )
    {
        using var lib = new ReaderTree(library);
        using var app = new ReaderTree(consumer);
        foreach (var root in new[] { lib.Root, app.Root })
        {
            using var git = Process.Start("git", ["-C", root, "init", "-q"]);
            await git.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        WorkspaceMember[] members = [new("lib", "l", lib.Root, ""), new("app", "a", app.Root, "")];
        var adoption = await new WorkspaceEvidenceReader(members).AdoptionAsync(
            "lib",
            TestContext.Current.CancellationToken
        );
        var found = adoption.Consumers.SingleOrDefault();
        return (
            found?.ImportFiles ?? 0,
            string.Join(' ', found?.Namespaces ?? []),
            string.Join(' ', (found?.Imports ?? []).Select(i => $"{i.Path}:{i.Line}:{i.Matched}"))
        );
    }

    [Fact]
    public async Task UsingLinesNameTheNamespaceAndAtMostFiveFilesAreShown()
    {
        var consumer = Enumerable
            .Range(1, 7)
            .ToDictionary(
                i => $"F{i}.cs",
                _ => "// no import\nusing static Acme.Core.Statics;\nusing Acme.Core.Text;\nusing Acme.Core;\n"
            );
        consumer["node_modules/V.cs"] = "using Acme.Core;\n";
        consumer["notes.txt"] = "using Acme.Core;\n";
        consumer["None.cs"] = "using Other.Thing;\n";
        var (files, namespaces, imports) = await ImportsAsync(
            new()
            {
                ["Core.csproj"] = "<Project><PropertyGroup><PackageId>Acme.Core</PackageId></PropertyGroup></Project>",
                ["Thing.cs"] = "namespace Acme.Core;\npublic class Thing {}\n",
            },
            consumer
        );

        files.Should().Be(7);
        namespaces.Should().Be("Acme.Core Acme.Core.Text");
        imports
            .Should()
            .Be(
                "F1.cs:3:Acme.Core.Text F2.cs:3:Acme.Core.Text F3.cs:3:Acme.Core.Text "
                    + "F4.cs:3:Acme.Core.Text F5.cs:3:Acme.Core.Text"
            );
    }

    [Fact]
    public async Task ScriptImportsAreReadFromScriptFilesOnly()
    {
        var (files, namespaces, imports) = await ImportsAsync(
            new() { ["package.json"] = """{"name":"@acme/lib","version":"1.0.0"}""" },
            new()
            {
                ["src/a.ts"] = "import { a } from '@acme/lib/sub';\n",
                ["src/b.MJS"] = "// @acme/lib is used here\nconst from = 'x @acme/lib';\n",
                ["src/c.cs"] = "using @acme/lib;\n",
            }
        );

        files.Should().Be(2);
        namespaces.Should().Be("@acme/lib @acme/lib/sub");
        imports.Should().Be("src/a.ts:1:@acme/lib/sub src/b.MJS:1:@acme/lib");
    }

    [Fact]
    public async Task GoImportsAreTheQuotedPaths()
    {
        var (files, namespaces, imports) = await ImportsAsync(
            new() { ["go.mod"] = "module example.com/lib\n\ngo 1.24\n" },
            new()
            {
                ["main.go"] = "package main\n// example.com/lib\nimport (\n\t\"example.com/lib/text\"\n)\n",
                ["web/a.ts"] = "import \"example.com/lib\";\n",
            }
        );

        files.Should().Be(1);
        namespaces.Should().Be("example.com/lib/text");
        imports.Should().Be("main.go:4:example.com/lib/text");
    }

    private const string SharedPubspec = "name: shared_ui\nversion: 1.2.0\npublish_to: none\n";

    [Fact]
    public async Task DartImportsAreThePackageUrisOfHandWrittenFiles()
    {
        var (files, namespaces, imports) = await ImportsAsync(
            new() { ["pubspec.yaml"] = SharedPubspec, ["lib/shared_ui.dart"] = "class Button {}\n" },
            new()
            {
                ["pubspec.yaml"] = "name: shop\n",
                ["lib/a.dart"] =
                    "import 'package:shared_ui_kit/kit.dart';\nimport 'package:shared_ui/shared_ui.dart';\n",
                ["lib/b.dart"] = "import 'package:shared_ui_kit/kit.dart';\n",
                ["lib/a.g.dart"] = "import 'package:shared_ui/shared_ui.dart';\n",
            }
        );

        files.Should().Be(1);
        namespaces.Should().Be("shared_ui/shared_ui.dart");
        imports.Should().Be("lib/a.dart:2:shared_ui/shared_ui.dart");
    }

    [Fact]
    public async Task ARepositoryIsLinkedToTheMemberWhosePackageItTakesFromGit()
    {
        using var packages = new ReaderTree(
            new()
            {
                ["pubspec.yaml"] = "name: mobile_packages\nworkspace:\n  - packages/shared_ui\n",
                ["packages/shared_ui/pubspec.yaml"] = SharedPubspec + "resolution: workspace\n",
                ["packages/shared_ui/lib/shared_ui.dart"] = "class Button {}\n",
            }
        );
        static Dictionary<string, string> App(string dependency) =>
            new()
            {
                // two apps from one template keep its name, and are no packages of each other
                ["pubspec.yaml"] = "name: app_template\ndependencies:\n  flutter: {sdk: flutter}\n" + dependency,
                ["lib/main.dart"] = "import 'package:app_template/a.dart';\nvoid main() {}\n",
            };
        using var shop = new ReaderTree(
            App(
                """
                  shared_ui:
                    git:
                      url: ssh://git@git.example.invalid/mobile/packages.git
                      path: packages/shared_ui

                """
            )
        );
        using var other = new ReaderTree(App(""));
        foreach (var root in new[] { packages.Root, shop.Root, other.Root })
        {
            using var git = Process.Start("git", ["-C", root, "init", "-q"]);
            await git.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        var reader = new WorkspaceEvidenceReader([
            new("packages", "p", packages.Root, ""),
            new("shop", "s", shop.Root, ""),
            new("other", "o", other.Root, ""),
        ]);

        var graph = await reader.DependencySummaryAsync(TestContext.Current.CancellationToken);

        graph
            .Nodes.Select(node => (node.ProjectId, Packages: string.Join(',', node.Packages ?? []), node.Library))
            .Should()
            .Equal(("p", "shared_ui", true), ("s", "", false), ("o", "", false));
        var edge = graph.Edges.Should().ContainSingle().Which;
        (edge.From, edge.To).Should().Be(("s", "p"));
        edge.Via.Should().Equal(new ManifestReference("pubspec.yaml", 4, "shared_ui"));
        (await reader.AdoptionAsync("other", TestContext.Current.CancellationToken)).Consumers.Should().BeEmpty();
        (await reader.ProjectStackAsync("s", TestContext.Current.CancellationToken))
            .Uses.Should()
            .ContainSingle(use => use.Package == "shared_ui" && use.MemberId == "p");
    }
}
