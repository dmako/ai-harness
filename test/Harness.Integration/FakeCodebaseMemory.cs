namespace Harness.Integration;

/// <summary>
/// A stand-in for the codebase-memory-mcp executable that answers 'config get auto_index' and records
/// 'config set auto_index &lt;value&gt;' in files beside it, so no test touches the real user's installation; with a
/// version it also answers '--version' as codebase-memory-mcp does ("codebase-memory-mcp 0.12.1"). While it is held it
/// starts but does not answer 'config get'.
/// </summary>
internal sealed class FakeCodebaseMemory
{
    private readonly string _state;
    private readonly string _sets;
    private readonly string _gets;
    private readonly string _hold;

    internal FakeCodebaseMemory(string directory, string autoIndex, string? version = null)
    {
        Directory.CreateDirectory(directory);
        _state = Path.Combine(directory, "state.txt");
        _sets = Path.Combine(directory, "sets.txt");
        _gets = Path.Combine(directory, "gets.txt");
        _hold = Path.Combine(directory, "hold.txt");
        File.WriteAllText(_state, autoIndex + "\n");
        if (OperatingSystem.IsWindows())
        {
            Command = Path.Combine(directory, "codebase-memory-mcp.cmd");
            File.WriteAllText(
                Command,
                "@echo off\r\n"
                    + (
                        version is null
                            ? ""
                            : $"if \"%1\"==\"--version\" (echo codebase-memory-mcp {version}& exit /b 0)\r\n"
                    )
                    + "if \"%1 %2 %3\"==\"config get auto_index\" goto get\r\n"
                    + "if \"%1 %2 %3\"==\"config set auto_index\" (>\"%~dp0state.txt\" echo %4\r\n>>\"%~dp0sets.txt\" echo %4\r\nexit /b 0)\r\n"
                    + "exit /b 1\r\n"
                    + ":get\r\n>>\"%~dp0gets.txt\" echo get\r\n"
                    + ":held\r\nif exist \"%~dp0hold.txt\" (ping -n 2 127.0.0.1 >nul & goto held)\r\n"
                    + "type \"%~dp0state.txt\"\r\nexit /b 0\r\n"
            );
        }
        else
        {
            Command = Path.Combine(directory, "codebase-memory-mcp");
            File.WriteAllText(
                Command,
                "#!/bin/sh\n"
                    + $"d=\"$(dirname \"$0\")\"\n"
                    + (
                        version is null
                            ? ""
                            : $"if [ \"$1\" = \"--version\" ]; then echo \"codebase-memory-mcp {version}\"; exit 0; fi\n"
                    )
                    + "if [ \"$1 $2 $3\" = \"config get auto_index\" ]; then echo get >> \"$d/gets.txt\"; while [ -e \"$d/hold.txt\" ]; do sleep 0.1; done; cat \"$d/state.txt\"; exit 0; fi\n"
                    + "if [ \"$1 $2 $3\" = \"config set auto_index\" ]; then echo \"$4\" > \"$d/state.txt\"; echo \"$4\" >> \"$d/sets.txt\"; exit 0; fi\n"
                    + "exit 1\n"
            );
            File.SetUnixFileMode(Command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    internal string Command { get; }

    /// <summary>The setting as the fake holds it now.</summary>
    internal string AutoIndex => File.ReadAllText(_state).Trim();

    /// <summary>How many times 'config set' was run.</summary>
    internal int Sets => File.Exists(_sets) ? File.ReadAllLines(_sets).Length : 0;

    /// <summary>How many times 'config get' was started.</summary>
    internal int Gets => File.Exists(_gets) ? File.ReadAllLines(_gets).Length : 0;

    /// <summary>Makes 'config get' wait until <see cref="Release"/>.</summary>
    internal void Hold() => File.WriteAllText(_hold, "");

    internal void Release() => File.Delete(_hold);

    /// <summary>The setting changed by hand, outside harness.</summary>
    internal void SetByHand(string value) => File.WriteAllText(_state, value + "\n");

    /// <summary>The provider table that runs this executable (a literal string, so Windows paths need no escapes).</summary>
    internal string Table => $"[providers.codebase-memory]\ncommand = '{Command}'\n";
}
