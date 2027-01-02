using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace StreamTweak.Mic
{
    /// <summary>
    /// The virtual microphone on this PC: Steam's own "Steam Streaming Microphone", or VB-CABLE when
    /// the user chose it (10.8.0). What is played into one end comes out of the other as a microphone.
    ///
    /// <para>⚠️ It is recognised by the name its driver gives the device, never by the name shown, which
    /// Windows translates and the user can change; and nothing else is ever played into. The voice must
    /// not come out of the speakers.</para>
    ///
    /// <para>Steam's driver, measured on 02/01/2027: as installed its two ends have different formats
    /// (2 channels at 48 kHz in, 1 at 44.1 out) and it passes samples through without converting, so the
    /// voice is unrecognisable until both are the same. And its recording level goes up to +30 dB, which
    /// voice apps do raise on their own, and which clips: it is held at 0 or below.</para>
    /// </summary>
    public sealed class VirtualMicrophone : IMicOutput
    {
        /// <summary>"Make it the default microphone while in use".</summary>
        public static bool MakeDefault { get; set; } = true;

        /// <summary>Use VB-CABLE, when it is there, instead of Steam's.</summary>
        public static bool PreferVbCable { get; set; }

        private const string SteamDevice = "Steam Streaming Microphone";
        private const string VbCableDevice = "VB-Audio Virtual Cable";
        private const int ReadyCacheMs = 5_000;

        private readonly MicDefaultSwitch _defaults;
        private readonly object _readyLock = new();
        private bool _ready;
        private long _readyAt = long.MinValue / 2;

        /// <param name="load">Reads the previous default microphones, "" when there are none.</param>
        /// <param name="save">Writes them, where they outlive the process.</param>
        public VirtualMicrophone(Func<string> load, Action<string> save)
        {
            _defaults = new MicDefaultSwitch(new WindowsDefaults(), load, save);
        }

        /// <summary>Whether it is this PC's default microphone for as long as it is in use. False when that
        /// is switched off, and when it could not be done.</summary>
        public bool IsDefaultNow { get; private set; }

        /// <summary>At startup: the default microphones a StreamTweak that was killed left changed. Nothing
        /// while a microphone is in use.</summary>
        public void RestoreLeftOverDefaults() => Defaults(_defaults.RestoreLeftOver);

        private static void Defaults(Action change)
        {
            try { change(); }
            catch (Exception ex) { DebugLogger.Log($"[Mic] default microphones: {ex.Message}"); }
        }

        public bool IsReady
        {
            get
            {
                lock (_readyLock)
                {
                    if (Environment.TickCount64 - _readyAt < ReadyCacheMs) return _ready;
                    try { _ready = Find() != null; }
                    catch (Exception ex) { _ready = false; DebugLogger.Verbose($"[Mic] looking for it: {ex.Message}"); }
                    _readyAt = Environment.TickCount64;
                    return _ready;
                }
            }
        }

        /// <summary>Forgets what <see cref="IsReady"/> last saw.</summary>
        public void LookAgain() { lock (_readyLock) _readyAt = long.MinValue / 2; }

        /// <summary>Which virtual microphones are on this PC and working.</summary>
        public (bool Steam, bool Cable) Installed()
        {
            try { return (Pair(SteamDevice, true) != null, Pair(VbCableDevice, false) != null); }
            catch (Exception ex) { DebugLogger.Verbose($"[Mic] looking for it: {ex.Message}"); return (false, false); }
        }

        /// <summary>
        /// Has Steam's driver installed by <paramref name="install"/> (the service) and waits for the device.
        /// ⚠️ Windows makes a new audio device the default one for everything, playback included, which
        /// would leave this PC silent (measured on 02/01/2027): all six roles are put back as they were.
        /// </summary>
        /// <returns>What the installer answered.</returns>
        public string SetUp(Func<string> install)
        {
            var before = new Dictionary<(int Flow, int Role), string>();
            try
            {
                foreach (int flow in new[] { CoreAudio.Render, CoreAudio.Capture })
                    for (int role = 0; role < 3; role++)
                        if (DefaultOf(flow, role) is { } id) before[(flow, role)] = id;
            }
            catch (Exception ex) { DebugLogger.Log($"[Mic] default devices not read: {ex.Message}"); }

            string reply = install();
            DebugLogger.Log($"[Mic] setup: {reply}");
            if (!reply.StartsWith("OK", StringComparison.Ordinal)) return reply;

            // The two ends arrive one after the other, and the defaults move with each.
            for (long until = Environment.TickCount64 + 10_000, settled = 0; Environment.TickCount64 < until; Thread.Sleep(250))
            {
                try
                {
                    foreach (var ((flow, role), id) in before)
                        if (!string.Equals(DefaultOf(flow, role), id, StringComparison.OrdinalIgnoreCase))
                            CoreAudio.Policy().SetDefaultEndpoint(id, role);
                }
                catch (Exception ex) { DebugLogger.Verbose($"[Mic] default devices: {ex.Message}"); }

                if (!Installed().Steam) continue;
                if (settled == 0) settled = Environment.TickCount64;
                if (Environment.TickCount64 - settled >= 3_000) break;
            }
            LookAgain();
            return reply;
        }

        private static string? DefaultOf(int flow, int role) =>
            CoreAudio.Enumerator().GetDefaultAudioEndpoint(flow, role, out var device) == 0
            && device.GetId(out string id) == 0 ? id : null;

        public IDisposable? Open(MicPlayout source, Action<string> lost, out string why)
        {
            try
            {
                if (Find() is not { } ends) { why = "not installed"; return null; }

                var player = new Player(ends, source, lost);
                if (!player.Start(out why)) return null;

                if (!MakeDefault) return player;
                // It can be chosen by hand all the same when this does not work.
                Defaults(() => IsDefaultNow = _defaults.Switch(ends.RecordId));
                return new Ending(() => { player.Dispose(); IsDefaultNow = false; Defaults(_defaults.Restore); });
            }
            catch (Exception ex) { why = ex.Message; return null; }
        }

        private sealed class Ending(Action action) : IDisposable
        {
            private Action? _action = action;
            public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
        }

        // ── Finding it ────────────────────────────────────────────────────────

        internal sealed record Ends(string PlayId, string RecordId, bool Steam);

        internal static Ends? Find()
        {
            // VB-CABLE only when it was chosen: who has it may be using it for something else.
            Ends? cable = PreferVbCable ? Pair(VbCableDevice, false) : null;
            return cable ?? Pair(SteamDevice, true);
        }

        private static Ends? Pair(string device, bool steam)
        {
            string? play = FindEnd(CoreAudio.Render, device), record = FindEnd(CoreAudio.Capture, device);
            return play != null && record != null ? new(play, record, steam) : null;
        }

        private static string? FindEnd(int flow, string device)
        {
            var devices = CoreAudio.Enumerator();
            CoreAudio.Check(devices.EnumAudioEndpoints(flow, CoreAudio.StateActive, out var list));
            CoreAudio.Check(list.GetCount(out int count));
            for (int i = 0; i < count; i++)
            {
                if (list.Item(i, out var end) != 0) continue;
                if (!string.Equals(CoreAudio.DriverName(end), device, StringComparison.OrdinalIgnoreCase)) continue;
                CoreAudio.Check(end.GetId(out string id));
                return id;
            }
            return null;
        }

        // ── Playing ───────────────────────────────────────────────────────────

        private sealed class Player(Ends ends, MicPlayout source, Action<string> lost) : IDisposable
        {
            private const long BufferTime = 300_000;      // 30 ms, in 100 ns units
            private const int LevelCheckMs = 1_000;

            private readonly ManualResetEventSlim _opened = new(false);
            private string? _failed;
            private volatile bool _stop;
            private Thread? _thread;
            private short[] _samples = [];

            public bool Start(out string why)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "Mic play", Priority = ThreadPriority.Highest };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
                if (!_opened.Wait(5_000)) { _stop = true; why = "the device does not answer"; return false; }
                why = _failed ?? "";
                return _failed == null;
            }

            public void Dispose()
            {
                _stop = true;
                _thread?.Join(2_000);
            }

            private void Run()
            {
                CoreAudio.IAudioClient? client = null;
                using var ready = new AutoResetEvent(false);
                IntPtr boost = IntPtr.Zero;
                bool playing = false;
                try
                {
                    if (ends.Steam) CoreAudio.MakeSameFormat(ends.PlayId, ends.RecordId);
                    var recording = CoreAudio.Volume(ends.RecordId);
                    CoreAudio.Volume(ends.PlayId).SetMute(0, IntPtr.Zero);
                    recording.SetMute(0, IntPtr.Zero);
                    HoldLevel(recording);

                    client = OpenClient(ready, out var writer, out int buffer);
                    Fill(client, writer, buffer);
                    CoreAudio.Check(client.Start());
                    playing = true;
                    _opened.Set();

                    uint task = 0;
                    boost = CoreAudio.AvSetMmThreadCharacteristicsW("Pro Audio", ref task);

                    long levelAt = Environment.TickCount64;
                    int missed = 0;
                    while (!_stop)
                    {
                        // The device asks for more every 10 ms. A second without that: it has stopped.
                        if (!ready.WaitOne(200))
                        {
                            if (++missed >= 5) throw new InvalidOperationException("the device stopped");
                        }
                        else missed = 0;
                        if (_stop) break;
                        Fill(client, writer, buffer);

                        if (Environment.TickCount64 - levelAt < LevelCheckMs) continue;
                        levelAt = Environment.TickCount64;
                        HoldLevel(recording);
                    }
                }
                catch (Exception ex)
                {
                    if (playing) lost($"virtual microphone: {ex.Message}");
                    else { _failed = ex.Message; _opened.Set(); }
                }
                finally
                {
                    try { client?.Stop(); } catch { }
                    if (client != null) Marshal.FinalReleaseComObject(client);
                    if (boost != IntPtr.Zero) CoreAudio.AvRevertMmThreadCharacteristics(boost);
                }
            }

            private CoreAudio.IAudioClient OpenClient(AutoResetEvent ready, out CoreAudio.IAudioRenderClient writer, out int buffer)
            {
                // Just after its format changed the device may still be on its way back.
                for (int attempt = 0; ; attempt++)
                {
                    var client = CoreAudio.Client(ends.PlayId);
                    int hr = client.InitializeMono16(MicPacket.SampleRate, BufferTime);
                    if (hr == 0)
                    {
                        CoreAudio.Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
                        CoreAudio.Check(client.GetBufferSize(out uint frames));
                        buffer = (int)frames;
                        writer = CoreAudio.Writer(client);
                        return client;
                    }
                    Marshal.FinalReleaseComObject(client);
                    if (attempt == 9 || _stop) Marshal.ThrowExceptionForHR(hr);
                    Thread.Sleep(100);
                }
            }

            private void Fill(CoreAudio.IAudioClient client, CoreAudio.IAudioRenderClient writer, int buffer)
            {
                CoreAudio.Check(client.GetCurrentPadding(out uint queued));
                int free = buffer - (int)queued;
                if (free <= 0) return;
                CoreAudio.Check(writer.GetBuffer((uint)free, out IntPtr data));
                if (_samples.Length < free) _samples = new short[free];
                source.Read(_samples.AsSpan(0, free));
                Marshal.Copy(_samples, 0, data, free);
                CoreAudio.Check(writer.ReleaseBuffer((uint)free, 0));
            }

            private static void HoldLevel(CoreAudio.IAudioEndpointVolume recording)
            {
                if (recording.GetMasterVolumeLevel(out float db) == 0 && db > 0.05f)
                    recording.SetMasterVolumeLevel(0, IntPtr.Zero);
            }
        }

        private sealed class WindowsDefaults : IDefaultMicrophones
        {
            public string? Get(int role) => DefaultOf(CoreAudio.Capture, role);

            public bool Set(int role, string id) => CoreAudio.Policy().SetDefaultEndpoint(id, role) == 0;

            public bool IsActive(string id) =>
                CoreAudio.Enumerator().GetDevice(id, out var device) == 0
                && device.GetState(out int state) == 0 && state == CoreAudio.StateActive;
        }
    }
}
