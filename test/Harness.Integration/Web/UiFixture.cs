using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Web;

internal sealed class UiFixture : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task<string> _errors;
    public HttpClient Client { get; }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "HttpClient owns and disposes its handler."
    )]
    private UiFixture(Process process, Task<string> errors, string address)
    {
        _process = process;
        _errors = errors;
        Client = new(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(address),
            Timeout = TimeSpan.FromSeconds(65),
        };
    }

    internal static string CliPath
    {
        get
        {
#if DEBUG
            const string Configuration = "Debug";
#else
            const string Configuration = "Release";
#endif
            return Path.GetFullPath(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "../../../../../src/Harness.Cli/bin",
                    Configuration,
                    TestDirectory.TargetFramework,
                    "harness.dll"
                )
            );
        }
    }

    public static async Task<UiFixture> StartAsync(
        SyncFixture fixture,
        string? address = "127.0.0.1:0",
        IReadOnlyDictionary<string, string>? environment = null,
        string? uiBundle = null,
        string? nativeExecutable = null
    )
    {
        var start = new ProcessStartInfo(nativeExecutable ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = fixture.DirectoryRoot,
        };
        var cli = CliPath;
        if (uiBundle is not null)
        {
            var installed = Path.Combine(fixture.DirectoryRoot, "installed-ui-test");
            CopyTree(Path.GetDirectoryName(cli)!, installed, skipUi: true);
            CopyTree(uiBundle, Path.Combine(installed, "ui"), bundle: true);
            cli = Path.Combine(installed, Path.GetFileName(cli));
        }
        if (nativeExecutable is null)
        {
            start.ArgumentList.Add(cli);
        }
        start.ArgumentList.Add("ui");
        if (address is not null)
        {
            start.ArgumentList.Add("--addr");
            start.ArgumentList.Add(address);
        }
        start.ArgumentList.Add("--no-open");
        start.Environment["HARNESS_CONFIG_DIR"] = fixture.Global;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(fixture.DirectoryRoot, "absent.gitconfig");
        start.Environment["HOME"] = fixture.DirectoryRoot;
        start.Environment["USERPROFILE"] = fixture.DirectoryRoot;
        start.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(fixture.DirectoryRoot, "claude");
        start.Environment["CODEX_HOME"] = Path.Combine(fixture.DirectoryRoot, "codex");
        // NuGet package marks come from the package cache alone: tests never read a package source (TASK-0141)
        start.Environment["HARNESS_NUGET_OFFLINE"] = "1";
        // npm marks likewise come from the cache alone: tests never read an npm registry (TASK-0287)
        start.Environment["HARNESS_NPM_OFFLINE"] = "1";
        // and pub's: tests never read pub.dev (TASK-0314)
        start.Environment["HARNESS_PUB_OFFLINE"] = "1";
        // the agents' model catalog is only read: tests never probe a real claude or codex (TASK-0142)
        start.Environment["HARNESS_AGENT_MODELS_OFFLINE"] = "1";
        // GitHub's releases are never asked: GET /api/update answers the newest version unknown (TASK-0004)
        start.Environment["HARNESS_UPDATE_OFFLINE"] = "1";
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[key] = value;
        }
        var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            var line = await process
                .StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            line.Should()
                .StartWith(
                    "harness ui on ",
                    process.HasExited ? await errors : "the listener should announce its bound address"
                );
            return new(process, errors, line["harness ui on ".Length..].Split(' ')[0]);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            process.Dispose();
            throw;
        }
    }

    private static void CopyTree(string source, string destination, bool skipUi = false, bool bundle = false)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (skipUi && relative.StartsWith("ui" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (
                bundle
                && (
                    file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    || (!file.EndsWith(".br", StringComparison.OrdinalIgnoreCase) && File.Exists(file + ".br"))
                )
            )
            {
                continue;
            }
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>Stops harness ui; everything it printed since it announced its address.</summary>
    public async Task<string> StopAsync()
    {
        var output = _process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        _process.Kill(true);
        await _process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return await output + await _errors;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (!_process.HasExited)
        {
            _process.Kill(true);
            await _process.WaitForExitAsync(CancellationToken.None);
        }
        await _errors;
        _process.Dispose();
    }
}
