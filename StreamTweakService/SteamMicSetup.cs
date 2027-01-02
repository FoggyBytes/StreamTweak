using System.ComponentModel;
using System.Runtime.InteropServices;
using StreamTweak.Mic;

namespace StreamTweakService;

/// <summary>
/// Installs Steam's virtual microphone when asked from Setup › Microphone (10.8.0). No argument: the one
/// file it installs is <see cref="SteamMicDriver.InfPath"/>, after the checks there, and Windows verifies
/// its signature. The same single call with which Sunshine installs the twin speakers.
/// </summary>
public static class SteamMicSetup
{
    private static readonly object _one = new();

    /// <summary>"OK", "OK:restart" when Windows wants one, or "ERROR:&lt;reason&gt;".</summary>
    public static string Install(Action<string> log)
    {
        lock (_one)
        {
            if (SteamMicDriver.Problem() is { } why)
            {
                log($"SetupMic: refused, {SteamMicDriver.InfPath}: {why}");
                return why == "not there" ? "ERROR:no driver" : "ERROR:refused";
            }
            if (!DiInstallDriverW(IntPtr.Zero, SteamMicDriver.InfPath, 0, out bool restart))
            {
                int error = Marshal.GetLastWin32Error();
                log($"SetupMic: Windows did not install it, 0x{error:X8} {new Win32Exception(error).Message}");
                return $"ERROR:0x{error:X8}";
            }
            log($"SetupMic: Steam Streaming Microphone installed{(restart ? ", Windows asks for a restart" : "")}");
            return restart ? "OK:restart" : "OK";
        }
    }

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DiInstallDriverW(IntPtr window, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
}
