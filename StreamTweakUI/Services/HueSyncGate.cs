using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace StreamTweak.Services
{
    /// <summary>
    /// 10.1.0: starts Hue Sync on this host only while the lights are free — SECURITY.md, "Hue Sync
    /// (10.1.0)".
    ///
    /// <para>A Hue bridge streams to one area at a time and a displaced Hue Sync does not resume
    /// (measured 03/11/2026: the client's stopped for good when the host's started). So the host
    /// must not START Hue Sync while another device syncs; closing it afterwards gives nothing back.
    /// With <c>HueHold</c> on, StreamTweak takes the place of Hue Sync's own start with Windows and
    /// starts it at three moments — StreamTweak's start, a session's end, once a minute (10.5.1: also while it runs)
    /// — each time only if the bridge says no area is streaming (or, with "this device", none opened
    /// by that device's Hue Sync).</para>
    ///
    /// <para>⚠️ It closes Hue Sync only to restart one it looks after — displaced by another device, or
    /// started by it and not yet syncing, never one paused by hand — while nobody streams (10.5.1, see
    /// <see cref="MayStartAsync"/>): closing it when a session starts is Setup › Apps, unchanged.
    /// 10.5.0: and it no longer fails open — with the rule on, a bridge that cannot be read keeps Hue
    /// Sync waiting (checked again every minute). Starting it "as Windows would have" took the lights
    /// from the device the rule protects whenever the bridge could not be read (FOGGY, 02-08/12/2026).</para>
    ///
    /// <para>10.5.1: one reading no longer decides. On 11/12 and 15/12/2026 the SER9 held the lights
    /// when StreamTweak started, lost them during the PIN unlock after a Wake-on-LAN, and the
    /// minute's check found them free and started Hue Sync here — 4 s after the unlock both times —
    /// which only StreamLight's take-back undid. Now Hue Sync is not started while a PIN unlock is
    /// under way (the masked Desktop session — a real Desktop session is a session like any other),
    /// nor while the device that held the lights a moment ago is still talking to this host, and a
    /// free reading is read again <see cref="ConfirmDelay"/> later before Hue Sync starts.</para>
    /// </summary>
    public sealed class HueSyncGate
    {
        public static HueSyncGate Instance { get; } = new();

        public event Action? Changed;

        // ── State the page and the bridge read ──────────────────────────────────
        public bool Paired => _key != null;
        public bool Pairing { get; private set; }
        /// <summary>"" · ok · timeout · no_bridge · bad_cert — the last pairing's outcome.</summary>
        public string PairResult { get; private set; } = "";
        public string BridgeModel => ConfigService.Get("HueBridgeModel", "");
        public bool Hold => ConfigService.GetBool("HueHold", false);
        /// <summary>"any" or "this"; with "this", <see cref="GiveWayClient"/> is the device that chose it.</summary>
        public string GiveWay => ConfigService.Get("HueGiveWay", "any") == "this" ? "this" : "any";
        public string GiveWayClient => ConfigService.Get("HueGiveWayClient", "");
        public bool Waiting { get; private set; }
        public HueReading? LastReading { get; private set; }

        private string? _key;
        private HueBridge? _bridge;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private Timer? _waitTimer;
        private DateTime _readAt = DateTime.MinValue;
        private Func<string, string?>? _clientName;
        // 10.5.0: the last try at learning a missing bridge id with the pin broken (at most every 5 min).
        private DateTime _adoptTriedAt = DateTime.MinValue;
        // The reason Hue Sync last waited for, logged once until it changes (10.5.1; was the bridge's
        // unreadable reason alone).
        private string _waitLogged = "";
        // One start at a time: StreamTweak's start, the minute's check and a rule change can meet.
        private int _starting;

        // 10.5.1: the device the rule last gave way to, and when the bridge last showed it streaming.
        private string? _holder;
        private DateTime _holderSeenUtc = DateTime.MinValue;
        private Func<IReadOnlyList<BridgeClient>>? _clients;
        private Func<bool>? _unlockUnderWay;

        /// <summary>10.5.1: a free reading is read again this much later before Hue Sync starts.</summary>
        public static readonly TimeSpan ConfirmDelay = TimeSpan.FromSeconds(20);
        /// <summary>10.5.1: how recent a holder's last signed command must be for it to count as
        /// still here. StreamLight asks every 2-2.5 s on Home and every second while streaming.</summary>
        private static readonly TimeSpan HolderContact = TimeSpan.FromSeconds(30);
        /// <summary>10.5.1: how long after the bridge last showed it streaming a holder is still
        /// waited for. Past it, a device that stopped syncing on purpose gives the lights back.</summary>
        private static readonly TimeSpan HolderMemory = TimeSpan.FromMinutes(5);
        // 10.5.1: restarting a Hue Sync that runs here without syncing (see MayStartAsync).
        // ⚠️ Measured on FOGGY, 15/12/2026: the bridge reads "nobody streams" well before it takes a new
        // stream. Restarted ~1 min 45 s after the SER9 went quiet, Hue Sync connected and never synced
        // (it tries once at its start); restarted ~12 min 45 s after, it synced at once. Hence a wait
        // several tries, not one. ⚠️ No wait before the first (Marcello, 15/12): when the gate gets
        // there it already knows nobody is there — the bridge reads free, the device that had them has
        // been quiet 30 s, a second reading 20 s later agrees — and a try that fails costs one more.
        // The spans are 5 s short of whole minutes: the check runs once a minute, and a span of exactly
        // one minute missed its tick by milliseconds and waited for the next (17:26:12, 15/12).
        /// <summary>Only a Hue Sync that has run this long is restarted (a fresh one is still connecting).</summary>
        private static readonly TimeSpan RestartAfterRunning = TimeSpan.FromSeconds(55);
        /// <summary>After each restart that did not make it sync, the next one this much later.</summary>
        private static readonly TimeSpan[] RestartSpacing =
            { TimeSpan.FromSeconds(55), TimeSpan.FromSeconds(115), TimeSpan.FromSeconds(295), TimeSpan.FromSeconds(595) };
        private const int MaxRestarts = 5;
        // The Hue Sync process this host's gate looks after: one seen displaced (another device streamed
        // while it ran) or one it restarted itself. A Hue Sync paused by hand is never one of them.
        private int _trackedPid;
        private DateTime _adoptStartedAfter = DateTime.MinValue;   // a restart's new process, once it shows
        private int _restarts;
        private DateTime _nextRestartUtc = DateTime.MinValue;

        private HueSyncGate() { }

        /// <summary>Called once, after the bridge's providers are wired (App.xaml.cs).
        /// <paramref name="clients"/>: the bridge's clients, with their last signed command;
        /// <paramref name="unlockUnderWay"/>: a client declared a PIN unlock, or its session runs.</summary>
        public void Start(Func<string, string?> clientName, Func<IReadOnlyList<BridgeClient>> clients,
                          Func<bool> unlockUnderWay)
        {
            _clientName = clientName;
            _clients = clients;
            _unlockUnderWay = unlockUnderWay;
            _key = Unprotect(ConfigService.Get("HueBridgeKey", ""));
            string addr = ConfigService.Get("HueBridgeAddress", "");
            string cert = ConfigService.Get("HueBridgeCert", "");
            // ⚠️ Never without the pinned certificate: an empty one would accept any (CheckCertificate).
            if (_key != null && addr.Length > 0 && cert.Length > 0)
                _bridge = new HueBridge(addr, cert, ConfigService.Get("HueBridgeId", ""));
            else
                _key = null;
            _ = TryStartAsync("StreamTweak started");
        }

        // ── Hue Sync on this PC ─────────────────────────────────────────────────

        /// <summary>Where Hue Sync's installer put it: the Uninstall entry named "Hue Sync", else Program Files.</summary>
        public static string? HueSyncPath()
        {
            foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view).OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (root == null) continue;
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using var k = root.OpenSubKey(name);
                        if (k?.GetValue("DisplayName") is not string dn || !dn.Contains("Hue Sync", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.GetValue("InstallLocation") is string loc && loc.Length > 0)
                        {
                            string exe = Path.Combine(loc, "HueSync.exe");
                            if (File.Exists(exe)) return exe;
                        }
                    }
                }
                catch { }
            }
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Hue Sync", "HueSync.exe");
            return File.Exists(fallback) ? fallback : null;
        }

        public static bool IsHueSyncPath(string path) =>
            string.Equals(Path.GetFileName(path), "HueSync.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(path), "HueSyncStarter.exe", StringComparison.OrdinalIgnoreCase);

        public static bool HueSyncRunning()
        {
            var p = Process.GetProcessesByName("HueSync");
            foreach (var x in p) x.Dispose();
            return p.Length > 0;
        }

        /// <summary>Whether Hue Sync still starts with Windows by itself: the startup task of its package
        /// (Settings › Apps › Startup), or a Run entry. Read only — never changed here.</summary>
        public static bool HueSyncStartsWithWindows()
        {
            try
            {
                using var apps = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData");
                if (apps != null)
                    foreach (string pkg in apps.GetSubKeyNames().Where(n => n.StartsWith("Signify.HueSync_", StringComparison.OrdinalIgnoreCase)))
                    {
                        using var task = apps.OpenSubKey(pkg + @"\HueSyncStartupId");
                        // StartupTaskState: 2 Enabled, 4 EnabledByPolicy.
                        if (task?.GetValue("State") is int s && (s == 2 || s == 4)) return true;
                    }
                using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                if (run != null && run.GetValueNames().Any(n => (run.GetValue(n) as string ?? "").Contains("HueSync", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch { }
            return false;
        }

        // ── The gate ────────────────────────────────────────────────────────────

        /// <summary>Starts Hue Sync if the rule lets it now, or waits (and checks again every minute).</summary>
        public async Task TryStartAsync(string why, bool sessionEnded = false)
        {
            if (Interlocked.Exchange(ref _starting, 1) == 1) return;
            try { await TryStartCoreAsync(why, sessionEnded); }
            finally { Interlocked.Exchange(ref _starting, 0); }
        }

        private enum Verdict { No, Start, Restart }

        private async Task TryStartCoreAsync(string why, bool sessionEnded)
        {
            var first = await MayStartAsync(why, sessionEnded);
            if (first == Verdict.No) return;
            // 10.5.1: a free reading can be a gap — a device's Hue Sync reconnecting — and a start in
            // it takes the lights for good. The second reading is what decides.
            DebugLogger.Log(first == Verdict.Restart
                    ? $"[Hue] {why}: Hue Sync runs here but nobody is syncing — reading the bridge again in {ConfirmDelay.TotalSeconds:0} s before restarting it"
                    : $"[Hue] {why}: lights free — reading the bridge again in {ConfirmDelay.TotalSeconds:0} s before starting Hue Sync");
            await Task.Delay(ConfirmDelay);
            // Not sessionEnded any more: a session open by now is a new one.
            var verdict = await MayStartAsync("Confirmation", sessionEnded: false);
            if (verdict == Verdict.No) return;

            _waitLogged = "";
            _holder = null;
            string? exe = HueSyncPath();
            if (exe == null) { DebugLogger.Log("[Hue] Hue Sync not found on this PC"); SetWaiting(false); return; }
            // HueSyncStarter.exe beside it is what Hue Sync's own start with Windows runs: it starts
            // the app in the background, in the tray, without a window (Marcello, 03/11/2026).
            string starter = Path.Combine(Path.GetDirectoryName(exe)!, "HueSyncStarter.exe");
            if (File.Exists(starter)) exe = starter;
            if (verdict == Verdict.Restart)
            {
                // 10.5.1: a displaced Hue Sync does not resume by itself; started again it syncs —
                // once the bridge really takes a new stream (see RestartSpacing).
                _restarts++;
                _nextRestartUtc = DateTime.UtcNow + RestartSpacing[Math.Min(_restarts - 1, RestartSpacing.Length - 1)];
                DebugLogger.Log($"[Hue] {why}: Hue Sync runs here without syncing and the lights are free — restarting it (try {_restarts} of {MaxRestarts})");
                CloseHueSync();
                await Task.Delay(500);   // the bridge sees the old stream end before the new one asks
            }
            else
                DebugLogger.Log($"[Hue] {why}: lights free — starting Hue Sync");
            // 10.5.1: the new process is looked after like a displaced one until it syncs.
            _trackedPid = 0;
            _adoptStartedAfter = DateTime.Now;
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
            catch (Exception ex) { DebugLogger.Log($"[Hue] Could not start Hue Sync: {ex.Message}"); }
            // 10.5.1: still watched once a minute, so a Hue Sync displaced later is seen.
            SetWatch(waiting: false, timer: true);
        }

        /// <summary>10.5.1: closes Hue Sync on this PC, for a restart only (see <see cref="TryStartCoreAsync"/>).</summary>
        private static void CloseHueSync()
        {
            foreach (var p in Process.GetProcessesByName("HueSync"))
            {
                try { p.Kill(); p.WaitForExit(3000); }
                catch (Exception ex) { DebugLogger.Log($"[Hue] Could not close Hue Sync: {ex.Message}"); }
                finally { p.Dispose(); }
            }
        }

        /// <summary>10.5.1: Hue Sync's oldest process here (its id and local start time), or null.</summary>
        private static (int Pid, DateTime Started)? OldestHueSync()
        {
            (int, DateTime)? oldest = null;
            foreach (var p in Process.GetProcessesByName("HueSync"))
            {
                try { var t = p.StartTime; if (oldest == null || t < oldest.Value.Item2) oldest = (p.Id, t); }
                catch { }
                finally { p.Dispose(); }
            }
            return oldest;
        }

        /// <summary>10.5.1: the Hue Sync here synced, or another device now streams: a new episode.</summary>
        private void ResetRestarts()
        {
            _restarts = 0;
            _nextRestartUtc = DateTime.MinValue;
        }

        /// <summary>Whether Hue Sync may start now. When it may not, Hue Sync is left waiting (read
        /// again every minute), and the reason is logged once until it changes.</summary>
        private async Task<Verdict> MayStartAsync(string why, bool sessionEnded)
        {
            if (!Hold || !Paired) { SetWaiting(false); return Verdict.No; }
            // During a stream, Setup › Apps may have closed it on purpose: the session's end decides
            // (called with sessionEnded, since the session may not be closed yet at that point).
            if (!sessionEnded && SessionLogger.ActiveSessionId != null) { SetWaiting(true); return Verdict.No; }
            // 10.5.1: the masked Desktop session of a PIN unlock is kept out of the history, so it is
            // no session above — yet a client is right there, and its lights can drop for a moment.
            if (_unlockUnderWay?.Invoke() == true)
            {
                WaitFor(why, "unlock", "a PIN unlock is under way");
                return Verdict.No;
            }

            // A bridge that does not answer gets three tries, 3 s apart: right after a wake the
            // network can come up a moment after StreamTweak. 10.5.0: after them Hue Sync waits,
            // it no longer starts anyway (see below).
            var reading = await ReadAsync(force: true);
            for (int i = 0; i < 2 && reading != null && !reading.Ok && !reading.Unauthorized; i++)
            {
                await Task.Delay(3000);
                reading = await ReadAsync(force: true);
            }
            // Unpaired by the read (the key was refused): the rule has nothing to read any more.
            if (!Paired) { SetWaiting(false); return Verdict.No; }
            var hueSync = OldestHueSync();
            // The process a start or restart of ours made, once it shows: looked after until it syncs.
            if (hueSync != null && _adoptStartedAfter != DateTime.MinValue
                    && hueSync.Value.Started >= _adoptStartedAfter.AddSeconds(-2))
            {
                _trackedPid = hueSync.Value.Pid;
                _adoptStartedAfter = DateTime.MinValue;
            }
            if (reading != null && reading.Ok && Holds(reading))
            {
                _holder = reading.ActiveArea!.OwnerDevice;
                _holderSeenUtc = DateTime.UtcNow;
                // 10.5.1: a Hue Sync running here while another device streams is displaced.
                if (hueSync != null) { _trackedPid = hueSync.Value.Pid; ResetRestarts(); }
                WaitFor(why, "use:" + _holder, $"lights in use by {Describe(reading.ActiveArea)}");
                return Verdict.No;
            }
            // 10.5.0: a bridge that cannot be read keeps it waiting — once a minute it is read again.
            if (reading == null || !reading.Ok)
            {
                string err = reading?.Error ?? "";
                WaitFor(why, "unreadable:" + err, $"bridge not readable ({err})", " until it answers");
                return Verdict.No;
            }
            // 10.5.1: Hue Sync already running here. Up to 10.5.0 that ended the check, and a Hue Sync
            // displaced by a client (it does not resume) kept the lights from the host for good once
            // the client left. Now one this gate looks after (seen displaced, or started by it and not
            // yet syncing) is restarted when nobody streams at all and the device that had the lights is
            // gone (below): at once, once it has run RestartAfterRunning, then RestartSpacing apart, at
            // most MaxRestarts times. A Hue Sync paused by hand is never one of them: it is left alone.
            bool running = hueSync != null;
            if (running)
            {
                SetWatch(waiting: false, timer: true);
                var area = reading.ActiveArea;
                if (area != null)
                {
                    bool mine = string.Equals(area.OwnerDevice, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
                    // Syncing here: nothing more to look after. Another device the rule does not
                    // protect: this Hue Sync is displaced.
                    _trackedPid = mine ? 0 : hueSync!.Value.Pid;
                    ResetRestarts();
                    _waitLogged = "";
                    return Verdict.No;
                }
                if (hueSync!.Value.Pid != _trackedPid) return Verdict.No;
                if (DateTime.Now - hueSync.Value.Started < RestartAfterRunning) return Verdict.No;
                if (_restarts >= MaxRestarts)
                {
                    WaitFor(why, "gave-up", $"Hue Sync runs here without syncing after {MaxRestarts} restarts — left alone", keepWaiting: false);
                    return Verdict.No;
                }
                if (DateTime.UtcNow < _nextRestartUtc)
                {
                    WaitFor(why, "next:" + _restarts,
                            $"Hue Sync runs here without syncing — next restart in {Math.Ceiling((_nextRestartUtc - DateTime.UtcNow).TotalMinutes):0} min",
                            keepWaiting: false);
                    return Verdict.No;
                }
            }
            // 10.5.1: free, but the device that had them is still here — its Hue Sync is reconnecting.
            if (HolderStillHere(out string holder, out double heldAgo, out double contactAgo))
            {
                WaitFor(why, "holder:" + holder,
                        $"lights free, but {holder} had them {heldAgo:0} s ago and talked to this host {contactAgo:0} s ago",
                        keepWaiting: !running);
                return Verdict.No;
            }
            return running ? Verdict.Restart : Verdict.Start;
        }

        /// <summary>10.5.1: the device the rule last gave way to, seen streaming within
        /// <see cref="HolderMemory"/>, is an approved StreamLight client whose last signed command is
        /// within <see cref="HolderContact"/>. A holder without StreamLight is never "still here".</summary>
        private bool HolderStillHere(out string holder, out double heldAgo, out double contactAgo)
        {
            holder = _holder ?? "";
            heldAgo = (DateTime.UtcNow - _holderSeenUtc).TotalSeconds;
            contactAgo = double.MaxValue;
            if (_holder == null || _clients == null || DateTime.UtcNow - _holderSeenUtc > HolderMemory) return false;
            foreach (var c in _clients())
            {
                if (c.Status != "approved" || !SameDevice(_holder, c.Name)) continue;
                if (!DateTime.TryParse(c.LastSeenUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var seen)) continue;
                contactAgo = Math.Min(contactAgo, (DateTime.UtcNow - seen.ToUniversalTime()).TotalSeconds);
            }
            return contactAgo <= HolderContact.TotalSeconds;
        }

        /// <summary>Leaves Hue Sync waiting and logs why — once, until the reason changes.
        /// keepWaiting false: Hue Sync runs here, so only the minute's check goes on (10.5.1).</summary>
        private void WaitFor(string why, string key, string text, string tail = "", bool keepWaiting = true)
        {
            if (key != _waitLogged)
                DebugLogger.Log($"[Hue] {why}: {text} — Hue Sync waits{tail}");
            _waitLogged = key;
            SetWatch(waiting: keepWaiting, timer: true);
        }

        /// <summary>Whether the rule keeps Hue Sync from starting, given what the bridge reads now.</summary>
        public bool Holds(HueReading reading)
        {
            var area = reading.ActiveArea;
            if (area == null) return false;
            // Our own Hue Sync, a stream left from before a restart: nothing to give way to.
            if (string.Equals(area.OwnerDevice, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
            if (GiveWay == "any") return true;
            return SameDevice(area.OwnerDevice, _clientName?.Invoke(GiveWayClient));
        }

        private static bool SameDevice(string bridgeName, string? enrolledName)
        {
            const string prefix = "StreamLight @ ";
            if (string.IsNullOrEmpty(enrolledName) || string.IsNullOrEmpty(bridgeName)) return false;
            if (enrolledName.StartsWith(prefix, StringComparison.Ordinal)) enrolledName = enrolledName[prefix.Length..];
            return string.Equals(bridgeName.Trim(), enrolledName.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static string Describe(HueArea? a) =>
            a == null ? "nobody" : $"{(a.OwnerApp.Length > 0 ? a.OwnerApp : "an app")}{(a.OwnerDevice.Length > 0 ? " on " + a.OwnerDevice : "")} ({a.Name})";

        private void SetWaiting(bool waiting) => SetWatch(waiting, timer: waiting);

        /// <summary>10.5.1: <paramref name="waiting"/> is what the page shows while Hue Sync is not
        /// running; <paramref name="timer"/> keeps the minute's check — also while it runs, so a
        /// Hue Sync displaced later is restarted once the lights are free.</summary>
        private void SetWatch(bool waiting, bool timer)
        {
            if (timer && _waitTimer == null)
                _waitTimer = new Timer(_ => _ = TryStartAsync("Waiting"), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            else if (!timer && _waitTimer != null)
            {
                _waitTimer.Dispose();
                _waitTimer = null;
            }
            if (!timer) _waitLogged = "";
            if (Waiting != waiting) { Waiting = waiting; Changed?.Invoke(); }
        }

        // ── The bridge ──────────────────────────────────────────────────────────

        /// <summary>A reading at most 3 s old (the client asks every few seconds while its tab is up).</summary>
        public async Task<HueReading?> ReadAsync(bool force = false)
        {
            if (!Paired || _bridge == null) return null;
            if (!force && LastReading != null && DateTime.UtcNow - _readAt < TimeSpan.FromSeconds(3)) return LastReading;
            await _lock.WaitAsync();
            try
            {
                if (!force && LastReading != null && DateTime.UtcNow - _readAt < TimeSpan.FromSeconds(3)) return LastReading;
                var r = await _bridge.ReadAsync(_key!);
                // 10.1.1: the same bridge, re-issued a certificate by Signify — the new one is the pin.
                if (_bridge.RenewedCert is string renewed && renewed != ConfigService.Get("HueBridgeCert", ""))
                    ConfigService.Set("HueBridgeCert", renewed);
                // 10.5.0: a pairing older than 10.1.1 has no bridge id, and without it a re-issued
                // certificate was never taken over.
                if (ConfigService.Get("HueBridgeId", "").Length == 0 && !r.Unauthorized)
                    r = await LearnBridgeIdAsync(r);
                if (r.Unauthorized)
                {
                    DebugLogger.Log("[Hue] The bridge no longer accepts StreamTweak's key — unpaired");
                    Forget();
                }
                LastReading = r;
                _readAt = DateTime.UtcNow;
                return r;
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// 10.5.0: records the id of a bridge paired before 10.1.1 (called under the read lock).
        /// With the pin still good, the id comes through the pinned connection, checked against the
        /// certificate's name. With the pin broken, a fresh connection that accepts only a certificate
        /// from Signify reads it, with the same check — and the new certificate becomes the pin only if
        /// the bridge also still accepts StreamTweak's key, which no other bridge would.
        /// </summary>
        private async Task<HueReading> LearnBridgeIdAsync(HueReading r)
        {
            string addr = ConfigService.Get("HueBridgeAddress", "");
            if (_bridge == null || _key == null || addr.Length == 0) return r;
            if (r.Ok)
            {
                string? id = await _bridge.ReadVerifiedIdAsync();
                if (id == null) return r;
                ConfigService.Set("HueBridgeId", id);
                var cert = ConfigService.Get("HueBridgeCert", "");
                _bridge.Dispose();
                _bridge = new HueBridge(addr, cert, id);
                DebugLogger.Log($"[Hue] Bridge id {id} recorded (paired before 10.1.1)");
                return r;
            }
            if (DateTime.UtcNow - _adoptTriedAt < TimeSpan.FromMinutes(5)) return r;
            _adoptTriedAt = DateTime.UtcNow;
            using var probe = new HueBridge(addr, null);
            string? found = await probe.ReadVerifiedIdAsync();
            if (found == null || probe.PresentedCert is not string newPin) return r;
            var pr = await probe.ReadAsync(_key);
            if (!pr.Ok) return r;
            ConfigService.Set("HueBridgeId", found);
            ConfigService.Set("HueBridgeCert", newPin);
            _bridge.Dispose();
            _bridge = new HueBridge(addr, newPin, found);
            DebugLogger.Log($"[Hue] The bridge {found} presents a new certificate from Signify and still accepts StreamTweak's key — taken over as the pin (paired before 10.1.1)");
            return pr;
        }

        /// <summary>Starts the 60 s pairing. Returns OK, ERR_BUSY or ERR_NO_BRIDGE at once; the
        /// outcome goes to <see cref="PairResult"/>.</summary>
        public async Task<string> PairAsync()
        {
            if (Pairing) return "ERR_BUSY";
            // mDNS under 2 s: HUEPAIR answers inside the client's 3 s.
            string? addr = HueBridge.AddressFromHueSync() ?? await HueBridge.DiscoverAsync(TimeSpan.FromMilliseconds(1800));
            if (addr == null) { PairResult = "no_bridge"; Changed?.Invoke(); return "ERR_NO_BRIDGE"; }
            Pairing = true;
            PairResult = "";
            Changed?.Invoke();
            _ = Task.Run(async () =>
            {
                using var b = new HueBridge(addr, null);
                string? key = await b.PairAsync($"StreamTweak#{Environment.MachineName}", TimeSpan.FromSeconds(60));
                if (key != null && b.PinnedCert != null)
                {
                    ConfigService.Set("HueBridgeAddress", addr);
                    ConfigService.Set("HueBridgeCert", b.PinnedCert);
                    ConfigService.Set("HueBridgeModel", b.Model);
                    // 10.1.1: the id the certificate carries, so a re-issued one can be recognised.
                    ConfigService.Set("HueBridgeId", b.BridgeId);
                    ConfigService.Set("HueBridgeKey", Protect(key));
                    // Swapped under the read lock, so a read in flight never meets a disposed client.
                    await _lock.WaitAsync();
                    try
                    {
                        _bridge?.Dispose();
                        _bridge = new HueBridge(addr, b.PinnedCert, b.BridgeId);
                        _key = key;
                        LastReading = null;
                    }
                    finally { _lock.Release(); }
                    PairResult = "ok";
                    DebugLogger.Log($"[Hue] Paired with the bridge at {addr} ({b.Model})");
                }
                else
                {
                    PairResult = b.PairFailure.Length > 0 ? b.PairFailure : "timeout";
                    DebugLogger.Log($"[Hue] Pairing with {addr} ended: {PairResult}");
                }
                Pairing = false;
                Changed?.Invoke();
                if (PairResult == "ok") await TryStartAsync("Paired");
            });
            return "OK";
        }

        /// <summary>Forgets the key (host only). The entry stays on the bridge until removed in the Hue app.</summary>
        public void Forget()
        {
            ConfigService.Set("HueBridgeKey", "");
            ConfigService.Set("HueBridgeCert", "");
            ConfigService.Set("HueBridgeId", "");
            _key = null;
            _bridge?.Dispose();
            _bridge = null;
            LastReading = null;
            SetWaiting(false);
            Changed?.Invoke();
        }

        public void SetHold(bool on)
        {
            ConfigService.Set("HueHold", on);
            Changed?.Invoke();
            _ = on ? TryStartAsync("Rule turned on") : Task.Run(() => SetWaiting(false));
        }

        /// <summary>"any", or "this" with the device that chose it (from the bridge or the host's own page).</summary>
        public void SetGiveWay(string mode, string? clientId)
        {
            ConfigService.Set("HueGiveWay", mode == "this" ? "this" : "any");
            if (mode == "this") ConfigService.Set("HueGiveWayClient", clientId ?? "");
            Changed?.Invoke();
            _ = TryStartAsync("Rule changed");
        }

        /// <summary>One line for the page and the client: what Hue Sync on this host is doing.</summary>
        public string HostState()
        {
            bool running = HueSyncRunning();
            var area = LastReading?.ActiveArea;
            if (running && area != null && string.Equals(area.OwnerDevice, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return "syncing";
            if (running) return "running";
            return Waiting ? "waiting" : "stopped";
        }

        public static string ModelName(string model) => model switch
        {
            "BSB003" => "Hue Bridge Pro",
            "BSB002" or "BSB001" => "Hue Bridge",
            _ => "Hue bridge",
        };

        // ── HUESYNC ─────────────────────────────────────────────────────────────

        public async Task<string> BuildJsonAsync(string? clientId, bool hostManagement)
        {
            var r = await ReadAsync();
            var areas = new JsonArray();
            foreach (var a in r?.Areas ?? Array.Empty<HueArea>())
                areas.Add(new JsonObject
                {
                    ["name"] = a.Name, ["lights"] = a.Lights, ["active"] = a.Active,
                    ["app"] = a.OwnerApp, ["device"] = a.OwnerDevice,
                });
            string? me = clientId == null ? null : _clientName?.Invoke(clientId);
            return new JsonObject
            {
                ["v"] = 1,
                ["host_management"] = hostManagement,
                ["this_device"] = me ?? "",
                ["host_device"] = Environment.MachineName,
                ["installed"] = HueSyncPath() != null,
                ["state"] = HostState(),
                ["startup_task"] = HueSyncStartsWithWindows(),
                ["bridge"] = new JsonObject
                {
                    ["paired"] = Paired, ["pairing"] = Pairing, ["pair_result"] = PairResult,
                    ["readable"] = r?.Ok == true, ["model"] = ModelName(BridgeModel),
                },
                ["areas"] = areas,
                ["rules"] = new JsonObject
                {
                    ["hold"] = Hold, ["give_way"] = GiveWay,
                    ["give_way_device"] = GiveWay == "this" ? _clientName?.Invoke(GiveWayClient) ?? "" : "",
                    ["give_way_mine"] = GiveWay == "this" && clientId != null && clientId == GiveWayClient,
                },
            }.ToJsonString();
        }

        // ── DPAPI (CurrentUser), without a package ─────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob { public int cbData; public IntPtr pbData; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string? desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        private static byte[]? Dpapi(byte[] input, bool protect)
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
            var outBlob = new DataBlob();
            try
            {
                Marshal.Copy(input, 0, inBlob.pbData, input.Length);
                bool ok = protect
                    ? CryptProtectData(ref inBlob, "StreamTweak Hue", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob);
                if (!ok) return null;
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        private static string Protect(string s) =>
            Convert.ToBase64String(Dpapi(System.Text.Encoding.UTF8.GetBytes(s), true) ?? Array.Empty<byte>());

        private static string? Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return null;
            try
            {
                var plain = Dpapi(Convert.FromBase64String(b64), false);
                return plain == null || plain.Length == 0 ? null : System.Text.Encoding.UTF8.GetString(plain);
            }
            catch { return null; }
        }
    }
}
