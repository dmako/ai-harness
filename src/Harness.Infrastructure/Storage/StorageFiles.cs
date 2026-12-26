using System.Diagnostics;

namespace Harness.Infrastructure.Storage;

internal static class StorageFiles
{
    /// <summary>How long another process may hold a file that is replaced or read: it only reads or replaces it.</summary>
    private static readonly TimeSpan HeldLimit = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Puts a finished temporary file in the place of <paramref name="path"/>, so a reader sees the old or the new
    /// content. Windows refuses that while anyone has the file open, whatever they share, so it is tried again until
    /// the reader is done. The temporary file is gone either way.
    /// </summary>
    internal static void Replace(string temporary, string path)
    {
        try
        {
            _ = WhileHeld(() =>
            {
                File.Move(temporary, path, overwrite: true);
                return true;
            });
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>A file's text, or null when there is none; tried again while another process replaces it.</summary>
    internal static string? ReadText(string path) => WhileHeld(() => File.Exists(path) ? File.ReadAllText(path) : null);

    private static T WhileHeld<T>(Func<T> use)
    {
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return use();
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException
                    && error is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException)
                    && Stopwatch.GetElapsedTime(since) < HeldLimit
                )
            {
                Thread.Sleep(Pause);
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
