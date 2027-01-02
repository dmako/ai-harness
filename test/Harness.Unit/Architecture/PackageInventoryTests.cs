using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class PackageInventoryTests
{
    private const string Csproj = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          <ItemGroup><PackageReference Include="Serilog" Version="4.0.0" /></ItemGroup>
        </Project>
        """;

    private static PackageInventory Read(ReaderTree tree)
    {
        var repository = tree.Repository();
        return new PackageInventoryReader(repository, new(repository)).Read();
    }

    private static PackageManifest Manifest(PackageInventory inventory, string path) =>
        inventory.Manifests.Single(manifest => manifest.Path == path);

    private static InventoryPackage Package(PackageManifest manifest, string key) =>
        manifest.Packages.Single(package => (package.Alias ?? package.Name) == key);

    [Fact]
    public void DotnetRepositoryWithClientAppListsNuGetAndNpmPackagesAndKeepsItsStructure()
    {
        Dictionary<string, string> dotnet = new()
        {
            ["src/Web/Web.csproj"] = Csproj,
            ["src/Web/Program.cs"] = "namespace Web; public static class Program {}",
            ["src/Web/Startup.cs"] = "namespace Web; public static class Startup {}",
            ["src/Web/Api.cs"] = "namespace Web; public static class Api {}",
        };
        Dictionary<string, string> mixed = new(dotnet)
        {
            ["src/Web/ClientApp/package.json"] = """
                { "name": "client", "private": true, "dependencies": { "react": "^18.2.0" } }
                """,
            ["src/Web/ClientApp/package-lock.json"] = """
                {
                  "name": "client", "lockfileVersion": 3,
                  "packages": {
                    "": { "name": "client", "dependencies": { "react": "^18.2.0" } },
                    "node_modules/react": { "version": "18.3.1" }
                  }
                }
                """,
            ["src/Web/ClientApp/src/index.ts"] = "import React from 'react';",
        };
        using var plain = new ReaderTree(dotnet);
        using var tree = new ReaderTree(mixed);

        var inventory = Read(tree);

        inventory.Ecosystems().Should().Equal(PackageEcosystem.NuGet, PackageEcosystem.Npm);
        var project = Manifest(inventory, "src/Web/Web.csproj");
        project.Ecosystem.Should().Be("nuget");
        project.Name.Should().Be("Web");
        project
            .Packages.Should()
            .ContainSingle()
            .Which.Should()
            .Match<InventoryPackage>(p => p.Name == "Serilog" && p.Declared == "4.0.0" && p.Version == "4.0.0");
        var client = Manifest(inventory, "src/Web/ClientApp/package.json");
        client.Ecosystem.Should().Be("npm");
        client.Name.Should().Be("client");
        client.Lock.Should().Be("src/Web/ClientApp/package-lock.json");
        Package(client, "react")
            .Should()
            .Match<InventoryPackage>(p =>
                p.Declared == "^18.2.0"
                && p.Version == "18.3.1"
                && p.Section == "dependencies"
                && p.At == "src/Web/ClientApp/package.json:1"
            );
        client.Unit().Packages.Should().Equal(new BuildPackage("react", "18.3.1"));

        // Structure and Layers keep their single language: the ClientApp changes nothing there.
        var baseline = plain.Repository();
        var repository = tree.Repository();
        var before = new BuildReader(baseline, new(baseline)).Read()!;
        var after = new BuildReader(repository, new(repository)).Read()!;
        after.Language.Should().Be("dotnet");
        after.Should().BeEquivalentTo(before);
        ArchitectureAnalyzer.Analyze(after).Should().BeEquivalentTo(ArchitectureAnalyzer.Analyze(before));
    }

    [Fact]
    public void PackageLockV1ReadsRootDependenciesScopedNamesAndAliases()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "app",
                  "dependencies": { "@scope/ui": "^2.0.0", "old": "npm:left-pad@^1.0.0", "lodash": "^4.17.0" },
                  "devDependencies": { "typescript": "~5.4.0" }
                }
                """,
                ["package-lock.json"] = """
                {
                  "name": "app", "lockfileVersion": 1, "requires": true,
                  "dependencies": {
                    "@scope/ui": { "version": "2.3.4" },
                    "old": { "version": "npm:left-pad@1.3.0" },
                    "lodash": { "version": "4.17.21", "dependencies": { "x": { "version": "1.0.0" } } },
                    "typescript": { "version": "5.4.5", "dev": true }
                  }
                }
                """,
            }
        );

        var manifest = Manifest(Read(tree), "package.json");

        manifest.Lock.Should().Be("package-lock.json");
        manifest.Notes.Should().BeNull();
        Package(manifest, "@scope/ui").Version.Should().Be("2.3.4");
        Package(manifest, "old")
            .Should()
            .Match<InventoryPackage>(p =>
                p.Name == "left-pad" && p.Alias == "old" && p.Version == "1.3.0" && p.Declared == "npm:left-pad@^1.0.0"
            );
        Package(manifest, "lodash").Version.Should().Be("4.17.21");
        Package(manifest, "typescript")
            .Should()
            .Match<InventoryPackage>(p => p.Version == "5.4.5" && p.Section == "devDependencies");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void PackageLockV2AndV3ReadWorkspaceVersionsNestedUnderTheirPackageAndLinks(int version)
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "monorepo", "private": true, "workspaces": ["packages/*"],
                  "devDependencies": { "lodash": "^4.17.0", "@types/node": "^20.0.0" }
                }
                """,
                ["packages/a/package.json"] = """
                {
                  "name": "@acme/a",
                  "dependencies": { "lodash": "^3.10.0", "@acme/b": "^1.0.0", "fmt": "npm:@scope/format@^2.0.0" }
                }
                """,
                ["packages/b/package.json"] = """
                { "name": "@acme/b", "version": "1.0.0", "dependencies": { "lodash": "^4.17.0" } }
                """,
                ["package-lock.json"] = $$"""
                {
                  "name": "monorepo", "lockfileVersion": {{version}},
                  "packages": {
                    "": { "name": "monorepo", "workspaces": ["packages/*"] },
                    "node_modules/@acme/a": { "resolved": "packages/a", "link": true },
                    "node_modules/@acme/b": { "resolved": "packages/b", "link": true },
                    "node_modules/lodash": { "version": "4.17.21" },
                    "node_modules/@types/node": { "version": "20.11.5" },
                    "packages/a": { "name": "@acme/a" },
                    "packages/a/node_modules/lodash": { "version": "3.10.1" },
                    "packages/a/node_modules/fmt": { "name": "@scope/format", "version": "2.1.0" },
                    "packages/b": { "name": "@acme/b", "version": "1.0.0" }
                  },
                  "dependencies": { "lodash": { "version": "0.0.1" } }
                }
                """,
            }
        );

        var inventory = Read(tree);

        var root = Manifest(inventory, "package.json");
        Package(root, "lodash").Version.Should().Be("4.17.21");
        Package(root, "@types/node").Version.Should().Be("20.11.5");
        var a = Manifest(inventory, "packages/a/package.json");
        a.Lock.Should().Be("package-lock.json");
        Package(a, "lodash").Version.Should().Be("3.10.1", "the version nested under the workspace package wins");
        Package(a, "@acme/b")
            .Should()
            .Match<InventoryPackage>(p => p.Source == PackageSources.Workspace && p.Version == null);
        Package(a, "fmt").Should().Match<InventoryPackage>(p => p.Name == "@scope/format" && p.Version == "2.1.0");
        Package(Manifest(inventory, "packages/b/package.json"), "lodash").Version.Should().Be("4.17.21");
    }

    [Fact]
    public void YarnLockV1ReadsScopedNamesAliasesWorkspaceRangesAndWorkspaceLinks()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "root", "private": true, "workspaces": { "packages": ["apps/*"] },
                  "dependencies": { "@babel/core": "^7.1.0", "lodash": "^4.17.0", "pad": "npm:left-pad@^1.1.0" }
                }
                """,
                ["apps/web/package.json"] = """
                { "name": "web", "dependencies": { "lodash": "^3.0.0", "shared": "1.0.0", "@babel/core": "^7.2.0" } }
                """,
                ["apps/shared/package.json"] = """{ "name": "shared", "version": "1.0.0" }""",
                ["yarn.lock"] = """
                # THIS IS AN AUTOGENERATED FILE. DO NOT EDIT THIS FILE DIRECTLY.
                # yarn lockfile v1


                "@babel/core@^7.1.0", "@babel/core@^7.2.0":
                  version "7.24.0"
                  resolved "https://registry.yarnpkg.com/@babel/core/-/core-7.24.0.tgz#abc"
                  dependencies:
                    lodash "^4.17.0"

                lodash@^3.0.0:
                  version "3.10.1"

                lodash@^4.17.0:
                  version "4.17.21"

                "pad@npm:left-pad@^1.1.0":
                  version "1.3.0"
                """,
            }
        );

        var inventory = Read(tree);

        var root = Manifest(inventory, "package.json");
        root.Lock.Should().Be("yarn.lock");
        Package(root, "@babel/core").Version.Should().Be("7.24.0");
        Package(root, "lodash").Version.Should().Be("4.17.21");
        Package(root, "pad").Should().Match<InventoryPackage>(p => p.Name == "left-pad" && p.Version == "1.3.0");
        var web = Manifest(inventory, "apps/web/package.json");
        web.Lock.Should().Be("yarn.lock");
        Package(web, "lodash").Version.Should().Be("3.10.1");
        Package(web, "@babel/core").Version.Should().Be("7.24.0");
        Package(web, "shared")
            .Should()
            .Match<InventoryPackage>(p => p.Source == PackageSources.Workspace && p.Version == null);
    }

    [Fact]
    public void WorkspaceFileGitAndUrlDependenciesHaveNoRegistryVersion()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "app",
                  "dependencies": {
                    "ws": "workspace:*",
                    "local": "file:../local",
                    "rel": "./vendor/rel",
                    "linked": "link:../linked",
                    "gitdep": "git+ssh://git@github.com/acme/gitdep.git#v1.0.0",
                    "short": "acme/short#main",
                    "hub": "github:acme/hub",
                    "tar": "https://example.com/tar-1.0.0.tgz",
                    "https-git": "https://github.com/acme/repo.git#v2",
                    "react": "18.2.0"
                  }
                }
                """,
                ["package-lock.json"] = """
                {
                  "lockfileVersion": 3,
                  "packages": {
                    "node_modules/local": { "resolved": "../local", "link": true },
                    "node_modules/gitdep": { "version": "1.0.0", "resolved": "git+ssh://git@github.com/acme/gitdep.git#abc" },
                    "node_modules/short": { "version": "2.0.0" },
                    "node_modules/hub": { "version": "3.0.0" },
                    "node_modules/tar": { "version": "1.0.0", "resolved": "https://example.com/tar-1.0.0.tgz" },
                    "node_modules/https-git": { "version": "2.0.0" },
                    "node_modules/react": { "version": "18.2.0" }
                  }
                }
                """,
            }
        );

        var manifest = Manifest(Read(tree), "package.json");

        var sources = manifest.Packages.ToDictionary(p => p.Name, p => p.Source);
        sources
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string>
                {
                    ["ws"] = PackageSources.Workspace,
                    ["local"] = PackageSources.File,
                    ["rel"] = PackageSources.File,
                    ["linked"] = PackageSources.File,
                    ["gitdep"] = PackageSources.Git,
                    ["short"] = PackageSources.Git,
                    ["hub"] = PackageSources.Git,
                    ["tar"] = PackageSources.Url,
                    ["https-git"] = PackageSources.Git,
                    ["react"] = PackageSources.Registry,
                }
            );
        manifest.Packages.Where(p => p.Name != "react").Should().AllSatisfy(p => p.Version.Should().BeNull());
        Package(manifest, "react").Version.Should().Be("18.2.0");
        manifest
            .Unit()
            .Packages.Where(p => p.Name != "react")
            .Should()
            .AllSatisfy(p => PackageEcosystem.Npm.InUse(p.Version, p.Unresolved).Should().BeNull());
    }

    [Fact]
    public void ManifestWithoutLockFileKeepsDeclaredRangesWithNoVersionInUse()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["web/package.json"] = """
                { "name": "web", "dependencies": { "react": "^18.2.0", "vue": "3.4.0" }, "peerDependencies": { "react": "^18" } }
                """,
                // a lock file of another project above does not cover it
                ["package.json"] = """{ "name": "tools", "devDependencies": { "eslint": "^9.0.0" } }""",
                ["package-lock.json"] = """
                { "lockfileVersion": 3, "packages": { "node_modules/react": { "version": "17.0.0" } } }
                """,
            }
        );

        var web = Manifest(Read(tree), "web/package.json");

        web.Lock.Should().BeNull();
        web.Notes.Should().BeNull();
        web.Packages.Should().HaveCount(2, "a name in two sections is listed once, from the first");
        Package(web, "react")
            .Should()
            .Match<InventoryPackage>(p => p.Declared == "^18.2.0" && p.Version == null && p.Section == "dependencies");
        Package(web, "vue").Version.Should().BeNull("an exact declared version is not proof of what is installed");
        web.Unit()
            .Packages.Should()
            .AllSatisfy(p => PackageEcosystem.Npm.InUse(p.Version, p.Unresolved).Should().BeNull());
    }

    [Fact]
    public void PackageJsonAndLockFilesInsideNodeModulesAndGeneratedFoldersAreIgnored()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """{ "name": "app", "dependencies": { "left-pad": "^1.0.0" } }""",
                ["node_modules/left-pad/package.json"] = """{ "name": "left-pad", "dependencies": { "x": "1" } }""",
                ["node_modules/left-pad/package-lock.json"] = """
                { "lockfileVersion": 3, "packages": { "node_modules/x": { "version": "1.0.0" } } }
                """,
                ["node_modules/package-lock.json"] = "{ broken",
                ["packages/a/node_modules/b/package.json"] = """{ "name": "b" }""",
                ["dist/package.json"] = """{ "name": "app-dist" }""",
                ["src/Web/bin/Debug/package.json"] = """{ "name": "copy" }""",
            }
        );

        var inventory = Read(tree);

        inventory.Manifests.Select(m => m.Path).Should().Equal("package.json");
        Manifest(inventory, "package.json").Should().Match<PackageManifest>(m => m.Lock == null && m.Notes == null);
    }

    [Theory]
    [InlineData("package-lock.json", "{ \"lockfileVersion\": 3, \"packages\": { ", "damaged JSON")]
    [InlineData(
        "package-lock.json",
        "{ \"lockfileVersion\": 4, \"packages\": {} }",
        "lockfileVersion 4 is not supported"
    )]
    [InlineData("package-lock.json", "[1, 2]", "not a package-lock object")]
    [InlineData("package-lock.json", "{}", "has no lockfileVersion")]
    [InlineData("package-lock.json", "{ \"lockfileVersion\": \"2\" }", "lockfileVersion \"2\" is not supported")]
    [InlineData(
        "package-lock.json",
        "{ \"lockfileVersion\": 1, \"dependencies\": [] }",
        "dependencies is not an object"
    )]
    [InlineData("yarn.lock", "# yarn lockfile v1\n\nreact@^18.2.0\n  version \"18.2.0\"\n", "damaged at line 3")]
    public void DamagedOrUnsupportedLockFileKeepsDeclaredRangesWithANote(string name, string text, string note)
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """{ "name": "app", "dependencies": { "react": "^18.2.0" } }""",
                ["other/package.json"] = """{ "name": "other", "dependencies": { "vue": "^3.0.0" } }""",
                [name] = text,
            }
        );

        var inventory = Read(tree);

        var manifest = Manifest(inventory, "package.json");
        manifest.Lock.Should().BeNull();
        manifest.Notes.Should().ContainSingle().Which.Should().StartWith(name + " ").And.Contain(note);
        Package(manifest, "react").Should().Match<InventoryPackage>(p => p.Declared == "^18.2.0" && p.Version == null);
        inventory.Notes().Should().Equal(manifest.Notes);
        Package(Manifest(inventory, "other/package.json"), "vue").Declared.Should().Be("^3.0.0");
    }

    [Fact]
    public void PackageLockSkipsWhatIsNoEntryAndAVersionTwoWithoutPackagesIsReadFromItsDependencies()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["a/package.json"] = """{ "name": "a", "dependencies": { "react": "^18.0.0", "vue": "^3.0.0" } }""",
                ["a/package-lock.json"] = """
                { "lockfileVersion": 2, "dependencies": { "react": { "version": "18.2.0" }, "vue": "3.0.0" } }
                """,
                ["b/package.json"] = """{ "name": "b", "dependencies": { "react": "^18.0.0", "vue": "^3.0.0" } }""",
                ["b/package-lock.json"] = """
                { "lockfileVersion": 3, "packages": { "node_modules/react": { "version": "18.3.0" }, "node_modules/vue": 1 } }
                """,
            }
        );

        var inventory = Read(tree);

        foreach (var (path, react) in new[] { ("a/package.json", "18.2.0"), ("b/package.json", "18.3.0") })
        {
            var manifest = Manifest(inventory, path);
            Package(manifest, "react").Version.Should().Be(react);
            Package(manifest, "vue").Version.Should().BeNull();
        }
    }

    [Fact]
    public void DamagedPackageJsonIsListedWithANote()
    {
        using var tree = new ReaderTree(new() { ["package.json"] = "{ \"name\": ", ["App.csproj"] = Csproj });

        var inventory = Read(tree);

        Manifest(inventory, "package.json")
            .Should()
            .Match<PackageManifest>(m => m.Packages.Count == 0 && m.Notes!.Count == 1);
        Manifest(inventory, "App.csproj").Packages.Should().ContainSingle();
    }

    [Fact]
    public void WorkspaceGlobsAreComparedInProportionToThePackages()
    {
        var (few, many) = (GlobMatches(40), GlobMatches(80));

        few.Should().BePositive();
        many.Should().BeLessThanOrEqualTo(few * 2, "twice the packages may take twice the work, not four times");
    }

    /// <summary>The glob matches of reading a workspace with that many packages, which the last glob includes.</summary>
    private static int GlobMatches(int count)
    {
        Dictionary<string, string> files = new()
        {
            ["package.json"] = """{ "name": "root", "workspaces": ["apps/*", "tools/*", "packages/*"] }""",
        };
        for (var index = 0; index < count; index++)
        {
            files[string.Create(CultureInfo.InvariantCulture, $"packages/p{index}/package.json")] = string.Create(
                CultureInfo.InvariantCulture,
                $$"""{ "name": "p{{index}}", "dependencies": { "p{{(index + 1) % count}}": "^1.0.0" } }"""
            );
        }
        files["yarn.lock"] = "# yarn lockfile v1\n";
        using var tree = new ReaderTree(files);
        var repository = tree.Repository();
        var reader = new PackageInventoryReader(repository, new(repository));

        var packages = reader.Read().Manifests.SelectMany(manifest => manifest.Packages).ToArray();

        packages.Should().HaveCount(count).And.OnlyContain(package => package.Source == PackageSources.Workspace);
        return reader.GlobMatches;
    }

    [Fact]
    public void ComparingWorkspaceGlobsBuildsNothingHoweverManyThereAre()
    {
        // more than the 15 patterns that Regex's static methods keep
        var globs = Enumerable
            .Range(0, 40)
            .Select(index => string.Create(CultureInfo.InvariantCulture, $"packages/group{index}/*"))
            .ToArray();
        BuildReader.Glob(globs[0], "packages/group0/a").Should().BeTrue();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var matches = 0;
        for (var round = 0; round < 10; round++)
        {
            foreach (var glob in globs)
            {
                matches += BuildReader.Glob(glob, "packages/group7/a") ? 1 : 0;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        matches.Should().Be(10);
        // building a regex for each of the 400 takes about 1 MB
        allocated.Should().BeLessThan(100_000);
    }

    [Theory]
    [InlineData("packages/*", "packages/a", true)]
    [InlineData("./packages/*/", "packages/a", true)]
    [InlineData("packages/*", "packages/a/b", false)]
    [InlineData("packages/*", "packages", false)]
    [InlineData("packages/*", "other/packages/a", false)]
    [InlineData("*/test-*-x", "a/test-b-c-x", true)]
    [InlineData("tests/test-*", "tests/other", false)]
    [InlineData("a*b*c", "abbcbc", true)]
    [InlineData("a*b*c", "ab/c", false)]
    [InlineData("p?", "pa", true)]
    [InlineData("p?", "p", false)]
    [InlineData("p?a", "p/a", false)]
    [InlineData("packages/**", "packages/a/b", true)]
    [InlineData("packages/**", "packages", false)]
    [InlineData("**", "a", true)]
    [InlineData("**", "a/b", false)]
    [InlineData("**/a", "x/y/a", false)]
    [InlineData("!packages/a", "packages/a", false)]
    [InlineData("a.b", "axb", false)]
    [InlineData("Packages/*", "packages/a", false)]
    [InlineData("[ab]", "a", false)]
    [InlineData("[ab]*", "[ab]c", true)]
    [InlineData("a\\*", "a\\b", true)]
    [InlineData("a\\b", "ab", false)]
    public void WorkspaceGlobsTakeOnlyStarsAndQuestionMarks(string glob, string folder, bool expected) =>
        BuildReader.Glob(glob, folder).Should().Be(expected);

    [Fact]
    public void ReadingALargePackageLockStaysFast()
    {
        const int Count = 6000;
        var dependencies = new StringBuilder();
        var packages = new StringBuilder("\"\": { \"name\": \"big\" }");
        for (var index = 0; index < Count; index++)
        {
            var name = index % 3 is 0 ? $"@scope{index % 50}/pkg{index}" : $"pkg{index}";
            dependencies.Append(CultureInfo.InvariantCulture, $"\"{name}\": \"^1.{index % 7}.0\",\n");
            packages.Append(
                CultureInfo.InvariantCulture,
                $$"""
                ,
                    "node_modules/{{name}}": {
                      "version": "1.{{index % 7}}.{{index % 11}}",
                      "resolved": "https://registry.npmjs.org/{{name}}/-/pkg-1.0.0.tgz",
                      "integrity": "sha512-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==",
                      "dev": true,
                      "license": "MIT",
                      "engines": {
                        "node": ">=18"
                      }
                    }
                """
            );
        }
        var lockText = "{\n  \"name\": \"big\", \"lockfileVersion\": 3,\n  \"packages\": {\n" + packages + "\n  }\n}\n";
        var manifestText = "{ \"name\": \"big\", \"dependencies\": {\n" + dependencies + "\"last\": \"1.0.0\"\n} }\n";
        using var tree = new ReaderTree(new() { ["package.json"] = manifestText, ["package-lock.json"] = lockText });
        lockText.Count(c => c == '\n').Should().BeGreaterThanOrEqualTo(60_000);

        var watch = Stopwatch.StartNew();
        var inventory = Read(tree);
        watch.Stop();

        var manifest = Manifest(inventory, "package.json");
        manifest.Packages.Should().HaveCount(Count + 1);
        manifest.Packages.Count(p => p.Version is not null).Should().Be(Count);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"package inventory of a {lockText.Count(c => c == '\n')}-line package-lock.json: {watch.ElapsedMilliseconds} ms"
        );
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }
}
