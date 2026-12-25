using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class DartStructureTests
{
    private const string Main = "import 'package:flutter/material.dart';\nvoid main() => runApp(const App());\n";

    private const string AppPubspec = """
        name: shop
        publish_to: none
        environment:
          sdk: ^3.11.0
        dependencies:
          flutter:
            sdk: flutter
          dio: ^5.4.3+1
          cupertino_icons: ^1.0.8
        dev_dependencies:
          flutter_test:
            sdk: flutter
          build_runner:
        """;

    private static (ProjectArchitecture Architecture, Dictionary<string, LayeredUnit> Units) Read(
        Dictionary<string, string> files
    )
    {
        using var tree = new ReaderTree(files);
        var repository = tree.Repository();
        var build = new BuildReader(repository, new(repository)).Read();
        build.Should().NotBeNull();
        var architecture = ArchitectureAnalyzer.Analyze(build);
        architecture.Language.Should().Be("dart");
        repository.Notes.Should().BeEmpty();
        return (architecture, architecture.Projects.ToDictionary(unit => unit.Path, StringComparer.Ordinal));
    }

    private static string[] Titles(ProjectArchitecture architecture, string kind) =>
        architecture.Findings.Where(finding => finding.Kind == kind).Select(finding => finding.Title).ToArray();

    // layer-first: data, navigator, sections/<name>/bloc, utils and widgets below lib
    private static Dictionary<string, string> LayerFirst() =>
        new()
        {
            ["pubspec.yaml"] = AppPubspec,
            ["lib/main.dart"] = "import 'package:shop/navigator/router.dart';\nimport 'widgets/button.dart';\n" + Main,
            ["lib/data/model/order.dart"] = "part 'order.g.dart';\nclass Order {}\n",
            ["lib/data/model/order.g.dart"] =
                "part of 'order.dart';\nimport 'package:shop/widgets/button.dart';\nimport 'package:hidden/hidden.dart';\n",
            ["lib/data/network/api.dart"] =
                "import 'package:dio/dio.dart';\nimport 'package:shop/utils/config.dart';\nimport '../model/order.dart';\n",
            ["lib/navigator/router.dart"] =
                "import 'package:shop/sections/cart/cart_screen.dart';\nimport 'package:shop/sections/settings/settings_screen.dart';\n",
            ["lib/sections/cart/bloc/cart_cubit.dart"] =
                "import 'package:shop/data/model/order.dart';\npart 'cart_state.dart';\n",
            ["lib/sections/cart/bloc/cart_state.dart"] = "part of 'cart_cubit.dart';\n",
            ["lib/sections/cart/cart_screen.dart"] =
                "import '../../widgets/button.dart';\nimport 'bloc/cart_cubit.dart';\n",
            ["lib/sections/settings/settings_screen.dart"] = "import 'package:shop/widgets/button.dart';\n",
            ["lib/utils/config.dart"] = "const url = '';\n",
            ["lib/widgets/button.dart"] = "import 'package:shop/utils/config.dart';\n",
            ["android/app/build/intermediates/x.dart"] = "import 'package:shop/data/model/order.dart';\n",
            ["test/cart_test.dart"] =
                "import 'package:flutter_test/flutter_test.dart';\nimport 'package:shop/sections/cart/cart_screen.dart';\n",
        };

    [Fact]
    public void AnAppShowsItsFoldersAndEachSectionWithReferencesFromPackageAndRelativeImports()
    {
        var (architecture, units) = Read(LayerFirst());

        architecture.Noun.Should().Be("folder");
        units
            .Keys.Should()
            .Equal(
                "lib",
                "lib/data",
                "lib/navigator",
                "lib/sections/cart",
                "lib/sections/settings",
                "lib/utils",
                "lib/widgets",
                "test"
            );
        units["lib"].Kind.Should().Be("entry");
        units["lib"].References.Should().Equal("lib/navigator", "lib/widgets");
        units["lib/sections/cart"].Name.Should().Be("sections/cart");
        units["lib/sections/cart"].References.Should().Equal("lib/data", "lib/widgets");
        units["lib/sections/cart"]
            .ReferenceLocations!["lib/widgets"]
            .Should()
            .Be("lib/sections/cart/cart_screen.dart:1");
        units["test"].Kind.Should().Be("test");
        units["test"].References.Should().Equal("lib/sections/cart");
        // the generated part's imports are its generator's
        units["lib/data"].References.Should().Equal("lib/utils");
        units["lib/data"].Packages.Should().Equal(new BuildPackage("dio", "^5.4.3+1"));
        // a dependency no file imports is the app's; the SDK's own packages and dev tools are not listed
        units["lib"].Packages.Should().Equal(new BuildPackage("cupertino_icons", "^1.0.8"));
        architecture.Findings.Should().BeEmpty();
    }

    [Fact]
    public void FoldersOfAFlutterAppGetTheirRolesAndOrdinaryUseIsNoFinding()
    {
        var files = LayerFirst();
        // screens navigate by the router that shows them, widgets use the theme and a cubit
        files["lib/sections/cart/cart_screen.dart"] += "import '../../navigator/router.dart';\n";
        files["lib/view_models/cart_view_model.dart"] = "import '../data/network/api.dart';\n";
        files["lib/widgets/button.dart"] +=
            "import '../view_models/cart_view_model.dart';\nimport '../navigator/router.dart';\n";
        files["lib/presentation/home.dart"] = "import '../sections/cart/cart_screen.dart';\n";
        files["lib/sections/settings/settings_screen.dart"] += "import '../../presentation/home.dart';\n";
        var (architecture, units) = Read(files);

        units
            .ToDictionary(pair => pair.Value.Name, pair => pair.Value.Role)
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>
                {
                    ["lib"] = null,
                    ["data"] = "data",
                    ["navigator"] = "app",
                    ["sections/cart"] = "feature",
                    ["sections/settings"] = "feature",
                    ["presentation"] = "page",
                    ["utils"] = "base",
                    ["view_models"] = "state",
                    ["widgets"] = "ui",
                    ["test"] = "test",
                }
            );
        Titles(architecture, "layering").Should().BeEmpty();
        Titles(architecture, "cycle")
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("5 folders depend on each other");
    }

    [Fact]
    public void ReferencesUpTheLayersToTestsAndUnusedFoldersAreFound()
    {
        var files = LayerFirst();
        files["lib/data/network/api.dart"] += "import 'package:shop/widgets/button.dart';\n";
        files["lib/widgets/button.dart"] += "import 'package:shop/sections/settings/settings_screen.dart';\n";
        files["lib/utils/config.dart"] = "import '../../test/fakes.dart';\n";
        files["test/fakes.dart"] = "class Fake {}\n";
        files["lib/sections/old/old_screen.dart"] = "class OldScreen {}\n";
        var (architecture, _) = Read(files);

        Titles(architecture, "layering")
            .Should()
            .BeEquivalentTo(
                "data (data) references widgets (ui)",
                "widgets (ui) references sections/settings (feature)"
            );
        Titles(architecture, "test-reference").Should().Equal("utils references the test folder test");
        Titles(architecture, "unused").Should().Equal("sections/old is not used");
        architecture.Findings.Should().OnlyContain(finding => finding.Source.Tool == "internal/dartarch");
    }

    [Fact]
    public void AFeatureFirstAppTakesItsShellApartSoRouterAndThemeAreNoCircle()
    {
        var (architecture, units) = Read(
            new()
            {
                ["pubspec.yaml"] = AppPubspec,
                ["lib/main.dart"] = "import 'package:shop/app/app.dart';\nimport 'core/di/injection.dart';\n" + Main,
                ["lib/app/app.dart"] = "import 'router/app_router.dart';\nimport 'theme/app_theme.dart';\n",
                ["lib/app/router/app_router.dart"] =
                    "import 'package:shop/features/home/presentation/pages/home_page.dart';\n",
                ["lib/app/theme/app_theme.dart"] = "class AppTheme {}\n",
                ["lib/core/di/injection.dart"] = "import 'injection.config.dart';\n",
                ["lib/core/di/injection.config.dart"] =
                    "import 'package:shop/features/home/data/home_repository.dart';\n",
                ["lib/features/home/data/home_repository.dart"] = "class HomeRepository {}\n",
                ["lib/features/home/presentation/pages/home_page.dart"] =
                    "import 'package:shop/app/theme/app_theme.dart';\n",
                ["lib/app/modules/profile/profile_page.dart"] = "class ProfilePage {}\n",
            }
        );

        units
            .Values.Select(unit => (unit.Name, unit.Role))
            .Should()
            .Equal(
                ("lib", null),
                ("app", "app"),
                ("app/modules/profile", "feature"),
                ("app/router", "app"),
                ("app/theme", "base"),
                ("core", "base"),
                ("features/home", "feature")
            );
        units["lib/core"].References.Should().BeEmpty();
        architecture.Findings.Select(finding => finding.Title).Should().Equal("app/modules/profile is not used");
    }

    [Fact]
    public void EveryKindOfDirectiveIsReadOnlyBeforeTheFirstDeclaration()
    {
        var files = LayerFirst();
        files["lib/platform/platform.dart"] = """
            #!/usr/bin/env dart
            // import 'package:shop/data/model/order.dart';
            /* outer /* import '../data/model/order.dart'; */ import '../data/model/order.dart'; */
            @JS('x);')
            library shop.platform;

            import 'dart:io'
                show File;
            import 'stub.dart'
                if (dart.library.io == 'true') '../utils/config.dart'
                if (dart.library.js_interop) "package:shop/widgets/button.dart"
                as platform hide Button, File;
            import 'package:shop/generated/l10n.dart';
            import '../../../outside.dart';
            @Deprecated('use another') export '../sections/cart/cart_screen.dart' show CartScreen;

            const text = '''
            import 'package:shop/navigator/router.dart';
            ''';
            """;
        files["lib/platform/stub.dart"] = "final export = 1;\n";
        var (_, units) = Read(files);

        units["lib/platform"].References.Should().Equal("lib/sections/cart", "lib/utils", "lib/widgets");
        units["lib/platform"].ReferenceLocations!["lib/widgets"].Should().Be("lib/platform/platform.dart:9");
        units["lib/platform"].Packages.Should().BeEmpty();
    }

    [Fact]
    public void APartFileBelongsToTheUnitOfItsLibrary()
    {
        var files = LayerFirst();
        files["lib/sections/cart/cart_screen.dart"] += "part '../../parts/cart_view.dart';\n";
        // parts of parts, and imports in a part, as newer Dart versions allow them
        files["lib/parts/cart_view.dart"] =
            "part of '../sections/cart/cart_screen.dart';\nimport 'package:shop/navigator/router.dart';\npart 'cart_row.dart';\n";
        files["lib/parts/cart_row.dart"] = "part of 'cart_view.dart';\n";
        files["lib/loose/detail.dart"] = "part of 'package:shop/utils/config.dart';\n";
        files["lib/loose/named.dart"] = "part of shop.config;\n";
        var (_, units) = Read(files);

        units.Keys.Should().NotContain("lib/parts").And.Contain("lib/loose");
        units["lib/sections/cart"].References.Should().Equal("lib/data", "lib/navigator", "lib/widgets");
    }

    private static Dictionary<string, string> Packages(string root) =>
        new()
        {
            ["pubspec.yaml"] = root,
            ["apps/shop/pubspec.yaml"] = """
                name: shop
                resolution: workspace
                dependencies:
                  flutter: {sdk: flutter}
                  api_client:
                    path: ../../packages/api_client
                  dio: ^5.0.0
                dev_dependencies:
                  test_support: any
                  team_lints: any
                """,
            ["apps/shop/lib/main.dart"] = "import 'package:shared_ui/shared_ui.dart';\n" + Main,
            ["apps/shop/lib/sections/home/home.dart"] = "import 'package:api_client/api_client.dart';\n",
            ["apps/shop/test/home_test.dart"] = "import 'package:test_support/test_support.dart';\n",
            ["packages/shared_ui/pubspec.yaml"] = "name: shared_ui\nversion: 1.2.0\n",
            ["packages/shared_ui/lib/shared_ui.dart"] = "export 'src/button.dart';\n",
            ["packages/shared_ui/lib/src/button.dart"] = "class Button {}\n",
            ["packages/api_client/pubspec.yaml"] =
                "name: api_client\ndependencies:\n  shared_ui: ^1.0.0\ndev_dependencies:\n  test_support:\n",
            ["packages/api_client/lib/api_client.dart"] = "class ApiClient {}\n",
            ["packages/api_client/example/pubspec.yaml"] = "name: example\n",
            ["packages/api_client/example/lib/main.dart"] = Main,
            ["packages/test_support/pubspec.yaml"] = "name: test_support\ndependencies:\n  api_client: any\n",
            ["packages/test_support/lib/test_support.dart"] = "import 'package:api_client/api_client.dart';\n",
            ["packages/team_lints/pubspec.yaml"] = "name: team_lints\n",
            ["packages/team_lints/lib/analysis_options.yaml"] = "rules:\n",
            ["other/stray/pubspec.yaml"] = "name: stray\n",
            ["other/stray/lib/stray.dart"] = "class Stray {}\n",
        };

    [Theory]
    [InlineData(
        "  - apps/shop\n  - packages/shared_ui\n  - packages/api_client\n  - packages/test_support\n  - packages/team_lints\n"
    )]
    [InlineData("  - apps/*\n  - ./packages/*\n")]
    public void APubWorkspaceShowsItsPackagesWithTheirDependencies(string members)
    {
        var (architecture, units) = Read(Packages("name: _\npublish_to: none\nworkspace:\n" + members));

        architecture.Noun.Should().Be("package");
        units
            .Values.Select(unit => (unit.Path, unit.Name, unit.Kind, unit.Role))
            .Should()
            .Equal(
                ("apps/shop/pubspec.yaml", "shop", "entry", null),
                ("packages/api_client/pubspec.yaml", "api_client", "library", "data"),
                ("packages/shared_ui/pubspec.yaml", "shared_ui", "library", "ui"),
                ("packages/team_lints/pubspec.yaml", "team_lints", "library", null),
                ("packages/test_support/pubspec.yaml", "test_support", "test", "test")
            );
        var shop = units["apps/shop/pubspec.yaml"];
        // from an import, and from a dependency
        shop.References.Should().Equal("packages/api_client/pubspec.yaml", "packages/shared_ui/pubspec.yaml");
        shop.ReferenceLocations!["packages/shared_ui/pubspec.yaml"].Should().Be("apps/shop/lib/main.dart:1");
        units["packages/api_client/pubspec.yaml"]
            .ReferenceLocations!["packages/shared_ui/pubspec.yaml"]
            .Should()
            .Be("packages/api_client/pubspec.yaml:3");
        // a dev dependency is no use by production code: no circle with the test helpers, no unused lint rules
        shop.BuildOrder.Should().Equal("packages/test_support/pubspec.yaml", "packages/team_lints/pubspec.yaml");
        shop.Package.Should().BeNull("an app is no package of others");
        shop.Packages.Should().Equal(new BuildPackage("dio", "^5.0.0"));
        (units["packages/shared_ui/pubspec.yaml"].Package, units["packages/shared_ui/pubspec.yaml"].Version)
            .Should()
            .Be(("shared_ui", "1.2.0"));
        architecture
            .Findings.Select(finding => finding.Title)
            .Should()
            .Equal("api_client (data) references shared_ui (ui)");
    }

    [Fact]
    public void PackagesWithoutAWorkspaceAreTheUnitsBelowARootWithoutCode()
    {
        var (architecture, units) = Read(Packages("name: melos_root\ndev_dependencies:\n  melos: ^6.0.0\n"));

        architecture.Noun.Should().Be("package");
        units
            .Values.Select(unit => unit.Name)
            .Should()
            .Equal("shop", "stray", "api_client", "shared_ui", "team_lints", "test_support");
    }

    [Fact]
    public void AnAppAtTheRootKeepsItsFoldersBesideItsLocalPackages()
    {
        var files = LayerFirst();
        files["pubspec.yaml"] = AppPubspec.Replace(
            "  dio:",
            "  storage_kit: {path: packages/storage_kit}\n  dio:",
            StringComparison.Ordinal
        );
        files["packages/storage_kit/pubspec.yaml"] = "name: storage_kit\n";
        files["packages/storage_kit/lib/storage_kit.dart"] = "class Storage {}\n";
        files["packages/storage_kit/lib/src/file.dart"] = "class FileStorage {}\n";
        files["lib/data/network/api.dart"] += "import 'package:storage_kit/storage_kit.dart';\n";
        var (architecture, units) = Read(files);

        architecture.Noun.Should().Be("folder");
        units["packages/storage_kit/pubspec.yaml"].ReferencedBy.Should().Equal("lib/data");
        units["lib"].References.Should().NotContain("packages/storage_kit/pubspec.yaml");
        units["lib/data"].Packages.Select(package => package.Name).Should().Equal("dio");
        architecture.Findings.Should().BeEmpty();
    }

    [Fact]
    public void ASharedPackagePublishesItsPublicFoldersAndItsSourcesAreTakenApart()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["mobile/pubspec.yaml"] = "name: shared_ui\nversion: 2.0.0\n",
                ["mobile/lib/shared_ui.dart"] = "export 'src/widgets/button.dart';\n",
                ["mobile/lib/src/widgets/button.dart"] = "import '../theme/colors.dart';\n",
                ["mobile/lib/src/theme/colors.dart"] = "const red = 1;\n",
                ["mobile/lib/icons/icons.dart"] = "const plus = 1;\n",
                ["mobile/bin/generate.dart"] = "import 'package:shared_ui/icons/icons.dart';\nvoid main() {}\n",
            }
        );
        var repository = tree.Repository();
        var build = new BuildReader(repository, new(repository)).Read()!;

        build
            .Projects.Select(unit => (unit.Path, unit.Kind, unit.Package))
            .Should()
            .Equal(
                ("mobile/bin", "entry", null),
                ("mobile/lib", "library", "shared_ui"),
                ("mobile/lib/icons", "library", "shared_ui"),
                ("mobile/lib/src/theme", "library", null),
                ("mobile/lib/src/widgets", "library", null)
            );
        ArchitectureAnalyzer
            .Analyze(build, _ => false)
            .Findings.Select(finding => (finding.Kind, finding.Level, finding.Project))
            .Should()
            .Equal(("unused", "info", "mobile/lib"));
        ArchitectureAnalyzer.Analyze(build, _ => true).Findings.Should().BeEmpty();
    }

    [Fact]
    public void TheReaderWithTheMostCodeIsChosenAndGeneratedDartDoesNotCount()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["Api.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
                ["A.cs"] = "class A {}",
                ["B.cs"] = "class B {}",
                ["mobile/pubspec.yaml"] = AppPubspec,
                ["mobile/lib/main.dart"] = Main,
                ["mobile/lib/a.g.dart"] = "",
                ["mobile/lib/b.freezed.dart"] = "",
            }
        );
        var repository = tree.Repository();
        new BuildReader(repository, new(repository)).Read()!.Language.Should().Be("dotnet");
        new EcosystemReader(repository).FlutterApp().Should().BeFalse("the repository is the back end's");
    }

    [Fact]
    public void APubspecKeepsWhatIsReadableAndNamesWhereADependencyComesFrom()
    {
        var pubspec = Pubspec.Parse(
            """
            name: "shop"   # the app
            version: 1.0.0+3
            unknown: {deep: [[1, 2], {a: b}]}
            workspace: [packages/a, "packages/b"]
            dependencies:
              flutter: {sdk: flutter}
              any_version:
              ranged: ">=1.0.0 <2.0.0"
              shared_ui:
                git:
                  url: ssh://git@git.example.invalid/mobile/packages.git
                  path: packages/shared_ui
              hosted_one: {hosted: https://pub.example.invalid, version: ^3.0.0}
            dev_dependencies:
              local: {path: ../local}
            """
        );

        (pubspec.Name, pubspec.Version).Should().Be(("shop", "1.0.0+3"));
        pubspec.Workspace.Should().Equal("packages/a", "packages/b");
        pubspec
            .Dependencies.Should()
            .Equal(
                new PubDependency("flutter", "", "sdk", false, 6),
                new PubDependency("any_version", "", "hosted", false, 7),
                new PubDependency("ranged", ">=1.0.0 <2.0.0", "hosted", false, 8),
                new PubDependency("shared_ui", "", "git", false, 9),
                new PubDependency("hosted_one", "^3.0.0", "hosted", false, 13) { Url = "https://pub.example.invalid" },
                new PubDependency("local", "", "path", true, 15)
            );
        Pubspec.Parse("name: a\ndependencies:\n  b: ^1.0.0\n  c: [").Name.Should().Be("a");
        Pubspec.Parse("").Name.Should().BeEmpty();
        Pubspec.Parse("- a\n").Name.Should().BeEmpty();
        Pubspec.Parse("name: {{template}}\n").Name.Should().BeEmpty();
    }

    [Fact]
    public void DartTypesAreReadWithTheirBases()
    {
        using var tree = new ReaderTree(
            new()
            {
                ["lib/types.dart"] = """
                /// class Commented extends Base {}
                class Plain {}
                abstract interface class Repo<T extends Model<int>> implements Closeable, ui.Drawable<T> {
                final class LongHeader<T> // extends Nothing
                    extends Base<Map<String, T>>
                    with
                        Logging,
                        Caching<T>
                    implements Comparable<LongHeader<T>> {
                }
                class Applied = Base with Logging;
                sealed class _Hidden extends Base {}
                mixin class Both {}
                base mixin Logging on Base, Other implements Sink {}
                enum Color with Named implements Coded { red, green }
                extension NullableText on String? {}
                extension on int {}
                extension type const UserId(int value) implements int {}
                typedef Callback<T> = void Function(T value);
                typedef int Compare(String left, String right);
                void run() {}
                """,
                ["lib/types.g.dart"] = "class Generated {}\n",
                ["lib/types_test.dart"] = "class Tested {}\n",
                ["example/lib/main.dart"] = "class Example {}\n",
            }
        );

        DeclarationReader
            .Read(tree.Repository())
            .Select(d => $"{d.Line} {d.Kind} {d.Name} [{string.Join(',', d.Bases ?? [])}]")
            .Should()
            .Equal(
                "2 class Plain []",
                "3 class Repo [Closeable,Drawable]",
                "4 class LongHeader [Base,Logging,Caching,Comparable]",
                "11 class Applied [Base,Logging]",
                "13 class Both []",
                "14 mixin Logging [Base,Other,Sink]",
                "15 enum Color [Named,Coded]",
                "16 extension NullableText [String]",
                "18 extension type UserId [int]",
                "19 typedef Callback []",
                "20 typedef Compare []"
            );
    }

    [Theory]
    [InlineData("lib/main.dart", true, "frontend")]
    [InlineData("lib/main_dev.dart", true, "frontend")]
    [InlineData("lib/main.dart", false, "service")] // plain Dart
    [InlineData("example/lib/main.dart", true, "service")] // a Flutter package's example
    public void AFlutterAppIsAFrontEndInTheSystemView(string main, bool flutter, string kind)
    {
        var pubspec = "name: shop\ndependencies:\n" + (flutter ? "  flutter: {sdk: flutter}\n" : "  shelf: any\n");
        using var tree = new ReaderTree(
            new()
            {
                ["pubspec.yaml"] = pubspec,
                ["example/pubspec.yaml"] = pubspec,
                ["lib/shop.dart"] = "class Shop {}\n",
                [main] = "Future<void> main() async {}\n",
            }
        );

        new SystemReader([new("m", "Member", "member", tree.Repository())])
            .Read()
            .Nodes.Single()
            .Kind.Should()
            .Be(kind);
    }
}
