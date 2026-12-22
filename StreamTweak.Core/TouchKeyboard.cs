using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace StreamTweak
{
    /// <summary>
    /// Windows' touch keyboard, opened or closed for StreamLight's Mouse control (10.6.0, KEYBOARD):
    /// the keyboard of the taskbar's keyboard icon, with keys large enough for a pointer moved by a
    /// stick.
    ///
    /// <para>⚠️ Windows documents no shortcut and no call for it. What every program uses is
    /// <c>ITipInvocation.Toggle</c>, which Microsoft never published; a Windows update may break it.
    /// So the outcome is read back — <c>IFrameworkInputPane</c>, which is documented, says where the
    /// keyboard is — and a toggle that changed nothing answers ERR_KEYBOARD: StreamLight then opens
    /// the classic On-Screen Keyboard with Win + Ctrl + O, as it does with an older host.</para>
    ///
    /// <para>Tried on 22/12/2026 (Windows 11 build 26300) from an ordinary, unelevated process.</para>
    /// </summary>
    public static class TouchKeyboard
    {
        public const string Done   = "OK";
        public const string Failed = "ERR_KEYBOARD";

        private const int  ClassNotRegistered = unchecked((int)0x80040154);
        // StreamLight waits 3 s for the reply: both waits together stay under it.
        private const int  StartTabTipMs = 1500;
        private const int  AppearMs      = 1000;
        private const int  StepMs        = 50;

        private static readonly SemaphoreSlim s_One = new(1, 1);

        /// <summary>Opens the keyboard, or closes it when it is open. Never throws.</summary>
        public static async Task<string> ToggleAsync()
        {
            await s_One.WaitAsync();
            try
            {
                bool? before = IsOpen();
                int hr = Toggle();
                if (hr == ClassNotRegistered)
                    hr = await StartTabTipAsync();
                if (hr < 0)
                {
                    DebugLogger.Log($"TouchKeyboard: toggle failed, 0x{hr:X8}");
                    return Failed;
                }
                if (before == null) return Done;      // no way to look: the call itself went through

                for (int waited = 0; waited <= AppearMs; waited += StepMs)
                {
                    if (IsOpen() == !before)
                    {
                        DebugLogger.Log($"TouchKeyboard: {(before.Value ? "closed" : "opened")}");
                        return Done;
                    }
                    await Task.Delay(StepMs);
                }
                DebugLogger.Log($"TouchKeyboard: still {(before.Value ? "open" : "closed")} after the toggle");
                return Failed;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"TouchKeyboard: {ex.Message}");
                return Failed;
            }
            finally { s_One.Release(); }
        }

        // TabTip.exe registers the toggle while it runs. Windows starts it by itself when the
        // keyboard is first needed, so on a PC nobody has typed on that way it may not be there yet.
        private static async Task<int> StartTabTipAsync()
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                                      @"microsoft shared\ink\TabTip.exe");
            // The shell, not CreateProcess: its manifest asks for UI access.
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();

            int hr = ClassNotRegistered;
            for (int waited = 0; waited < StartTabTipMs && hr == ClassNotRegistered; waited += StepMs)
            {
                await Task.Delay(StepMs);
                if (IsOpen() == true) return 0;       // starting it opened it already
                hr = Toggle();
            }
            return hr;
        }

        private static int Toggle()
        {
            object? o = null;
            try
            {
                o = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4ce576fa-83dc-4F88-951c-9d0782b4e376"))!);
                return ((ITipInvocation)o!).Toggle(GetDesktopWindow());
            }
            catch (Exception ex) { return ex.HResult < 0 ? ex.HResult : -1; }
            finally { if (o != null) Marshal.ReleaseComObject(o); }
        }

        // Null when Windows does not say.
        private static bool? IsOpen()
        {
            object? o = null;
            try
            {
                o = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72"))!);
                return ((IFrameworkInputPane)o!).Location(out RECT r) >= 0 ? r.Bottom > r.Top : null;
            }
            catch { return null; }
            finally { if (o != null) Marshal.ReleaseComObject(o); }
        }

        [ComImport, Guid("37c994e7-432b-4834-a2f7-dce1f13b834b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITipInvocation
        {
            [PreserveSig] int Toggle(IntPtr hwnd);
        }

        // Only Location is called; the three before it hold its place in the vtable.
        [ComImport, Guid("5752238B-24F0-495A-82F1-2FD593056796"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFrameworkInputPane
        {
            [PreserveSig] int Advise(IntPtr window, IntPtr handler, out int cookie);
            [PreserveSig] int AdviseWithHWND(IntPtr hwnd, IntPtr handler, out int cookie);
            [PreserveSig] int Unadvise(int cookie);
            [PreserveSig] int Location(out RECT rect);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    }
}
