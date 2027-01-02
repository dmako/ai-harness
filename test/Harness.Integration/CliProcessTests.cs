using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Integration.Providers;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration;

public sealed class CliProcessTests
{
    [Fact]
    public async Task ExecutableVersionIsMachineReadableOutsideTheRepository()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(Binary());
        start.ArgumentList.Add("version");
        start.ArgumentList.Add("--json");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start CLI.");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process
                .WaitForExitAsync(TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            process.ExitCode.Should().Be(0);
            (await stderr).Should().BeEmpty();
            using var json = JsonDocument.Parse(await stdout);
            json.RootElement.GetProperty("runtime").GetString().Should().StartWith(".NET ");
            json.RootElement.GetProperty("commit").ValueKind.Should().Be(JsonValueKind.String);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// On Windows the started harness has a console of its own with the system's code page (852, 437), which has no
    /// arrow or emoji: what it writes to a pipe must not depend on that (ARCH-0137).
    /// </summary>
    [Fact]
    public async Task RedirectedOutputAndInputAreUtf8()
    {
        const string Text = "šipka → žluťoučký kůň 🎉";
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "backlog.yaml",
            $$"""
            version: 1
            blueprints: [{id: M1, title: phase}]
            tasks: [{id: T-1, title: "{{Text}}", blueprint: M1, acceptance: ["{{Text}}"]}]
            """
        );
        var file = Path.Combine(fixture.Root, "backlog.yaml");
        var imported = await RunAsync(fixture, "", "tasks", "import", file, "--project", fixture.Root);
        imported.Code.Should().Be(0, imported.Error);

        var json = await RunAsync(fixture, "", "tasks", "list", "--json", "--project", fixture.Root);
        json.Code.Should().Be(0, json.Error);
        using var tasks = JsonDocument.Parse(json.Output);
        tasks.RootElement.GetProperty("tasks")[0].GetProperty("title").GetString().Should().Be(Text);

        (await RunAsync(fixture, "", "tasks", "list", "--project", fixture.Root)).Output.Should().Contain(Text);
        (await RunAsync(fixture, "", "→ůň", "--project", fixture.Root)).Error.Should().Contain("→ůň");

        // reads standard input as text, and shows the token's last four characters
        string[] add = ["scm", "add", "work", "--type", "gitlab", "--url", "https://127.0.0.1:1", "--token-stdin"];
        (await RunAsync(fixture, "abcdefghů→šž\n", add)).Output.Should().Contain("****ů→šž");
    }

    /// <summary>Runs the built harness with every stream a pipe; what it wrote must be strict UTF-8 without a BOM.</summary>
    [SuppressMessage(
        "Security",
        "S4036:Searching OS commands in PATH is security-sensitive",
        Justification = "Tests intentionally exercise installed dotnet without a command shell."
    )]
    private static async Task<(int Code, string Output, string Error)> RunAsync(
        SyncFixture fixture,
        string input,
        params string[] args
    )
    {
        var token = TestContext.Current.CancellationToken;
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = fixture.DirectoryRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["HARNESS_CONFIG_DIR"] = fixture.Global;
        start.ArgumentList.Add(Binary());
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start CLI.");
        try
        {
            // the bytes themselves: the process's own readers would replace invalid ones and drop a BOM
            var output = ReadAsync(process.StandardOutput.BaseStream, token);
            var error = ReadAsync(process.StandardError.BaseStream, token);
            await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> ReadAsync(Stream stream, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, token);
        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray());
        text.Should().NotStartWith("\uFEFF");
        return text;
    }

    private static string Binary()
    {
#if DEBUG
        const string Configuration = "Debug";
#else
        const string Configuration = "Release";
#endif
        return Path.Combine(
            ProviderFixture.RepositoryRoot,
            "src",
            "Harness.Cli",
            "bin",
            Configuration,
            TestDirectory.TargetFramework,
            "harness.dll"
        );
    }
}
