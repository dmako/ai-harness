using System.Text;

namespace Harness.Infrastructure.Storage;

internal static class StorageFiles
{
    /// <summary>
    /// How often a file that another process holds is tried, about a second in all: it only reads or replaces it.
    /// Tries are counted, not time: on a busy machine a single one can take most of a second.
    /// </summary>
    private const int Tries = 50;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Puts a finished temporary file in the place of <paramref name="path"/>, so a reader sees the old or the new
    /// content. Windows refuses that while anyone has the file open, whatever they share, so it is tried again until
    /// the reader is done. The temporary file is gone either way.
    /// </summary>
    /// <param name="wait">What to do between two tries instead of a short sleep; for tests.</param>
    internal static void Replace(string temporary, string path, Action? wait = null)
    {
        try
        {
            _ = WhileHeld(
                () =>
                {
                    File.Move(temporary, path, overwrite: true);
                    return true;
                },
                wait
            );
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>A file's text, or null when there is none; tried again while another process replaces it.</summary>
    internal static string? ReadText(string path) => WhileHeld(() => File.Exists(path) ? File.ReadAllText(path) : null);

    /// <summary>The same for a file that must exist: a missing one is the caller's to handle.</summary>
    internal static string ReadText(string path, Encoding encoding) =>
        WhileHeld(() => File.ReadAllText(path, encoding));

    /// <inheritdoc cref="ReadText(string, Encoding)"/>
    internal static byte[] ReadBytes(string path) => WhileHeld(() => File.ReadAllBytes(path));

    /// <summary>
    /// Holds a lock file until disposed, so that one process at a time reads, changes and replaces what it guards.
    /// </summary>
    internal static FileStream Hold(string path)
    {
        CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return WhileHeld(() => new FileStream(path, options));
    }

    private static T WhileHeld<T>(Func<T> use, Action? wait = null)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                return use();
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException
                    && error is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException)
                    && ++attempt < Tries
                )
            {
                if (wait is null)
                {
                    Thread.Sleep(Pause);
                }
                else
                {
                    wait();
                }
            }
        }
    }

    internal static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    internal static void CreateDatabase(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using var file = new FileStream(path, options);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Existing files retain their permissions, including a concurrent creator's file.
        }
    }

    internal static void OwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
