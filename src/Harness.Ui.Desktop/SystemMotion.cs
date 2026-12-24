using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Harness.Ui.Desktop;

/// <summary>
/// The operating system's reduced-motion setting, where asking takes no extra dependency: Windows' "Animation effects"
/// (Settings › Accessibility › Visual effects). macOS ("Reduce motion") needs AppKit through the Objective-C runtime
/// and Linux a desktop-specific settings service, so there it is not known and the UI moves.
/// </summary>
internal static partial class SystemMotion
{
    private const uint GetClientAreaAnimation = 0x1042;

    /// <summary>Asks the system whether the user asked for reduced motion; null where it cannot be read.</summary>
    public static Func<bool>? Reduced => OperatingSystem.IsWindows() ? AnimationsOff : null;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool AnimationsOff()
    {
        var enabled = 1;
        return SystemParametersInfo(GetClientAreaAnimation, 0, ref enabled, 0) && enabled is 0;
    }

    [SuppressMessage(
        "Interoperability",
        "SYSLIB1054:Use LibraryImportAttribute instead of DllImportAttribute to generate P/Invoke marshalling code at compile time",
        Justification = "Blittable arguments only: DllImport needs no unsafe code here."
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref int value, uint update);
}
