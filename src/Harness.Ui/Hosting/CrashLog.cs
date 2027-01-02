using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Harness.Ui.Api;

namespace Harness.Ui.Hosting;

/// <summary>
/// The desktop app's last resort (TASK-0298): an exception nothing handled is written to a file with its stack, as a
/// windowed app has no console to print it to. An entry holds the time, the app's version, the system and the
/// exceptions. The message of a <see cref="HarnessApiException"/> is left out: it is the server's answer, which may
/// quote a task or a memory; the answer's status is kept. Where another exception among them repeats that message, as
/// a group or a wrapper does, it is left out there too. The file starts over once it is <see cref="Limit"/> long,
/// keeping the one before.
/// </summary>
public sealed class CrashLog(string path, long limit = CrashLog.Limit)
{
    /// <summary>How long the file grows before it starts over: with the one kept, at most about twice this.</summary>
    public const long Limit = 512 * 1024;

    /// <summary>The longest entry, in characters.</summary>
    private const int EntryLimit = 32 * 1024;

    private readonly Lock _gate = new();

    /// <summary>The desktop app's file: harness-ui-app.log beside its preferences.</summary>
    public static string DefaultPath() =>
        System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Services.FilePreferences.DefaultPath())!,
            "harness-ui-app.log"
        );

    public string Path { get; } = path;

    /// <summary>The file before the current one.</summary>
    public string PreviousPath => System.IO.Path.ChangeExtension(Path, ".previous.log");

    /// <summary>
    /// Writes what ends the process, and what a task nobody waited for failed with (which ends nothing and would be
    /// lost). A failed request among the latter is not unexpected: the page shows it.
    /// </summary>
    public void Follow()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                Write("The app ended", exception);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (!e.Exception.Flatten().InnerExceptions.All(x => x is HarnessApiException or HttpRequestException))
            {
                Write("A background task failed", e.Exception);
            }
        };
    }

    /// <summary>Appends an entry; a log that cannot be written is given up, never a failure of its own.</summary>
    public void Write(string what, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var entry = Entry(what, exception);
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
                if (new FileInfo(Path) is { Exists: true } file && file.Length >= limit)
                {
                    File.Move(Path, PreviousPath, overwrite: true);
                }
                File.AppendAllText(Path, entry);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { /* Nowhere to write: the system's own crash report is what is left. */
            }
        }
    }

    private static string Entry(string what, Exception exception)
    {
        var text = new StringBuilder();
        var version = typeof(CrashLog)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        text.Append(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {what}")
            .Append(CultureInfo.InvariantCulture, $" (harness-ui-app {version}, {RuntimeInformation.OSDescription})")
            .AppendLine();
        // The longest first: a message that holds a shorter one has to go as a whole.
        Append(text, exception, [.. Answers(exception).OrderByDescending(x => x.Message.Trim().Length)]);
        if (text.Length > EntryLimit)
        {
            text.Length = EntryLimit;
            text.AppendLine().AppendLine("(cut)");
        }
        return text.AppendLine().ToString();
    }

    private static string LeftOut(HarnessApiException exception) =>
        exception.Status > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"(status {exception.Status}; the server's message is left out)"
            )
            : "(the server's message is left out)";

    private static void Append(StringBuilder text, Exception exception, HarnessApiException[] answers)
    {
        text.Append(exception.GetType().FullName)
            .Append(": ")
            .AppendLine(
                exception is HarnessApiException failed ? LeftOut(failed) : Without(exception.Message, answers)
            );
        if (exception.StackTrace is { Length: > 0 } stack)
        {
            text.AppendLine(stack);
        }
        foreach (var cause in Causes(exception))
        {
            text.Append("caused by ");
            Append(text, cause, answers);
        }
    }

    private static IEnumerable<Exception> Causes(Exception exception) =>
        (exception as AggregateException)?.InnerExceptions ?? new[] { exception.InnerException }.OfType<Exception>();

    /// <summary>The failed requests among an exception and all its causes.</summary>
    private static IEnumerable<HarnessApiException> Answers(Exception exception)
    {
        var below = Causes(exception).SelectMany(Answers);
        return exception is HarnessApiException failed ? below.Prepend(failed) : below;
    }

    private static string Without(string message, HarnessApiException[] answers)
    {
        foreach (var answer in answers)
        {
            if (answer.Message.Trim() is { Length: > 0 } said)
            {
                message = message.Replace(said, LeftOut(answer), StringComparison.Ordinal);
            }
        }
        return message;
    }
}
