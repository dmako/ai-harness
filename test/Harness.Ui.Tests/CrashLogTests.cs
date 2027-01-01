using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.Hosting;
using Harness.Ui.Services;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The desktop app's log of unhandled exceptions (TASK-0298): where it is, what an entry holds and leaves out, and
/// that it stays small and never fails itself.
/// </summary>
public sealed class CrashLogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("harness-crash-").FullName;

    private string File => Path.Combine(_folder, "ui-app", "harness-ui-app.log");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ItLiesBesideThePreferences() =>
        CrashLog
            .DefaultPath()
            .Should()
            .Be(Path.Combine(Path.GetDirectoryName(FilePreferences.DefaultPath())!, "harness-ui-app.log"));

    [Fact]
    public void AnEntryHoldsTheExceptionsWithTheirStacksButNotTheServersMessage()
    {
        var log = new CrashLog(File);
        log.Write("The app ended", Thrown(() => throw new InvalidOperationException("Call from invalid thread")));
        var cause = Thrown(() => throw new TaskCanceledException("HttpClient.Timeout of 100 seconds elapsing"));
        log.Write(
            "The app ended",
            Thrown(() => throw new HarnessApiException("task 'Secret plan' is claimed", cause) { Status = 409 })
        );

        var text = System.IO.File.ReadAllText(File);
        text.Should().MatchRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ The app ended \(harness-ui-app ");
        text.Should().Contain("System.InvalidOperationException: Call from invalid thread");
        text.Should()
            .Contain(nameof(AnEntryHoldsTheExceptionsWithTheirStacksButNotTheServersMessage), "the stack is there");
        text.Should().Contain("Harness.Ui.Api.HarnessApiException: (status 409; the server's message is left out)");
        text.Should()
            .Contain("caused by System.Threading.Tasks.TaskCanceledException: HttpClient.Timeout of 100 seconds");
        text.Should().NotContain("Secret plan");
    }

    [Fact]
    public void ItStartsOverOnceItIsLongAndKeepsTheOneBefore()
    {
        var log = new CrashLog(File, limit: 2000);
        for (var i = 0; i < 100; i++)
        {
            log.Write("Entry " + i, new InvalidOperationException(new string('x', 500)));
        }
        log.Write("Huge", new InvalidOperationException(new string('x', 1_000_000)));

        Directory.GetFiles(Path.GetDirectoryName(File)!).Should().BeEquivalentTo(File, log.PreviousPath);
        new FileInfo(log.PreviousPath).Length.Should().BeLessThan(4000);
        new FileInfo(File).Length.Should().BeLessThan(40_000, "one entry is cut too");
        System.IO.File.ReadAllText(File).Should().Contain("Huge");
    }

    [Fact]
    public void ALogThatCannotBeWrittenIsGivenUp()
    {
        System.IO.File.WriteAllText(Path.Combine(_folder, "ui-app"), "a file where the folder would be");
        FluentActions
            .Invoking(() => new CrashLog(File).Write("The app ended", new InvalidOperationException("x")))
            .Should()
            .NotThrow();
    }

    private static Exception Thrown(Action action) => Record.Exception(action)!;
}
