using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The npm versions in use from pnpm-lock.yaml (TASK-0331). The fixtures are written by hand in the shape pnpm gives
/// each lockfileVersion, or cut down from files it wrote (<see cref="Pnpm12"/>, <see cref="Lock130"/>).
/// </summary>
public sealed class PnpmLockTests
{
    private const string Workspace = "packages:\n  - 'packages/*'\n";

    private const string RootManifest = """
        {
          "name": "root", "private": true,
          "dependencies": {
            "react": "^18.0.0", "@scope/ui": "^2.0.0", "pad": "npm:left-pad@^1.0.0", "fmt": "npm:@acme/format@^2.0.0",
            "private": "^1.0.0", "gitdep": "^1.0.0", "tar": "^1.0.0", "vendored": "^1.0.0"
          },
          "devDependencies": { "react-dom": "^18.0.0" },
          "optionalDependencies": { "fsevents": "^2.0.0" }
        }
        """;

    private const string MemberManifest = """
        {
          "name": "@acme/a",
          "dependencies": { "react": "^17.0.0", "@acme/b": "workspace:^", "shared": "^1.0.0" }
        }
        """;

    private const string Lock54 = """
        lockfileVersion: 5.4

        importers:

          .:
            specifiers:
              '@scope/ui': ^2.0.0
              fmt: npm:@acme/format@^2.0.0
              fsevents: ^2.0.0
              gitdep: ^1.0.0
              pad: npm:left-pad@^1.0.0
              private: ^1.0.0
              react: ^18.0.0
              react-dom: ^18.0.0
              tar: ^1.0.0
              vendored: ^1.0.0
            dependencies:
              '@scope/ui': 2.3.4_react-dom@18.3.1+react@18.3.1
              fmt: /@acme/format/2.1.0_react@18.3.1
              gitdep: github.com/acme/gitdep/1d7e288222b53a0cab90a331f1865220ec29560c
              pad: /left-pad/1.3.0
              private: registry.acme.test/private/1.2.0
              react: 18.3.1
              tar: '@example.com/tar-1.0.0.tgz'
              vendored: file:vendor/vendored
            devDependencies:
              react-dom: 18.3.1_react@18.3.1
            optionalDependencies:
              fsevents: 2.3.3

          packages/a:
            specifiers:
              '@acme/b': workspace:^
              react: ^17.0.0
              shared: ^1.0.0
            dependencies:
              '@acme/b': link:../b
              react: 17.0.2
              shared: link:../b

          packages/b:
            specifiers: {}

        packages:

          /react/18.3.1:
            resolution: {integrity: sha512-AAAA}
            dev: false
        """;

    private const string Lock60 = """
        lockfileVersion: '6.0'

        settings:
          autoInstallPeers: true

        importers:

          .:
            dependencies:
              '@scope/ui':
                specifier: ^2.0.0
                version: 2.3.4(react-dom@18.3.1)(react@18.3.1)
              fmt:
                specifier: npm:@acme/format@^2.0.0
                version: /@acme/format@2.1.0(react@18.3.1)
              gitdep:
                specifier: ^1.0.0
                version: github.com/acme/gitdep/1d7e288222b53a0cab90a331f1865220ec29560c
              pad:
                specifier: npm:left-pad@^1.0.0
                version: /left-pad@1.3.0
              private:
                specifier: ^1.0.0
                version: registry.acme.test/private@1.2.0
              react:
                specifier: ^18.0.0
                version: 18.3.1
              tar:
                specifier: ^1.0.0
                version: '@example.com/tar-1.0.0.tgz'
              vendored:
                specifier: ^1.0.0
                version: file:vendor/vendored
            devDependencies:
              react-dom:
                specifier: ^18.0.0
                version: 18.3.1(react@18.3.1)
            optionalDependencies:
              fsevents:
                specifier: ^2.0.0
                version: 2.3.3(patch_hash=abc)

          packages/a:
            dependencies:
              '@acme/b':
                specifier: workspace:^
                version: link:../b
              react:
                specifier: ^17.0.0
                version: 17.0.2
              shared:
                specifier: ^1.0.0
                version: link:../b

          packages/b: {}

        packages:

          /react@18.3.1:
            resolution: {integrity: sha512-AAAA}
            dev: false
        """;

    private const string Lock90 = """
        lockfileVersion: '9.0'

        settings:
          autoInstallPeers: true

        catalogs:
          default:
            react:
              specifier: ^18.0.0
              version: 18.3.1

        importers:

          .:
            dependencies:
              '@scope/ui':
                specifier: ^2.0.0
                version: 2.3.4(react-dom@18.3.1(react@18.3.1))(react@18.3.1)
              fmt:
                specifier: npm:@acme/format@^2.0.0
                version: '@acme/format@2.1.0(react@18.3.1)'
              gitdep:
                specifier: ^1.0.0
                version: https://codeload.github.com/acme/gitdep/tar.gz/1d7e288222b53a0cab90a331f1865220ec29560c
              pad:
                specifier: npm:left-pad@^1.0.0
                version: left-pad@1.3.0
              private:
                specifier: ^1.0.0
                version: 1.2.0
              react:
                specifier: 'catalog:'
                version: 18.3.1
              tar:
                specifier: ^1.0.0
                version: https://example.com/tar-1.0.0.tgz
              vendored:
                specifier: ^1.0.0
                version: vendored@file:vendor/vendored(react@18.3.1)
            devDependencies:
              react-dom:
                specifier: ^18.0.0
                version: 18.3.1(react@18.3.1)
            optionalDependencies:
              fsevents:
                specifier: ^2.0.0
                version: 2.3.3(patch_hash=abc)

          packages/a:
            dependencies:
              '@acme/b':
                specifier: workspace:^
                version: link:../b
              react:
                specifier: ^17.0.0
                version: 17.0.2
              shared:
                specifier: ^1.0.0
                version: link:../b

          packages/b: {}

        packages:

          react@18.3.1:
            resolution: {integrity: sha512-AAAA}

        snapshots:

          react@18.3.1: {}
        """;

    /// <summary>What pnpm 12.31 wrote for a workspace, cut down to a few packages.</summary>
    private const string Pnpm12 = """
        lockfileVersion: '9.0'

        settings:
          autoInstallPeers: true
          excludeLinksFromLockfile: false

        catalogs:
          default:
            react:
              specifier: ^18.0.0
              version: 18.3.1
          old:
            react-dom:
              specifier: ^18.0.0
              version: 18.3.1

        overrides:
          js-tokens: 4.0.0

        importers:

          .:
            dependencies:
              '@babel/helper-module-transforms':
                specifier: ^7.0.0
                version: 7.29.20(@babel/core@7.29.21)
              pad:
                specifier: npm:left-pad@^1.0.0
                version: left-pad@1.3.0
              react:
                specifier: 'catalog:'
                version: 18.3.1
            devDependencies:
              '@babel/core':
                specifier: ^7.24.0
                version: 7.29.21
              react-dom:
                specifier: catalog:old
                version: 18.3.1(react@18.3.1)
            optionalDependencies:
              fsevents:
                specifier: ^2.3.0
                version: 2.3.3

          packages/a:
            dependencies:
              '@acme/b':
                specifier: workspace:^
                version: link:../b
              react:
                specifier: ^17.0.0
                version: 17.0.2

          packages/b: {}

        packages:

          js-tokens@4.0.0:
            resolution: {integrity: sha512-AAAA}

          react-dom@18.3.1:
            resolution: {integrity: sha512-AAAA}
            peerDependencies:
              react: ^18.3.1

        snapshots:

          js-tokens@4.0.0: {}

          react-dom@18.3.1(react@18.3.1):
            dependencies:
              react: 18.3.1
        """;

    /// <summary>The format pnpm 13 writes, and pnpm 12 with <c>lockfile.format: v13</c>, cut down likewise.</summary>
    private const string Lock130 = """
        {
        	"lockfileVersion": "13.0",

        	"settings": {
        		"autoInstallPeers": true,
        		"catalogs": {
        			"default": {
        				"react": {
        					"specifier": "^18.2.0",
        					"version": "18.3.1",
        				},
        			},
        		},
        	},

        	"projects": {
        		".": {
        			"dependencies": {
        				"ms": "2.1.2",
        				"react": "catalog:",
        			},
        		},
        	},

        	"packages": {
        		"react@18.3.1": {
        			"integrity": "sha512-AAAA",
        			"engines": {"node": ">=0.10.0"},
        		},
        	},
        }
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

    private static Dictionary<string, string> Monorepo(string lockText) =>
        new()
        {
            ["package.json"] = RootManifest,
            ["pnpm-workspace.yaml"] = Workspace,
            ["packages/a/package.json"] = MemberManifest,
            ["packages/b/package.json"] = """{ "name": "@acme/b", "version": "1.0.0" }""",
            ["pnpm-lock.yaml"] = lockText,
        };

    private static void ShouldReadTheMonorepo(string lockText)
    {
        using var tree = new ReaderTree(Monorepo(lockText));

        var inventory = Read(tree);

        inventory.Notes().Should().BeEmpty();
        var root = Manifest(inventory, "package.json");
        root.Lock.Should().Be("pnpm-lock.yaml");
        root.Packages.Select(p => (p.Alias ?? p.Name, p.Name, p.Version, p.Source))
            .Should()
            .BeEquivalentTo([
                Registry("react", "18.3.1"),
                Registry("@scope/ui", "2.3.4"),
                ("pad", "left-pad", "1.3.0", PackageSources.Registry),
                ("fmt", "@acme/format", "2.1.0", PackageSources.Registry),
                Registry("private", "1.2.0"),
                Other("gitdep", PackageSources.Git),
                Other("tar", PackageSources.Url),
                Other("vendored", PackageSources.File),
                Registry("react-dom", "18.3.1"),
                Registry("fsevents", "2.3.3"),
            ]);
        var member = Manifest(inventory, "packages/a/package.json");
        member.Lock.Should().Be("pnpm-lock.yaml");
        member
            .Packages.Select(p => (p.Alias ?? p.Name, p.Name, p.Version, p.Source))
            .Should()
            .BeEquivalentTo([
                Registry("react", "17.0.2"),
                Other("@acme/b", PackageSources.Workspace),
                // declared as a range, installed as a link to the workspace package
                Other("shared", PackageSources.Workspace),
            ]);
        InventoryLookup
            .InUse(inventory)
            .Select(use => use.Package.Name)
            .Distinct()
            .Should()
            .BeEquivalentTo(
                ["react", "@scope/ui", "left-pad", "@acme/format", "private", "react-dom", "fsevents"],
                "git, tarball, folder and workspace packages are never looked up"
            );
    }

    private static (string, string, string?, string) Registry(string name, string version) =>
        (name, name, version, PackageSources.Registry);

    private static (string, string, string?, string) Other(string name, string source) => (name, name, null, source);

    [Theory]
    [InlineData("5.0")]
    [InlineData("5.3")]
    [InlineData("5.4")]
    [InlineData("'5.4'")]
    public void LockFileVersion5ReadsEveryImporter(string version) =>
        ShouldReadTheMonorepo(
            Lock54.Replace("lockfileVersion: 5.4", "lockfileVersion: " + version, StringComparison.Ordinal)
        );

    [Theory]
    [InlineData("'6.0'")]
    [InlineData("'6.1'")]
    public void LockFileVersion6ReadsEveryImporter(string version) =>
        ShouldReadTheMonorepo(
            Lock60.Replace("lockfileVersion: '6.0'", "lockfileVersion: " + version, StringComparison.Ordinal)
        );

    [Fact]
    public void LockFileVersion9ReadsEveryImporterAndCatalogRanges() => ShouldReadTheMonorepo(Lock90);

    [Fact]
    public void TheLockFileOfPnpm12ReadsWorkspacesAndCatalogs()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "root", "private": true,
                  "dependencies": {
                    "react": "catalog:", "pad": "npm:left-pad@^1.0.0", "@babel/helper-module-transforms": "^7.0.0"
                  },
                  "devDependencies": { "react-dom": "catalog:old", "@babel/core": "^7.24.0" },
                  "optionalDependencies": { "fsevents": "^2.3.0" }
                }
                """,
                ["pnpm-workspace.yaml"] = Workspace,
                ["packages/a/package.json"] = """
                { "name": "@acme/a", "dependencies": { "react": "^17.0.0", "@acme/b": "workspace:^" } }
                """,
                ["packages/b/package.json"] = """{ "name": "@acme/b", "version": "1.0.0" }""",
                ["pnpm-lock.yaml"] = Pnpm12,
            }
        );

        var inventory = Read(tree);

        inventory.Notes().Should().BeEmpty();
        Manifest(inventory, "package.json")
            .Packages.Select(p => (p.Alias ?? p.Name, p.Name, p.Version, p.Source))
            .Should()
            .BeEquivalentTo([
                Registry("react", "18.3.1"),
                ("pad", "left-pad", "1.3.0", PackageSources.Registry),
                Registry("@babel/helper-module-transforms", "7.29.20"),
                Registry("react-dom", "18.3.1"),
                Registry("@babel/core", "7.29.21"),
                Registry("fsevents", "2.3.3"),
            ]);
        Manifest(inventory, "packages/a/package.json")
            .Packages.Select(p => (p.Alias ?? p.Name, p.Name, p.Version, p.Source))
            .Should()
            .BeEquivalentTo([Registry("react", "17.0.2"), Other("@acme/b", PackageSources.Workspace)]);
    }

    [Fact]
    public void CarriageReturnsAndAByteOrderMarkDoNotMatter() =>
        ShouldReadTheMonorepo("\uFEFF" + Lock90.ReplaceLineEndings("\r\n"));

    [Theory]
    [InlineData(
        "lockfileVersion: 5.4\n\nspecifiers:\n  react: ^18.0.0\n  vite: ^5.0.0\n\n"
            + "dependencies:\n  react: 18.3.1\n\ndevDependencies:\n  vite: 5.4.0_@types+node@22.0.0\n\n"
            + "packages:\n\n  /react/18.3.1:\n    dev: false\n"
    )]
    [InlineData(
        "lockfileVersion: '6.0'\n\ndependencies:\n  react:\n    specifier: ^18.0.0\n    version: 18.3.1\n\n"
            + "devDependencies:\n  vite:\n    specifier: ^5.0.0\n    version: 5.4.0(@types/node@22.0.0)\n\n"
            + "packages:\n\n  /react@18.3.1:\n    dev: false\n"
    )]
    public void ASingleProjectBeforeVersion9HasNoImporters(string lockText)
    {
        using var tree = new ReaderTree(
            new()
            {
                ["web/package.json"] = """
                { "name": "web", "dependencies": { "react": "^18.0.0" }, "devDependencies": { "vite": "^5.0.0" } }
                """,
                ["web/pnpm-lock.yaml"] = lockText,
            }
        );

        var web = Manifest(Read(tree), "web/package.json");

        web.Lock.Should().Be("web/pnpm-lock.yaml");
        web.Notes.Should().BeNull();
        Package(web, "react").Version.Should().Be("18.3.1");
        Package(web, "vite").Version.Should().Be("5.4.0");
    }

    [Fact]
    public void TheDocumentOfPnpmsOwnPackagesIsPassedOver()
    {
        const string Own = """
            ---
            lockfileVersion: '9.0'

            importers:

              .:
                configDependencies: {}
                packageManagerDependencies:
                  pnpm:
                    specifier: 11.0.0
                    version: 11.0.0

            packages:

              pnpm@11.0.0:
                resolution: {integrity: sha512-AAAA}

            snapshots:

              pnpm@11.0.0: {}

            ---

            """;
        ShouldReadTheMonorepo(Own.ReplaceLineEndings("\n") + Lock90.ReplaceLineEndings("\n"));

        using var alone = new ReaderTree(Monorepo(Own));
        Manifest(Read(alone), "package.json").Notes.Should().ContainSingle().Which.Should().Contain("only pnpm's own");
    }

    [Fact]
    public void LinksToFoldersThatAreNoPackageOfTheRepositoryAreFolders()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                {
                  "name": "app",
                  "dependencies": { "member": "link:./packages/member", "plain": "link:./plain", "out": "^1.0.0",
                    "types": "jsr:^1.0.0" }
                }
                """,
                ["packages/member/package.json"] = """{ "name": "member" }""",
                ["outside/package.json"] = """{ "name": "outside" }""",
                ["pnpm-lock.yaml"] = """
                lockfileVersion: '9.0'
                importers:
                  .:
                    dependencies:
                      member: {specifier: 'link:./packages/member', version: 'link:packages/member'}
                      plain: {specifier: 'link:./plain', version: 'link:plain'}
                      out: {specifier: ^1.0.0, version: 'link:../outside'}
                      types: {specifier: 'jsr:^1.0.0', version: '@jsr/std__types@1.0.0'}
                packages:
                  '@jsr/std__types@1.0.0': {}
                snapshots:
                  '@jsr/std__types@1.0.0': {}
                """,
            }
        );

        var app = Manifest(Read(tree), "package.json");

        Package(app, "member").Source.Should().Be(PackageSources.Workspace);
        Package(app, "plain").Source.Should().Be(PackageSources.File);
        Package(app, "out").Source.Should().Be(PackageSources.File, "it leaves the repository");
        Package(app, "types").Version.Should().BeNull("the npm registry does not have it under its @jsr/ name");
    }

    public static TheoryData<string, string> Unreadable =>
        new()
        {
            { "lockfileVersion: '13.0'\n", "lockfileVersion 13.0 is not supported (5.0 to 5.4, 6.0, 6.1 and 9.0 are)" },
            { Lock130, "lockfileVersion 13.0 is not supported" },
            { "lockfileVersion: 7.0\n", "lockfileVersion 7.0 is not supported" },
            { "lockfileVersion: 9.1\n", "lockfileVersion 9.1 is not supported" },
            { "", "has no lockfileVersion" },
            { "importers:\n  .: {}\n", "has no lockfileVersion" },
            { "- a\n- b\n", "is not a pnpm lock file" },
            { "lockfileVersion: '9.0'\nimporters:\n  .:\n    dependencies: {react\n", "damaged YAML at line" },
            { "<<<<<<< HEAD\nlockfileVersion: '9.0'\n=======\n>>>>>>> x\n", "damaged YAML" },
            // cut short: the versions are there, the packages that follow them are not
            { Lock90[..Lock90.IndexOf("packages:\n\n  react", StringComparison.Ordinal)], "is cut short" },
            { Lock90[..Lock90.IndexOf("snapshots:", StringComparison.Ordinal)], "is cut short" },
            { "lockfileVersion: '9.0'\nx: &a [y]\nz: *a\n", "uses a YAML alias" },
            { "lockfileVersion: '9.0'\nx: " + new string('[', 100_000), "nested deeper than 64 levels" },
            { "lockfileVersion: '9.0'\nx: " + new string('a', 200_000), "longer than 64 KiB" },
            { "lockfileVersion: \"" + new string('9', 100), "damaged YAML" },
            { "lockfileVersion: " + new string('9', 100), "lockfileVersion 99999999999999999999… is not supported" },
        };

    [Theory]
    [MemberData(nameof(Unreadable), DisableDiscoveryEnumeration = true)]
    public void AnUnreadableLockFileKeepsTheDeclaredRangesWithANote(string lockText, string note)
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """{ "name": "app", "dependencies": { "react": "^18.2.0" } }""",
                ["pnpm-lock.yaml"] = lockText,
            }
        );

        var app = Manifest(Read(tree), "package.json");

        app.Lock.Should().BeNull();
        app.Notes.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("pnpm-lock.yaml ")
            .And.Contain(note)
            .And.EndWith("; declared ranges are kept");
        Package(app, "react").Should().Match<InventoryPackage>(p => p.Declared == "^18.2.0" && p.Version == null);
    }

    [Fact]
    public void OtherShapesWhereValuesBelongAreSkipped()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """
                { "name": "app", "dependencies": { "a": "1", "b": "1", "c": "1", "d": "1", "e": "1" } }
                """,
                ["pnpm-lock.yaml"] = """
                lockfileVersion: '9.0'
                ? [complex, key]
                : value
                importers:
                  odd: text
                  .:
                    devDependencies: []
                    dependencies:
                      a: [1.0.0]
                      b: {specifier: '1', version: {deep: 1.0.0}}
                      c: {specifier: '1', version: 'not a version'}
                      d: {specifier: '1', version: '../x@1.0.0'}
                      e: {specifier: '1', version: 1.0.0}
                packages: {}
                snapshots: {}
                """,
            }
        );

        var app = Manifest(Read(tree), "package.json");

        app.Notes.Should().BeNull();
        app.Packages.Where(p => p.Version is not null).Select(p => p.Name).Should().Equal("e");
    }

    [Fact]
    public void TheOtherLockFilesComeFirstAndOnlyACoveringOneCounts()
    {
        const string One =
            "lockfileVersion: '9.0'\nimporters:\n  .:\n    dependencies:\n"
            + "      react: {specifier: ^18.0.0, version: 18.0.0}\npackages: {}\nsnapshots: {}\n";
        const string App = """{ "name": "app", "dependencies": { "react": "^18.0.0" } }""";
        using var tree = new ReaderTree(
            new()
            {
                ["npm/package.json"] = App,
                ["npm/package-lock.json"] = """
                { "lockfileVersion": 3, "packages": { "node_modules/react": { "version": "18.1.0" } } }
                """,
                ["npm/pnpm-lock.yaml"] = One,
                ["yarn/package.json"] = App,
                ["yarn/yarn.lock"] = "# yarn lockfile v1\nreact@^18.0.0:\n  version \"18.2.0\"\n",
                ["yarn/pnpm-lock.yaml"] = One,
                // a lock file of another project above does not cover it
                ["package.json"] = App,
                ["pnpm-lock.yaml"] = One,
                ["apart/package.json"] = App,
            }
        );

        var inventory = Read(tree);

        Package(Manifest(inventory, "npm/package.json"), "react").Version.Should().Be("18.1.0");
        Package(Manifest(inventory, "yarn/package.json"), "react").Version.Should().Be("18.2.0");
        Package(Manifest(inventory, "package.json"), "react").Version.Should().Be("18.0.0");
        Manifest(inventory, "apart/package.json").Lock.Should().BeNull();
    }

    [Fact]
    public void ALockFileOverTheLimitIsNotRead()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["package.json"] = """{ "name": "app", "dependencies": { "react": "^18.2.0" } }""",
                ["pnpm-lock.yaml"] = "lockfileVersion: '9.0'\n",
            }
        );
        using (var file = File.OpenWrite(Path.Combine(tree.Root, "pnpm-lock.yaml")))
        {
            file.SetLength((64L * 1024 * 1024) + 1);
        }

        var app = Manifest(Read(tree), "package.json");

        app.Notes.Should().ContainSingle().Which.Should().Contain("exceeds the 64 MiB lock file limit");
    }

    [Fact]
    public void ALargePnpmLockIsReadWhole()
    {
        const int Direct = 3000;
        var manifest = new StringBuilder("{ \"name\": \"big\", \"dependencies\": {\n");
        var text = new StringBuilder("lockfileVersion: '9.0'\nimporters:\n  .:\n    dependencies:\n");
        for (var index = 0; index < Direct; index++)
        {
            manifest.Append(CultureInfo.InvariantCulture, $"\"pkg{index}\": \"^1.0.0\",\n");
            text.Append(
                CultureInfo.InvariantCulture,
                $"      pkg{index}:\n        specifier: ^1.0.0\n        version: 1.{index % 7}.0(react@18.3.1)\n"
            );
        }

        manifest.Append("\"last\": \"1.0.0\" } }");
        var packages = new StringBuilder("packages:\n");
        var snapshots = new StringBuilder("snapshots:\n");
        for (var index = 0; index < 30_000; index++)
        {
            packages.Append(
                CultureInfo.InvariantCulture,
                $"  dep{index}@1.0.0:\n    resolution: {{integrity: sha512-{new string('A', 86)}==}}\n"
            );
            snapshots.Append(CultureInfo.InvariantCulture, $"  dep{index}@1.0.0:\n    dependencies:\n      a: 1.0.0\n");
        }

        var lockText = text.Append(packages).Append(snapshots).ToString();
        lockText.Length.Should().BeGreaterThan(5_000_000);
        using var tree = new ReaderTree(
            new() { ["package.json"] = manifest.ToString(), ["pnpm-lock.yaml"] = lockText }
        );

        // the time is shown, not asserted: tests run beside each other on a busy machine
        var watch = Stopwatch.StartNew();
        var inventory = Read(tree);
        watch.Stop();

        Manifest(inventory, "package.json").Packages.Count(p => p.Version is not null).Should().Be(Direct);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"package inventory of a {lockText.Length}-byte pnpm-lock.yaml: {watch.ElapsedMilliseconds} ms"
        );
    }
}
