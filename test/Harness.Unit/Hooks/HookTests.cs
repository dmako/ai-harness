using System.CommandLine;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Cli;
using Harness.Cli.Hooks;
using Harness.Cli.Setup;
using Harness.Core.Hooks;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Completion;
using Harness.Infrastructure.Hooks;
using Harness.Unit.Clients;
using Xunit;

namespace Harness.Unit.Hooks;

public sealed class HookTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"cwd":42}""")]
    [InlineData("""{"session_id":{}}""")]
    public void MalformedPayloadsAreRejected(string payload)
    {
        var act = () => HookPayload.Parse(Encoding.UTF8.GetBytes(payload));
        act.Should().Throw<Exception>();
    }

    [Fact]
    public void PayloadIsBoundedAndRequiresUtf8()
    {
        var oversized = () => HookPayload.Parse(new byte[HookPayload.MaximumBytes + 1]);
        oversized.Should().Throw<InvalidDataException>();
        var malformed = () =>
            HookPayload.Parse(new byte[] { (byte)'{', (byte)'"', 0xFF, (byte)'"', (byte)':', (byte)'1', (byte)'}' });
        malformed.Should().Throw<Exception>();
    }

    private static HookCall Call(string tool, string input) =>
        HookPayload.Parse(
            Encoding.UTF8.GetBytes(
                $$"""{"session_id":"s","cwd":"/repo","tool_name":"{{tool}}","tool_input":{{input}}}"""
            )
        );

    [Theory]
    [InlineData("Read", """{"file_path":"a.cs","path":"b"}""", "read", "a.cs")]
    [InlineData("NotebookEdit", """{"file_path":"","notebook_path":"n.ipynb"}""", "edit", "n.ipynb")]
    [InlineData("Grep", """{"path":"src"}""", "search", "src")]
    [InlineData("Glob", "{}", "search", "")]
    [InlineData("Bash", """{"command":"cat a.cs","path":"src"}""", "read", "src")]
    [InlineData("Bash", """{"command":["bash","-lc","rg x"]}""", "search", "")]
    [InlineData("Bash", """{"command":"dotnet build","path":"src"}""", "other", "")]
    [InlineData("apply_patch", """{"input":"*** Update File: a.cs\n*** Move to: b.cs"}""", "edit", "a.cs,b.cs")]
    [InlineData("mcp__server", """{"path":"src"}""", "other", "")]
    [InlineData("mcp____tool", """{"path":"src"}""", "other", "")]
    [InlineData("mcp__server__", """{"path":"src"}""", "other", "")]
    public void AToolCallKeepsItsKindAndTheFirstPathItNames(string tool, string input, string kind, string paths)
    {
        var call = Call(tool, input);

        (call.Kind, string.Join(',', call.Paths)).Should().Be((kind, paths));
        (call.McpServer, call.McpTool, call.Task, call.TaskId).Should().Be(("", "", "", ""));
    }

    [Theory]
    [InlineData("mcp__harness__get_context", "harness", "get_context", "fix it")]
    [InlineData("mcp__other__get_context", "other", "get_context", "")]
    public void OnlyHarnessGetContextKeepsItsTask(string tool, string server, string name, string task)
    {
        var call = Call(tool, """{"task":"fix it","path":"src"}""");

        (call.Kind, call.McpServer, call.McpTool, call.Task).Should().Be(("mcp", server, name, task));
        call.Paths.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/c/repos/project", true, "C:\\repos\\project")]
    [InlineData("/d", true, "D:\\")]
    [InlineData("/c", false, "/c")]
    [InlineData("/code/repo", true, "/code/repo")]
    [InlineData("C:/repo", true, "C:/repo")]
    public void GitBashPathsBecomeNativeOnlyOnWindows(string path, bool windows, string expected) =>
        HookPayload.NativePath(path, windows).Should().Be(expected);

    [Theory]
    [InlineData(false, "/path with $dollar;and`tick/harness")]
    [InlineData(false, "/path with double\"quote/harness")]
    [InlineData(true, "C:\\path with $dollar`tick\\harness.exe")]
    public void HookExecutableMetacharactersAreQuotedAndRoundTrip(bool windows, string executable)
    {
        var command = ClientHookCleanup.Command(executable, "codex", windows);
        ClientHookCleanup.SplitExecutable(command).Executable.Should().Be(executable);
        command[0].Should().Be(windows ? '"' : '\'');
    }

    [Theory]
    [InlineData(
        "C:\\Program Files\\harness\\harness.exe",
        "& 'C:\\Program Files\\harness\\harness.exe' hook event --client codex"
    )]
    [InlineData("C:\\it's $here`\\harness.exe", "& 'C:\\it''s $here`\\harness.exe' hook event --client codex")]
    public void TheCodexWindowsCommandUsesTheCallOperatorAndRoundTrips(string executable, string expected)
    {
        var windows = ClientHookCleanup.WindowsCommand(ClientHookCleanup.Command(executable, "codex", windows: true));
        windows.Should().Be(expected);
        ClientHookCleanup.SplitExecutable(windows).Should().Be((executable, " hook event --client codex"));
        ClientHookCleanup.IsHarness(windows, "event").Should().BeTrue();
        ClientHookCleanup.CommandProblem(windows).Should().NotContain("not quoted");
    }

    [Fact]
    public void ACodexWindowsEntryIsWrittenUpgradedOnceDetectedAndRemoved()
    {
        using var tree = new ClientTree();
        var executable = Path.Combine(tree.Root, "it's harness", "harness.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "");
        var command = ClientHookCleanup.Command(executable, "codex", windows: true);
        var windows = "& '" + executable.Replace("'", "''", StringComparison.Ordinal) + "' hook event --client codex";
        var path = Path.Combine(tree.Root, "hooks.json");
        var old = new JsonObject
        {
            ["theme"] = "preserve",
            ["hooks"] = new JsonObject
            {
                ["PostToolUse"] = new JsonArray(
                    new JsonObject
                    {
                        ["matcher"] = "Read",
                        ["hooks"] = new JsonArray(
                            new JsonObject { ["type"] = "command", ["command"] = "echo preserve" }
                        ),
                    },
                    new JsonObject
                    {
                        ["matcher"] = "",
                        ["hooks"] = new JsonArray(
                            new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = command,
                                ["timeout"] = 10,
                                ["async"] = true,
                            }
                        ),
                    }
                ),
                ["SessionStart"] = new JsonArray(
                    new JsonObject
                    {
                        ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "other" }),
                    }
                ),
            },
        };
        File.WriteAllText(path, old.ToJsonString());

        ClientHookCleanup.Installed(path).Should().Be(command);
        ClientHookCleanup.Problem(path, "codex", windows: true).Should().Be(ClientHookCleanup.CodexWindowsProblem);
        ClientHookCleanup.Problem(path, "codex", windows: false).Should().BeEmpty();
        var checks = HookCommandRunner
            .ClientHookChecks(
                new ClientPaths(tree.Root, tree.Paths.ClaudeFile, Path.Combine(tree.Root, "x.toml")),
                tree.Root,
                true
            )
            .Where(c => c.Name is "codex hook")
            .ToArray();
        checks.Should().ContainSingle();
        checks[0].Level.Should().Be("warn");
        checks[0].Detail.Should().Contain("command_windows");
        checks[0].Fix.Should().Contain("harness hooks install").And.Contain("/hooks");
        var setup = new SetupItem(
            "codex (user)",
            path,
            true,
            _ => Task.FromResult(0),
            ClientHookCleanup.CodexWindowsProblem
        );
        setup.State.Should().Be("needs repair");
        setup.Change.Should().Be(1);

        ClientHookCleanup.Install(path, "codex", command).Action.Should().Be("update");
        var upgraded = JsonNode.Parse(FileEditor.Read(path))!;
        var items = upgraded["hooks"]!["PostToolUse"]!
            .AsArray()
            .SelectMany(g => g!["hooks"]!.AsArray())
            .Select(h => h!.AsObject())
            .ToArray();
        items.Should().HaveCount(2);
        var harness = items.Single(h => h["command"]!.GetValue<string>() == command);
        harness["command_windows"]!.GetValue<string>().Should().Be(windows);
        harness["async"]!.GetValue<bool>().Should().BeTrue();
        upgraded["theme"]!.GetValue<string>().Should().Be("preserve");
        upgraded["hooks"]!["SessionStart"]!.ToJsonString().Should().Contain("other");
        ClientHookCleanup.Problem(path, "codex", windows: true).Should().BeEmpty();
        var written = FileEditor.Read(path);
        ClientHookCleanup.Install(path, "codex", command).Action.Should().Be("unchanged");
        FileEditor.Read(path).Should().Be(written);

        var removed = ClientHookCleanup.Remove(path, "codex");
        removed.Action.Should().Be("remove");
        removed.After.Should().Contain("echo preserve").And.NotContain("command_windows").And.NotContain("hook event");
    }

    [Fact]
    public void OnlyACodexWindowsCommandGetsCommandWindows()
    {
        using var tree = new ClientTree();
        var codex = Path.Combine(tree.Root, "codex.json");
        var posix = Path.Combine(tree.Root, "posix.json");
        var claude = Path.Combine(tree.Root, "claude.json");
        ClientHookCleanup
            .Install(codex, "codex", ClientHookCleanup.Command("C:\\h\\harness.exe", "codex", windows: true))
            .Action.Should()
            .Be("add");
        JsonNode.Parse(FileEditor.Read(codex))!["hooks"]!["PostToolUse"]![0]!["hooks"]![0]!["command_windows"]!
            .GetValue<string>()
            .Should()
            .Be("& 'C:\\h\\harness.exe' hook event --client codex");
        ClientHookCleanup.Install(posix, "codex", ClientHookCleanup.Command("/opt/h/harness", "codex", windows: false));
        FileEditor.Read(posix).Should().NotContain("command_windows");
        ClientHookCleanup.Install(
            claude,
            "claude-code",
            ClientHookCleanup.Command("C:\\h\\harness.exe", "claude-code", windows: true)
        );
        FileEditor.Read(claude).Should().NotContain("command_windows");
    }

    [Fact]
    public void AnEntryKnownOnlyByItsWindowsCommandIsHarnessAndRemoved()
    {
        using var tree = new ClientTree();
        var path = Path.Combine(tree.Root, "hooks.json");
        File.WriteAllText(
            path,
            """{"hooks":{"PostToolUse":[{"hooks":[{"type":"command","command":"run-it","commandWindows":"& 'C:\\h\\harness.exe' hook event --client codex"}]}]}}"""
        );
        ClientHookCleanup.Installed(path).Should().Be("run-it");
        ClientHookCleanup.Remove(path, "codex").After.Should().NotContain("harness.exe");
    }

    [Theory]
    [InlineData("""{"hooks":null}""")]
    [InlineData("""{"hooks":{"PostToolUse":42}}""")]
    [InlineData("""{"hooks":{},"hooks":{}}""")]
    public void MalformedHookConfigurationIsNotWrittenOrBackedUp(string source)
    {
        using var tree = new ClientTree();
        var path = Path.Combine(tree.Root, "settings.json");
        File.WriteAllText(path, source);
        var act = () => ClientHookCleanup.Install(path, "claude-code", "harness hook event --client claude-code");
        act.Should().Throw<Exception>();
        FileEditor.Read(path).Should().Be(source);
        Directory.GetFiles(tree.Root, "*.bak-harness-*").Should().BeEmpty();
    }

    [Fact]
    public void AbsentUserClientsAreSkippedWithoutCreatingTheirDirectories()
    {
        using var tree = new ClientTree();
        var directory = Path.Combine(tree.Root, "missing-client");
        var target = new ClientTarget("codex", "user", Path.Combine(directory, "hooks.json"), []);
        ClientHookCleanup.Install(target, "harness hook event --client codex").Action.Should().Be("skip");
        ClientHookCleanup.Remove(target).Action.Should().Be("skip");
        Directory.Exists(directory).Should().BeFalse();
    }

    [Theory]
    [InlineData("bash", "li")]
    [InlineData("zsh", "li")]
    [InlineData("fish", "li")]
    [InlineData("pwsh", "=li")]
    public async Task HiddenCompletionHasShellSpecificEncoding(string shell, string current)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = shell is "pwsh"
            ? ["__complete", shell, current, "tasks"]
            : ["__complete", shell, "tasks", current];
        (await CliApplication.RunAsync(args, output, error, Token)).Should().Be(0, error.ToString());
        output
            .ToString()
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Should()
            .StartWith(
                shell switch
                {
                    "bash" => "list\n",
                    "zsh" => "list:List tasks\n",
                    _ => "list\tList tasks\n",
                }
            );
    }

    [Theory]
    [InlineData("tasks", "list", "--blueprint", "")]
    [InlineData("nonexistent", "")]
    public async Task CompletionDoesNotOfferFlagValuesOrUnknownCommands(params string[] words)
    {
        using var output = new StringWriter();
        (await CliApplication.RunAsync(["__complete", "bash", .. words], output, TextWriter.Null, Token))
            .Should()
            .Be(0);
        output.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task CompletionUsesTheRegisteredCommandModel()
    {
        using var output = new StringWriter();
        await CliApplication.RunConfiguredAsync(
            ["__complete", "bash", ""],
            output,
            TextWriter.Null,
            null,
            (configuration, _) =>
            {
                var command = new Command("future-command");
                command.SetAction(_ => 0);
                configuration.Subcommands.Add(command);
            },
            Token
        );
        output.ToString().Should().Contain("future-command").And.NotContain("__complete");
    }

    [Fact]
    public void GitHooksRefuseForeignInterpretersAndRoundTripShellHooks()
    {
        using var tree = new ClientTree();
        var hooks = new GitHooks(tree.Root);
        var path = Path.Combine(tree.Root, "post-commit");
        File.WriteAllText(path, "#!/usr/bin/env python\nprint('preserve')\n");
        hooks.Set("post-commit", true).Action.Should().Be("refuse");
        File.WriteAllText(path, "#!/bin/sh\necho preserve\n");
        var dry = hooks.Set("post-commit", true, "/path with ' quote/harness", true);
        FileEditor.Read(path).Should().Be("#!/bin/sh\necho preserve\n");
        dry.After.Should().Contain("'\"'\"'").And.Contain("</dev/null &");
        hooks.Set("post-commit", true);
        hooks.Set("post-commit", true).Action.Should().Be("unchanged");
        if (!OperatingSystem.IsWindows())
        {
            (File.GetUnixFileMode(path) & UnixFileMode.UserExecute).Should().NotBe(UnixFileMode.None);
        }
        hooks.Set("post-commit", false);
        FileEditor.Read(path).Should().Be("#!/bin/sh\necho preserve\n");
        File.WriteAllText(path, GitHooks.Section.Begin + "\nbroken\n");
        var act = () => hooks.Set("post-commit", true);
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void PathsOutsideRepositoryAreExcluded()
    {
        using var tree = new ClientTree();
        HookIngestion.Relative(tree.Root, tree.Root, "src/a.cs").Should().Be("src/a.cs");
        HookIngestion.Relative(tree.Root, tree.Root, "../private").Should().BeNull();
        HookIngestion.Relative(tree.Root, tree.Root, ".").Should().BeNull();
    }
}
