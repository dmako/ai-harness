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
        start.ArgumentList.Add(Binary("Harness.Cli", "harness.dll"));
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

    /// <summary>
    /// The same for harness-collect and harness-share (ARCH-0139): they print paths and what they were given, and
    /// have no JSON output. The console they get is their own, so this fails whatever the test run's console is.
    /// </summary>
    [Theory]
    [InlineData("Collect")]
    [InlineData("Share")]
    public async Task CompanionRedirectedOutputAndErrorAreUtf8(string project)
    {
        const string Text = "šipka → žluťoučký kůň 🎉";
        var root = Directory.CreateTempSubdirectory("harness-streams-").FullName;
        try
        {
            var release = Directory.CreateDirectory(Path.Combine(root, Text)).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(release, "harness-v1-linux-amd64.tar.gz"),
                "bytes",
                TestContext.Current.CancellationToken
            );
            var empty = Directory.CreateDirectory(Path.Combine(root, "empty " + Text)).FullName;

            // serves until stopped: read up to the end of its announcement
            (await AnnouncementAsync(project, root, "--dir", release, "--addr", "127.0.0.1:0"))
                .Should()
                .Contain(release);

            var unknown = await CompanionAsync(project, root, "--" + Text);
            unknown.Code.Should().Be(1, unknown.Error);
            unknown.Error.Should().Contain("unknown option: " + Text);

            // a path it cannot use: harness-share finds no release there, harness-collect finds a file
            var unusable = project is "Share" ? empty : Path.Combine(release, "harness-v1-linux-amd64.tar.gz");
            var failed = await CompanionAsync(project, root, "--dir", unusable);
            failed.Code.Should().Be(1, failed.Error);
            failed.Error.Should().StartWith("harness-").And.Contain(unusable);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static async Task<string> AnnouncementAsync(string project, string directory, params string[] args)
    {
        var token = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = StartCompanion(project, directory, args);
        try
        {
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            // the marker is ASCII, so it is found whatever encoding the rest has
            while (!Encoding.Latin1.GetString(bytes.ToArray()).Contains("Ctrl-C.", StringComparison.Ordinal))
            {
                var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token);
                read.Should()
                    .BePositive(
                        "it must announce itself: {0}",
                        read is 0 ? await process.StandardError.ReadToEndAsync(timeout.Token) : ""
                    );
                await bytes.WriteAsync(buffer.AsMemory(0, read), token);
            }

            bytes.Position = 0;
            return await ReadAsync(bytes, token);
        }
        finally
        {
            await StopAsync(process);
        }
    }

    private static async Task<(int Code, string Error)> CompanionAsync(
        string project,
        string directory,
        params string[] args
    )
    {
        var token = TestContext.Current.CancellationToken;
        using var process = StartCompanion(project, directory, args);
        try
        {
            var output = ReadAsync(process.StandardOutput.BaseStream, token);
            var error = ReadAsync(process.StandardError.BaseStream, token);
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(60), token);
            await output;
            return (process.ExitCode, await error);
        }
        finally
        {
            await StopAsync(process);
        }
    }

    [SuppressMessage(
        "Security",
        "S4036:Searching OS commands in PATH is security-sensitive",
        Justification = "Tests intentionally exercise installed dotnet without a command shell."
    )]
    private static Process StartCompanion(string project, string directory, string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(
            Binary("Harness." + project, project is "Share" ? "harness-share.dll" : "harness-collect.dll")
        );
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start " + project + ".");
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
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
        start.ArgumentList.Add(Binary("Harness.Cli", "harness.dll"));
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

    private static string Binary(string project, string assembly)
    {
#if DEBUG
        const string Configuration = "Debug";
#else
        const string Configuration = "Release";
#endif
        return Path.Combine(
            ProviderFixture.RepositoryRoot,
            "src",
            project,
            "bin",
            Configuration,
            TestDirectory.TargetFramework,
            assembly
        );
    }
}
