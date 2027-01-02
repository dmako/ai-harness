using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class ManifestReaderTests
{
    [Fact]
    public void DeclarationsArePublicNonTestDefinitionsAndRetainBaseEvidence()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["src/A.cs"] = """
                namespace Example.Core;
                public sealed class AccountService<T> : Base<T>, Example.IAccount where T : class {}
                public readonly record struct Revision(int N);
                internal class Hidden {}
                """,
                ["src/a.ts"] = """
                export class PdfRenderer extends Example.Base implements IRender {}
                export type Invoice = {};
                """,
                ["test/A.cs"] = "public class Ignored {}",
                ["src/a.d.ts"] = "export interface Ignored {}",
                ["node_modules/a.ts"] = "export class Ignored {}",
            }
        );
        var declarations = DeclarationReader.Read(tree.Repository());
        declarations
            .Select(d => d.Name)
            .Should()
            .BeEquivalentTo("AccountService", "Revision", "PdfRenderer", "Invoice");
        declarations.Single(d => d.Name is "AccountService").Bases.Should().Equal("Base", "IAccount");
        declarations.Single(d => d.Name is "PdfRenderer").Bases.Should().Equal("Base", "IRender");
    }

    [Fact]
    public void GoAndScriptDeclarationsKeepTheirKindsAndGoHasNoBases()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["a.go"] =
                    "package a\ntype Server struct {}\nfunc Serve(x int) {}\nfunc Generic[T any]() {}\nfunc hidden() {}\n",
                ["a_test.go"] = "type Ignored struct {}",
                ["b.cs"] = "public record  struct Point(int X) : IShape, Base<Point>(1)\npublic static class Plain\n",
                ["c.tsx"] = "export default abstract class View implements A, B {}\n",
                ["d.js"] = "export const limit = 3;\n",
                ["e.mjs"] = "export function run() {}\n",
                ["f.py"] = "class Ignored: pass",
            }
        );

        DeclarationReader
            .Read(tree.Repository())
            .Select(d => $"{d.Path}:{d.Line} {d.Kind} {d.Name} [{string.Join(',', d.Bases ?? [])}]")
            .Should()
            .Equal(
                "a.go:2 type Server []",
                "a.go:3 func Serve []",
                "a.go:4 func Generic []",
                "b.cs:1 record struct Point [IShape,Base]",
                "b.cs:2 class Plain []",
                "c.tsx:1 class View [A,B]",
                "d.js:1 const limit []",
                "e.mjs:1 function run []"
            );
    }

    [Fact]
    public void EachProjectAndImportIsParsedAndEachPathCheckedOnDiskOncePerAnalysis()
    {
        var projects = Enumerable.Range(1, 6).Select(i => $"src/group/P{i}/P{i}.csproj").ToArray();
        Dictionary<string, string> files = new()
        {
            ["Directory.Build.props"] =
                """<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup><Import Project="build/common.props" /></Project>""",
            ["build/common.props"] =
                """<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>""",
            ["Directory.Packages.props"] =
                """<Project><ItemGroup><PackageVersion Include="Serilog" Version="4.0.0" /></ItemGroup></Project>""",
        };
        foreach (var project in projects)
        {
            files[project] =
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup><ItemGroup><PackageReference Include="Serilog" /></ItemGroup></Project>""";
        }
        using var tree = new ReaderTree(files);
        var repository = tree.Repository();

        // two readers of one analysis, each evaluating every project twice
        var evaluated = new[] { new StaticMsBuild(repository), new StaticMsBuild(repository) }
            .SelectMany(build => projects.Concat(projects).Select(build.Evaluate))
            .ToArray();
        evaluated
            .Should()
            .AllSatisfy(project =>
            {
                project.Frameworks.Should().Equal("net8.0", "net10.0");
                project.Properties["Nullable"].Should().Be("enable");
                project.Packages.Should().ContainSingle(p => p.Name == "Serilog" && p.Version == "4.0.0");
            });
        repository.XmlParses.Should().Be(projects.Length + 3, "each project and imported file is parsed once");
        repository.PhysicalReads.Should().Be(projects.Length + 3);

        // the folders the Directory.*.props searches walk up are checked on disk once each, not per project
        var probes = repository.DiskProbes;
        probes.Should().BeLessThan(projects.Length * 3 * 4, "a disk check per distinct path segment");
        new StaticMsBuild(repository).Evaluate("src/group/P1/P1.csproj");
        repository.DiskProbes.Should().Be(probes);
    }

    [Fact]
    public void ReadFailuresAreCachedAndXmlDoesNotExecuteExternalEntities()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["App.csproj"] =
                    """<!DOCTYPE Project [<!ENTITY xxe SYSTEM "file:///does-not-exist">]><Project><PropertyGroup><Version>&xxe;</Version></PropertyGroup></Project>""",
            }
        );
        var repository = tree.Repository();
        new StaticMsBuild(repository).Evaluate("App.csproj").Packages.Should().BeEmpty();
        repository.Read("../escape.cs").Should().BeEmpty();
        repository
            .Notes.Should()
            .ContainSingle(note => note.Contains("leaves the repository", StringComparison.Ordinal));
        repository.Read("missing.cs").Should().BeEmpty();
        repository.Read("missing.cs").Should().BeEmpty();
        repository.Notes.Should().HaveCount(2);
        File.Exists(Path.Combine(tree.Root, "missing.cs")).Should().BeFalse();
    }

    [Fact]
    public void FilesReadSideBySideAreKeptOnceWithTheirNotesInTheOrderAsked()
    {
        var files = Enumerable.Range(0, 200).Select(i => $"src/{i % 20}/{i}.ts").ToArray();
        using var tree = new ReaderTree(files.ToDictionary(file => file, file => "// " + file));
        string[] bad = ["src/0/40.ts", "src/3/3.ts", "src/1/101.ts"];
        foreach (var file in bad)
        {
            File.WriteAllBytes(Path.Combine(tree.Root, file), [0xff]);
        }
        var repository = tree.Repository();
        repository.Read(bad[2]).Should().BeEmpty("it is read before the others");

        repository.ReadAll(bad.Concat(files).Concat(["missing.ts", "../outside.ts"]));
        var reads = repository.PhysicalReads;

        reads.Should().Be(files.Length);
        files.Except(bad).Should().AllSatisfy(file => repository.Read(file).Should().Be("// " + file));
        repository.Read("missing.ts").Should().BeEmpty();
        repository.PhysicalReads.Should().Be(reads);
        repository
            .Notes.Select(note => note.Split(':')[0])
            .Should()
            .Equal(bad[2], bad[0], bad[1], "missing.ts", "../outside.ts");
    }

    [Theory]
    [InlineData("go")]
    [InlineData("dart")]
    public void GoAndDartBuildsReadTheirFilesSideBySide(string language)
    {
        var go = language is "go";
        var code = Enumerable.Range(0, 100).Select(i => $"lib/p{i % 5}/f{i:00}.{language}").ToArray();
        var files = code.ToDictionary(file => file, file => "");
        for (var i = 0; i < code.Length; i++)
        {
            files[code[i]] = go
                ? $"package p{i % 5}\n\nimport \"example.com/shop/lib/p{(i + 1) % 5}\"\n"
                : $"import '../p{(i + 1) % 5}/f{(i + 1) % 100:00}.dart';\n";
        }
        files[go ? "go.mod" : "pubspec.yaml"] = go ? "module example.com/shop\n" : "name: shop\n";
        using var tree = new ReaderTree(files);
        File.WriteAllBytes(Path.Combine(tree.Root, code[7]), [0xff]);
        var repository = tree.Repository();

        var build = new BuildReader(repository, new(repository)).Read()!;

        build.Language.Should().Be(language);
        build
            .Projects.Select(unit => unit.Path + " > " + string.Join(", ", unit.References))
            .Should()
            .Equal(Enumerable.Range(0, 5).Select(i => $"lib/p{i} > lib/p{(i + 1) % 5}"));
        repository.PhysicalReads.Should().Be(files.Count);
        repository.Notes.Should().ContainSingle().Which.Should().StartWith(code[7] + ": ");
        // read one by one, each file is asked whether it is a link; side by side, its folder's listing tells
        repository.DiskProbes.Should().BeLessThan(code.Length / 2);
    }

    [Theory]
    [InlineData("example.com/shop", "shop")]
    [InlineData("example.com/shop/v2", "shop")]
    [InlineData("gopkg.in/shop.v3", "shop.v3")]
    [InlineData("v2", "v2")]
    public void AGoModuleWithOnlyARootMainIsOneEntryNamedAfterTheModule(string module, string name)
    {
        var build = Build(
            new()
            {
                ["go.mod"] = $"module {module}\n",
                ["main.go"] = "package main\n\nimport \"fmt\"\n\nfunc main() { fmt.Println() }\n",
            }
        )!;

        var unit = build.Projects.Should().ContainSingle().Subject;
        (unit.Name, unit.Path, unit.Kind, unit.Package).Should().Be((name, ".", "entry", null));
        ArchitectureAnalyzer.Analyze(build).Findings.Should().BeEmpty();
    }

    [Fact]
    public void AGoModulesRootPackageHasItsImportsAndItsImporters()
    {
        var build = Build(
            new()
            {
                ["go.mod"] = "module example.com/shop\n\nrequire example.org/log v1.2.0\n",
                ["shop.go"] = """
                package shop

                import (
                    "example.com/shop/internal/core"
                    "example.com/shop/store/internal/db"
                    "example.org/log/text"
                )
                """,
                ["doc.go"] = """
                /*
                Package shop sells. Example:

                	package main

                	import "example.com/shop/example"
                */
                package shop

                import /* for its tables */ "example.com/shop/internal/core"
                """,
                ["internal/core/core.go"] = "package core\n",
                ["store/internal/db/db.go"] = "package db\n",
                ["cmd/shop/main.go"] = "package main\n\nimport \"example.com/shop\"\n",
                ["shop_test.go"] = "package shop\n\nimport \"example.com/shop/testonly\"\n",
                [".hidden/a.go"] = "package hidden\n",
                ["vendor/a/a.go"] = "package a\n",
                ["testdata/a.go"] = "package testdata\n",
                ["_old/a.go"] = "package old\n",
                ["tools/go.mod"] = "module example.com/tools\n",
                ["tools/a.go"] = "package tools\n",
            }
        )!;

        build
            .Projects.Select(unit => unit.Path + " > " + string.Join(", ", unit.References))
            .Should()
            .BeEquivalentTo(
                ". > internal/core, store/internal/db",
                "cmd/shop > .",
                "internal/core > ",
                "store/internal/db > "
            );
        var root = build.Projects.Single(unit => unit.Path is ".");
        (root.Name, root.Kind, root.Package).Should().Be(("shop", "library", "example.com/shop"));
        root.Packages.Should().ContainSingle().Which.Should().Be(new BuildPackage("example.org/log", "v1.2.0"));
        root.ReferenceLocations.Should().Contain("store/internal/db", "shop.go:5");
        // the root is above internal/, and outside the folder that holds store/internal/
        ArchitectureAnalyzer
            .Analyze(build)
            .Findings.Select(finding => finding.Key)
            .Should()
            .Equal("internal-import:.|store/internal/db");
    }

    [Fact]
    public void AGoModulesRootLibraryIsUnusedOnlyWhereNoMemberRequiresTheModule()
    {
        var build = Build(new() { ["go.mod"] = "module example.com/shop\n", ["shop.go"] = "package shop\n" })!;

        ArchitectureAnalyzer.Analyze(build).Findings.Should().BeEmpty();
        ArchitectureAnalyzer.Analyze(build, name => name is "example.com/shop").Findings.Should().BeEmpty();
        ArchitectureAnalyzer
            .Analyze(build, _ => false)
            .Findings.Should()
            .ContainSingle()
            .Which.Level.Should()
            .Be("info");
    }

    private static ProjectBuild? Build(Dictionary<string, string> files)
    {
        using var tree = new ReaderTree(files);
        var repository = tree.Repository();
        return new BuildReader(repository, new(repository)).Read();
    }

    [Fact]
    public void UnixAnalysisLinksCannotEscapeAndMalformedOrOversizedFilesRemainPartialEvidence()
    {
        if (OperatingSystem.IsWindows())
        {
            throw Xunit.Sdk.SkipException.ForSkip(
                "Unix symlink fixture; Windows creation may require developer mode or privileges."
            );
        }

        using var tree = new ReaderTree(new() { ["inside.cs"] = "public class Inside {}" });
        using var other = new ReaderTree(new() { ["outside.cs"] = "public class Outside {}" });
        File.CreateSymbolicLink(Path.Combine(tree.Root, "escape.cs"), Path.Combine(other.Root, "outside.cs"));
        File.CreateSymbolicLink(Path.Combine(tree.Root, "link.cs"), "inside.cs");
        File.WriteAllBytes(Path.Combine(tree.Root, "invalid.cs"), [0xff]);
        File.WriteAllBytes(Path.Combine(tree.Root, "oversized.cs"), new byte[4 * 1024 * 1024 + 1]);
        var repository = tree.Repository();
        repository.Read("link.cs").Should().Be("public class Inside {}");
        repository.Read("escape.cs").Should().BeEmpty();
        repository.Read("invalid.cs").Should().BeEmpty();
        repository.Read("oversized.cs").Should().BeEmpty();
        repository.Notes.Should().HaveCount(3);

        // read side by side, where a listing of the folder tells which files are links
        var together = tree.Repository();
        together.ReadAll(["inside.cs", "link.cs", "escape.cs", "invalid.cs", "oversized.cs"]);
        together.Read("link.cs").Should().Be("public class Inside {}");
        together.Read("escape.cs").Should().BeEmpty();
        together.Notes.Should().Equal(repository.Notes);
    }
}

internal sealed class ReaderTree : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("harness-reader-").FullName;
    public IReadOnlyList<string> Files { get; }

    public ReaderTree(Dictionary<string, string> files)
    {
        Files = files.Keys.Order(StringComparer.Ordinal).ToArray();
        foreach (var pair in files)
        {
            var path = Path.Combine(Root, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, pair.Value);
        }
    }

    public AnalysisRepository Repository() => new(Root, Files, TestContext.Current.CancellationToken);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
