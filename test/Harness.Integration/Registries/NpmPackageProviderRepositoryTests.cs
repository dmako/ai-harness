using System.Diagnostics;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>
/// The built-in npm provider in a git repository (TASK-0289): info without a version describes the version the
/// repository's lock file installs, else the newest its declared range allows, read with the npm configuration of
/// the package folder that uses it; and the project session names the ecosystem whose manifests reference a package,
/// which package_api's info then asks alone. Registries are a fake handler.
/// </summary>
public sealed class NpmPackageProviderRepositoryTests : IDisposable
{
    private const string Registry = "https://registry.test/";
    private const string Client = "https://client.test/";

    private readonly string _root = Directory.CreateTempSubdirectory("harness-npm-repo-").FullName;
    private readonly FakeRegistry _registry = new();
    private readonly HttpClient _http;

    public NpmPackageProviderRepositoryTests()
    {
        _http = new(_registry, false);
        Write(".npmrc", $"registry={Registry}\n");
        Write(
            "src/Web/Web.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Serilog" Version="4.0.0" /></ItemGroup></Project>"""
        );
        Write("src/Web/ClientApp/.npmrc", $"registry={Client}\n");
        Write(
            "src/Web/ClientApp/package.json",
            """{"name":"client","dependencies":{"left-pad":"^1.0.0","right-pad":"~2.0.0"}}"""
        );
        Write(
            "src/Web/ClientApp/package-lock.json",
            """
            {"name":"client","lockfileVersion":3,"packages":{
              "":{"name":"client","dependencies":{"left-pad":"^1.0.0"}},
              "node_modules/left-pad":{"version":"1.1.0"}
            }}
            """
        );
        Git("init", "-q");
    }

    public void Dispose()
    {
        _http.Dispose();
        _registry.Dispose();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0, process.StandardError.ReadToEnd());
    }

    private NpmPackageProvider Provider() =>
        new(
            PackageTools.NpmProviderName,
            _root,
            new(
                Path.Combine(_root, ".harness-global", "config.toml"),
                Http: _http,
                UserFile: "",
                GlobalFile: "",
                Environment: new Dictionary<string, string>()
            )
        );

    private static string Packument(string name, params string[] versions) =>
        "{\"name\":\""
        + name
        + "\",\"dist-tags\":{\"latest\":\""
        + versions[^1]
        + "\"},\"versions\":{"
        + string.Join(",", versions.Select(version => "\"" + version + "\":{\"version\":\"" + version + "\"}"))
        + "}}";

    [Fact]
    public async Task InfoWithoutAVersionDescribesTheVersionTheRepositoryUsesFromThePackageFoldersRegistry()
    {
        _registry.Answer(Client + "left-pad", Packument("left-pad", "1.0.0", "1.1.0", "1.3.0", "2.0.0"));
        _registry.Answer(Client + "left-pad/1.1.0", """{"name":"left-pad","version":"1.1.0","license":"MIT"}""");
        _registry.Answer(Client + "right-pad", Packument("right-pad", "2.0.0", "2.0.4", "2.1.0"));
        _registry.Answer(Client + "right-pad/2.0.4", """{"name":"right-pad","version":"2.0.4"}""");
        _registry.Answer(Client + "-/npm/v1/security/advisories/bulk", "{}");

        var locked = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "left-pad"), Token);
        var ranged = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "right-pad"), Token);

        locked.Error.Should().BeNull();
        locked
            .Text.Should()
            .StartWith($"left-pad 1.1.0 (registry: {Client} (registry); newer: 2.0.0)\n")
            .And.Contain("Version: the one src/Web/ClientApp/package.json uses (src/Web/ClientApp/package-lock.json)");
        ranged
            .Text.Should()
            .StartWith("right-pad 2.0.4 ")
            .And.Contain(
                "Version: the newest matching ~2.0.0 of src/Web/ClientApp/package.json (no lock file says which)"
            );
        _registry.Requests.Should().NotContain(url => url.StartsWith(Registry, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSessionNamesTheEcosystemWhoseManifestsReferenceAPackage()
    {
        var global = Path.Combine(_root, ".harness-global", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(global)!);
        var lifecycle = new ProjectLifecycle(global);
        var location = await lifecycle.LocateAsync(_root, allowNonGit: true, Token);
        await using var session = new HarnessStateSession(
            location,
            lifecycle.Registry,
            new("test", "", "test", "test"),
            global
        );

        (await session.ReadPackageEcosystemsAsync("left-pad", Token)).Should().Equal("npm");
        (await session.ReadPackageEcosystemsAsync("serilog", Token)).Should().Equal("nuget");
        (await session.ReadPackageEcosystemsAsync("react", Token)).Should().BeEmpty();
    }

    /// <summary>Answers bodies by URL (404 otherwise); records every requested URL.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public void Answer(string url, string body) => _answers[url] = body;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.OriginalString;
            lock (Requests)
            {
                Requests.Add(url);
            }

            return Task.FromResult(
                _answers.TryGetValue(url, out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
            );
        }
    }
}
