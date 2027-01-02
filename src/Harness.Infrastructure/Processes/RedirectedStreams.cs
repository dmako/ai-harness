using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Harness.Infrastructure.Processes;

/// <summary>
/// Standard input, output and error as UTF-8 without a byte order mark where they are a file or a pipe. By default
/// .NET uses the console's code page for these too, and on Windows (852, 437) it has no arrow or emoji. Setting
/// <see cref="Console.OutputEncoding"/> instead would change the code page of the console a program shares with its
/// shell, and it would stay changed; a stream that is the console keeps the console's encoding.
/// </summary>
public static class RedirectedStreams
{
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Console holds the streams until the process ends."
    )]
    public static void UseUtf8()
    {
        if (Console.IsOutputRedirected)
        {
            Console.SetOut(Writer(Console.OpenStandardOutput()));
        }
        if (Console.IsErrorRedirected)
        {
            Console.SetError(Writer(Console.OpenStandardError()));
        }
        if (Console.IsInputRedirected)
        {
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)));
        }
    }

    // flushed after each write, as the console's own writers are: nothing disposes them at exit
    private static StreamWriter Writer(Stream stream) => new(stream, new UTF8Encoding(false)) { AutoFlush = true };
}
