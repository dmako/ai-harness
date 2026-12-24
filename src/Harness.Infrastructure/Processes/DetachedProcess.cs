using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Harness.Core.Providers;
using Microsoft.Win32.SafeHandles;

namespace Harness.Infrastructure.Processes;

/// <summary>A process started detached: it uses files, not parent-owned pipes or kill-on-close jobs.</summary>
internal sealed class DetachedProcess(int id, Task<int> completion)
{
    public int Id { get; } = id;
    public Task<int> Completion { get; } = completion;

    /// <param name="newSession">On Linux and macOS a session of its own, so the closing terminal reaches it not at all
    /// (else only a process group of its own). Windows starts it without a console either way.</param>
    public static DetachedProcess Start(ProviderProcessOptions options, string log, bool newSession = false)
    {
        var (executable, directory, environment) = ProviderProcessFactory.Prepare(options);
        using var input = File.OpenHandle(
            OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite
        );
        using var output = File.OpenHandle(
            OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite
        );
        using var error = File.OpenHandle(
            log,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete
        );
        return OperatingSystem.IsWindows()
            ? Windows(executable, options.Arguments, directory, environment, input, output, error)
            : Unix(executable, options.Arguments, directory, environment, input, output, error, newSession);
    }

    public void Kill()
    {
        if (Completion.IsCompleted)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            _ = UnixProviderProcess.Native.kill(-Id, 9);
            return;
        }
        try
        {
            using var process = Process.GetProcessById(Id);
            process.Kill(entireProcessTree: true);
        }
        catch (ArgumentException)
        { /* Already exited. */
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2025:Do not pass disposable objects into unawaited tasks",
        Justification = "The successful launch transfers Process ownership to WaitAsync, which disposes it after the detached watch exits."
    )]
    [SupportedOSPlatform("windows")]
    [SuppressMessage(
        "Blocker Code Smell",
        "S3869:SafeHandle.DangerousGetHandle should not be called",
        Justification = "Borrowed handles are held alive through CreateProcess by the synchronous caller's using scopes."
    )]
    private static DetachedProcess Windows(
        string executable,
        IReadOnlyList<string> arguments,
        string directory,
        Dictionary<string, string> environment,
        SafeFileHandle input,
        SafeFileHandle output,
        SafeFileHandle error
    )
    {
        foreach (var handle in new[] { input, output, error })
        {
            Check(WindowsProviderProcess.Native.SetHandleInformation(handle, 1, 1));
        }

        using var handles = new NativeMemory(IntPtr.Size * 3);
        Marshal.Copy(
            new[] { input.DangerousGetHandle(), output.DangerousGetHandle(), error.DangerousGetHandle() },
            0,
            handles.Pointer,
            3
        );
        nuint size = 0;
        _ = WindowsProviderProcess.Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        using var attributes = new NativeMemory(checked((int)size));
        Check(WindowsProviderProcess.Native.InitializeProcThreadAttributeList(attributes.Pointer, 1, 0, ref size));
        try
        {
            Check(
                WindowsProviderProcess.Native.UpdateProcThreadAttribute(
                    attributes.Pointer,
                    0,
                    0x20002,
                    handles.Pointer,
                    (nuint)(3 * IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero
                )
            );
            var startup = new WindowsProviderProcess.StartupInfoEx
            {
                Startup = new()
                {
                    Size = Marshal.SizeOf<WindowsProviderProcess.StartupInfoEx>(),
                    Flags = 0x100,
                    Input = input.DangerousGetHandle(),
                    Output = output.DangerousGetHandle(),
                    Error = error.DangerousGetHandle(),
                },
                Attributes = attributes.Pointer,
            };
            using var commandLine = new NativeMemory(
                string.Join(' ', new[] { executable }.Concat(arguments).Select(WindowsProviderProcess.Quote)),
                unicode: true
            );
            using var block = new NativeMemory(
                string.Join(
                    '\0',
                    environment
                        .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(pair => pair.Key + "=" + pair.Value)
                ) + "\0\0",
                unicode: true
            );
            // EXTENDED_STARTUPINFO + UNICODE_ENVIRONMENT + NEW_PROCESS_GROUP + DETACHED_PROCESS, first with
            // BREAKAWAY_FROM_JOB so the watch outlives a kill-on-close job of its starter. A containing job without
            // JOB_OBJECT_LIMIT_BREAKAWAY_OK refuses that with ERROR_ACCESS_DENIED (seen for the .NET 11 test host on
            // GitHub's Windows runners); the watch then starts inside the job and lives as long as the job does.
            const int Detached = 0x00080608;
            const int BreakawayFromJob = 0x01000000;
            const int AccessDenied = 5;
            var started = Create(Detached | BreakawayFromJob, ref startup, out var info);
            if (!started && Marshal.GetLastPInvokeError() is AccessDenied)
            {
                started = Create(Detached, ref startup, out info);
            }
            if (!started)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot start the detached process.");
            }

            bool Create(
                int flags,
                ref WindowsProviderProcess.StartupInfoEx startup,
                out WindowsProviderProcess.ProcessInfo info
            ) =>
                WindowsProviderProcess.Native.CreateProcessW(
                    executable,
                    commandLine.Pointer,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    true,
                    flags,
                    block.Pointer,
                    directory,
                    ref startup,
                    out info
                );

            using var processHandle = new SafeProcessHandle(info.Process, true);
            using var threadHandle = new SafeWaitHandle(info.Thread, true);
            var process = Process.GetProcessById(info.Id);
            try
            {
                _ = process.SafeHandle;
                return new(info.Id, WaitAsync(process));
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            WindowsProviderProcess.Native.DeleteProcThreadAttributeList(attributes.Pointer);
        }
    }

    private static async Task<int> WaitAsync(Process process)
    {
        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    [UnsupportedOSPlatform("windows")]
    [SuppressMessage(
        "Blocker Code Smell",
        "S3869:SafeHandle.DangerousGetHandle should not be called",
        Justification = "posix_spawn dup2 actions borrow descriptors held alive by the synchronous caller."
    )]
    private static DetachedProcess Unix(
        string executable,
        IReadOnlyList<string> arguments,
        string directory,
        Dictionary<string, string> environment,
        SafeFileHandle input,
        SafeFileHandle output,
        SafeFileHandle error,
        bool newSession
    )
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Detached watches support Windows, Linux and macOS.");
        }

        using var attributes = new NativeMemory(1024);
        using var actions = new NativeMemory(1024);
        Check(UnixProviderProcess.Native.posix_spawnattr_init(attributes.Pointer));
        try
        {
            Check(UnixProviderProcess.Native.posix_spawn_file_actions_init(actions.Pointer));
            try
            {
                Check(UnixProviderProcess.Native.posix_spawnattr_setpgroup(attributes.Pointer, 0));
                Check(
                    UnixProviderProcess.Native.posix_spawnattr_setflags(
                        attributes.Pointer,
                        newSession ? SessionFlags : UnixProviderProcess.SpawnFlags
                    )
                );
                if (newSession && OperatingSystem.IsLinux())
                {
                    KeepDescriptorsFromTheChild();
                }

                using var cwd = new NativeMemory(directory);
                Check(UnixProviderProcess.Native.posix_spawn_file_actions_addchdir_np(actions.Pointer, cwd.Pointer));
                foreach (var (handle, target) in new[] { (input, 0), (output, 1), (error, 2) })
                {
                    Check(
                        UnixProviderProcess.Native.posix_spawn_file_actions_adddup2(
                            actions.Pointer,
                            handle.DangerousGetHandle().ToInt32(),
                            target
                        )
                    );
                }

                using var argv = new UnixProviderProcess.StringVector(new[] { executable }.Concat(arguments));
                using var env = new UnixProviderProcess.StringVector(
                    environment.Select(pair => pair.Key + "=" + pair.Value)
                );
                using var name = new NativeMemory(executable);
                Check(
                    UnixProviderProcess.Native.posix_spawn(
                        out var pid,
                        name.Pointer,
                        actions.Pointer,
                        attributes.Pointer,
                        argv.Pointer,
                        env.Pointer
                    )
                );
                return new(pid, UnixProviderProcess.Reap(pid));
            }
            finally
            {
                _ = UnixProviderProcess.Native.posix_spawn_file_actions_destroy(actions.Pointer);
            }
        }
        finally
        {
            _ = UnixProviderProcess.Native.posix_spawnattr_destroy(attributes.Pointer);
        }
    }

    /// <summary>
    /// Marks every descriptor above the standard ones close-on-exec. One this process got from its caller (a shell's
    /// <c>3&gt;&amp;1</c>) would else stay open in the child and keep that caller waiting for the end of its pipe. macOS
    /// does so itself for the flags of <see cref="SessionFlags"/>.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void KeepDescriptorsFromTheChild()
    {
        foreach (var path in System.IO.Directory.GetFileSystemEntries("/proc/self/fd"))
        {
            if (
                int.TryParse(Path.GetFileName(path), System.Globalization.CultureInfo.InvariantCulture, out var number)
                && number > 2
            )
            {
                // one closed meanwhile (the listing's own) is refused: nothing to keep from anyone
                _ = UnixProviderProcess.Native.fcntl(number, 2, 1); // F_SETFD, FD_CLOEXEC
            }
        }
    }

    // POSIX_SPAWN_SETSID in place of SETPGROUP (a session leader cannot change its group): 0x80 on Linux, 0x400 on
    // macOS, there with the POSIX_SPAWN_CLOEXEC_DEFAULT of SpawnFlags.
    private static short SessionFlags => (short)(OperatingSystem.IsMacOS() ? 0x4400 : 0x0080);

    private static void Check(bool success)
    {
        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static void Check(int error)
    {
        if (error is not 0)
        {
            throw new Win32Exception(error);
        }
    }
}
