using System.Diagnostics;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Processes.Shared;
using Harness.Integration.Providers;
using Harness.Integration.Web;
using Xunit;

namespace Harness.Integration.Packaging;

[Collection("Provider processes")]
public sealed class AuxiliaryCliTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EmbeddedDocsAndRootCommandTreeExposeSupportedEntryPoints()
    {
        using var fixture = new CliFixture();
        var help = await RunAsync(fixture, "--help");
        help.Code.Should().Be(0);
        foreach (
            var name in new[]
            {
                "version",
                "init",
                "status",
                "doctor",
                "sync",
                "mcp",
                "ui",
                "install",
                "uninstall",
                "instructions",
                "hooks",
                "tasks",
                "proposals",
                "memory",
                "projects",
                "workspace",
                "scm",
                "docs",
                "providers",
                "completion",
                "telemetry",
                "report",
            }
        )
        {
            help.Output.Should().MatchRegex(@"(?m)^\s*(?:[\w-]+,\s*)*" + name + @"(?:\s|,|$)", name);
        }
        var list = await RunAsync(fixture, "docs");
        list.Code.Should().Be(0);
        list.Output.Should().Contain("Using harness:").And.Contain("Reference:").And.Contain("harness docs <section>");
        var guide = await RunAsync(fixture, "docs", "guide");
        guide.Code.Should().Be(0);
        guide.Output.Should().Contain("harness");
        var missing = await RunAsync(fixture, "docs", "no-such-doc-xyz");
        missing.Code.Should().Be(2);
        missing.Error.Should().Contain("no section");
    }

    [Fact]
    public async Task ProviderSessionCliListsSharedServersAndRefusesTheRemovedGraphifyPack()
    {
        using var fixture = new CliFixture();
        var directory = fixture.Config;
        var files = new SharedServerFiles(Path.Combine(directory, "shared-servers"));
        Directory.CreateDirectory(files.Directory);
        // its broker is this test process, alive while the CLI reads it
        var record = new SharedServerRecord
        {
            Key = "0123456789abcdef0123456789abcdef",
            Provider = "roslyn-backed-mcp",
            Root = fixture.Root,
            State = "ready",
            BrokerPid = Environment.ProcessId,
            ServerPid = Environment.ProcessId,
            StartedAt = DateTimeOffset.UtcNow,
            Clients = 2,
        };
        await File.WriteAllTextAsync(files.Record(record.Key), record.ToJson().ToJsonString(), Token);

        var list = await RunAsync(fixture, "providers", "--json");
        list.Code.Should().Be(0, list.Error);
        var answer = JsonNode.Parse(list.Output)!.AsObject();
        answer.Should().NotContainKey("sessions");
        answer["shared"]!.AsArray().Should().ContainSingle().Which!["id"]!.GetValue<string>().Should().Be(record.Key);
        (await RunAsync(fixture, "providers", "sessions"))
            .Output.Should()
            .Contain("01234567")
            .And.Contain("roslyn-backed-mcp (shared): ready, 2 sessions");
        var missing = await RunAsync(fixture, "providers", "sessions", "stop", "fedcba");
        missing.Code.Should().Be(1);
        missing.Error.Should().Contain("no shared server fedcba");
        (await RunAsync(fixture, "providers", "sessions", "start"))
            .Code.Should()
            .NotBe(0, "a shared server starts with its first session");

        File.Delete(files.Record(record.Key));
        (await RunAsync(fixture, "providers", "sessions")).Output.Should().Contain("No shared provider servers.");

        await File.WriteAllTextAsync(Path.Combine(directory, "config.toml"), "[providers.graphify-csharp]\n", Token);
        // a removed pack still in use fails only its own provider: the configuration loads and nothing is restarted
        var removed = await RunAsync(fixture, "providers", "sessions", "restart", "--project", fixture.Root);
        removed.Code.Should().Be(0, removed.Error);
        removed.Output.Should().Contain("Restarted 0 shared server(s)");
        await File.WriteAllTextAsync(
            Path.Combine(directory, "config.toml"),
            "[providers.graphify-csharp]\nenabled = false\n",
            Token
        );
        var off = await RunAsync(fixture, "providers", "sessions", "restart", "--project", fixture.Root);
        off.Code.Should().Be(0, off.Error);
        off.Output.Should().Contain("Restarted 0 shared server(s)");
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(
        CliFixture fixture,
        params string[] args
    )
    {
        using var process = new Process
        {
            StartInfo = new("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = fixture.Root,
            },
        };
        process.StartInfo.ArgumentList.Add(UiFixture.CliPath);
        foreach (var argument in args)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
        process.StartInfo.Environment["HARNESS_CONFIG_DIR"] = fixture.Config;
        process.StartInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var error = process.StandardError.ReadToEndAsync(Token);
        try
        {
            await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(45), Token);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>A repository folder and a configuration folder of their own, removed afterwards.</summary>
    private sealed class CliFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "harness-cli-" + Guid.NewGuid().ToString("N")
        );

        public CliFixture()
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Config);
        }

        public string Root => Path.Combine(_directory, "repository");
        public string Config => Path.Combine(_directory, "config");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
                // a process may still hold a file; the temp folder is cleaned later
            }
        }
    }
}
