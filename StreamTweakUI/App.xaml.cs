using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StreamTweak.Services;

namespace StreamTweak
{
    public partial class App : Application
    {
        public static MainWindow? MainWindow { get; private set; }

        // Captured in OnLaunched — all backend callbacks marshal through this.
        private DispatcherQueue _dispatcher = null!;

        // ── Tray icon ────────────────────────────────────────────────────────
        private TrayIcon? _trayIcon;
        private LinkSpeedManager?     _linkSpeed;
        // Mirrors the session state the icon already shows, so the tooltip can name it too.
        private bool                  _trayStreamingActive;
        // Keeps the tray tooltip's speed line current (see App.Tray.cs). Low-frequency.
        private DispatcherQueueTimer? _traySpeedTimer;
        // Each refresh walks every network interface (~7 ms), and this is the last thing
        // still ticking with the window hidden. The tooltip only exists while the pointer
        // rests on the tray icon, and a stream-driven speed change refreshes it directly
        // via PollForNicReconnectAsync, so a slow cadence loses nothing. Issue #7.
        private const int TRAY_SPEED_REFRESH_MS = 15_000;

        // ── Single-instance guard ────────────────────────────────────────────
        private static Mutex?      _singleInstanceMutex;
        private EventWaitHandle?   _activationEvent;
        private const string MutexName = "StreamTweak_SingleInstance_v6";
        private const string EventName = "StreamTweak_Activate_v6";

        // ── NIC / streaming state ────────────────────────────────────────────
        private string _adapterName = "Ethernet";
        private bool _isAutoSessionActive = false;     // session is being tracked
        private bool _sessionStartInProgress = false;
        private bool _bridgeRetrospectiveArmed = true; // one-shot for mid-session restart
        private List<string> _appsToRelaunch = new();

        // ── Spatial audio ────────────────────────────────────────────────────
        private readonly DolbyAudioMonitor _dolbyMonitor = new();
        private bool _isAudioMonitorEnabled = false;
        private string _audioOutputDevice = "Steam Streaming Speakers";
        private SpatialAudioFormat _audioSpatialFormat = SpatialAudioFormat.DolbyAtmos;

        // ── Stop-stream one-shot flag (set by Home button, consumed by StatsProvider) ──
        private volatile bool _stopStreamRequested;


        // ── Backend services ─────────────────────────────────────────────────
        private readonly StreamTweakBridge _bridge = new();
        private readonly HostMetricsCollector _metricsCollector = new();

        // The clipboard shared with StreamLight (8.7.0, §79). Always created; its own Enabled
        // switch (Clients page) decides whether it answers.
        private readonly ClipboardShare _clipboardShare = new();

        // The microphone shared by StreamLight (10.8.0). The default microphones it replaces are
        // kept in config.json, so they come back even after a StreamTweak that was killed.
        private readonly Mic.VirtualMicrophone _virtualMicrophone = new(
            () => Services.ConfigService.Get("MicPreviousDefaults"),
            noted => Services.ConfigService.Set("MicPreviousDefaults", noted));
        private readonly Mic.MicShare _micShare;

        // Watches for the launched game's window so the client can hold its launch curtain up
        // until the game is on screen instead of dropping the user into a reconfiguring desktop.
        private readonly LaunchWatcher _launchWatcher = new();

        // Puts our Desktop/Steam tiles back when the streaming server's own updater reinstalls
        // its defaults over them. Without it the setting stayed on and stopped doing anything.
        private HostAssetsGuard? _hostAssetsGuard;
        private readonly TelemetryAccumulator _telemetryAccumulator = new();
        private StreamingLogMonitor? _logMonitor = null;
        private SessionProcessMonitor? _sessionProcessMonitor;
        // NVIDIA Sentinel — ported NVPI DRS layer; self-detects NVAPI, null-safe on non-NVIDIA.
        private StreamTweak.Nvidia.NvidiaSentinelService? _nvidiaSentinel;

        // ── Debug mode ───────────────────────────────────────────────────────
        private bool _isDebugModeActive = false;

        // ── Inactivity timer (30 s grace period between disconnects) ─────────
        private DispatcherQueueTimer? _inactivityTimer;
        private const int INACTIVITY_TIMEOUT_MS = 30_000;

        // ── Checkpoint timer (periodic telemetry flush to disk) ───────────────
        private System.Threading.Timer? _checkpointTimer;

        // ────────────────────────────────────────────────────────────────────

        public App()
        {
            this.RequestedTheme = ApplicationTheme.Dark;
            this.InitializeComponent();

            // 10.0: what took the UI down, in debug.log. Without it a XAML failure leaves only
            // "0xc000027b in Microsoft.UI.Xaml.dll" in the event log and nothing to go on.
            this.UnhandledException += (_, e) =>
                DebugLogger.Log($"[Crash] unhandled UI exception: {e.Exception}");

            _micShare = new Mic.MicShare(_virtualMicrophone);
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();

            // ── Single-instance guard ────────────────────────────────────────
            // If another instance is already running, signal it (when launched by
            // the user) so it shows its window, then exit immediately.
            _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                bool launchedByUser = !Environment.GetCommandLineArgs()
                    .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
                if (launchedByUser)
                {
                    try
                    {
                        // Open (or create, in the unlikely race) the named event and pulse it.
                        using var evt = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
                        evt.Set();
                    }
                    catch { }
                }
                Environment.Exit(0);
                return;
            }

            // First instance: create the named event and watch for activation signals
            // from any future second-launch attempts.
            _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
            _ = Task.Run(WatchActivationRequests);

            NotificationService.Initialize();
            SessionLogger.Initialize();
            LoadConfig();

            // ── NVIDIA Sentinel ──────────────────────────────────────────────
            // Construct unconditionally; the service self-detects NVAPI and sets
            // IsNvidiaAvailable=false on AMD/Intel/no-driver (its ctor catches all
            // errors). The "NVIDIA Sentinel" sidebar item is added in MainWindow
            // only when IsNvidiaAvailable is true.
            try
            {
                _nvidiaSentinel = new StreamTweak.Nvidia.NvidiaSentinelService();
                AppStateService.Instance.NvidiaSentinel = _nvidiaSentinel;

                if (_nvidiaSentinel.IsNvidiaAvailable)
                {
                    // Persist LastRestoreAt across restarts (ISO 8601 round-trip "O").
                    _nvidiaSentinel.PersistLastRestoreCallback = at =>
                        ConfigService.Set("NvidiaLastRestoreAt", at?.ToString("O") ?? string.Empty);

                    var lastRestoreStr = ConfigService.Get("NvidiaLastRestoreAt", string.Empty);
                    if (!string.IsNullOrEmpty(lastRestoreStr)
                        && DateTime.TryParse(lastRestoreStr,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind,
                            out var lastRestoreDt))
                    {
                        _nvidiaSentinel.LoadLastRestoreAt(lastRestoreDt);
                    }

                    // Auto-restore is opt-in: default false. It only ever acts when the
                    // user has captured a snapshot AND armed the toggle in the UI.
                    if (ConfigService.GetBool("NvidiaAutoRestore", false))
                        _nvidiaSentinel.SetAutoRestoreEnabled(true);
                }
            }
            catch { _nvidiaSentinel = null; }

            // In Priority mode the logon task holds an absolute path to this exe; a reinstall to
            // another folder would leave it launching something that is not there. Off the
            // startup thread — it is a COM round-trip, and a feature about starting sooner has
            // no business adding milliseconds to the start.
            _ = Task.Run(StartupModeManager.SyncTaskExePath);

            // ⚠️ The window and the tray icon are built LOWER DOWN, after the bridge is
            // listening — see the block below `_bridge.LockStateProvider`. Do not move them
            // back up here: measured on a cold boot in Priority mode (05/09/2026), building
            // MainWindow costs most of a ~3,9 s stretch that the bridge used to wait behind,
            // and under --minimized that window is never even shown. Nothing between here and
            // there touches the window or the tray.

            // Spatial audio
            _dolbyMonitor.StatusChanged += OnDolbyStatusChanged;
            StartDolbyMonitor();

            // Log monitor (auto-streaming detection)
            StartAutoStreamingMonitor();

            // Link speed. Everything that touches the adapter lives here; the client drives it
            // over SETSPEED before connecting, because the server log reports a session only
            // once it already exists — far too late to renegotiate a link.
            _linkSpeed = new LinkSpeedManager(new ConfigLinkSpeedStore());
            // Independent of the log-derived SessionActive flag, which a server that never logs a
            // disconnect leaves stuck at false while it is still streaming.
            _linkSpeed.LiveSessionProbe = LogParser.HasActiveMoonlightSession;
            _linkSpeed.Notify  += (title, body) => _dispatcher.TryEnqueue(() => NotificationService.Show(title, body));
            _linkSpeed.Changed += () => _dispatcher.TryEnqueue(() =>
            {
                AppStateService.Instance.RaiseLinkSpeedChanged();
                // The tray's "Speed: …" label would otherwise sit stale until its 4 s timer.
                _ = PollForNicReconnectAsync();
            });
            AppStateService.Instance.LinkSpeed = _linkSpeed;
            _linkSpeed.RecoverAtStartup();

            // TCP bridge (StreamLight → StreamTweak commands)
            _bridge.LinkSpeed            = _linkSpeed;
            _bridge.RestoreRequested    += OnBridgeRestoreRequested;
            _bridge.ShutdownRequested   += OnBridgeShutdownRequested;
            _bridge.PowerRequested      += OnBridgePowerRequested;
            _bridge.SessionDataReceived += OnSessionDataReceived;

            // Bridge authentication (7.2.0): mandatory. Only StreamLight clients the
            // user has approved on this host may issue commands; the ability to turn
            // authentication off was removed (the previous BridgeRequireAuth toggle).
            // Configured before Start() so the very first incoming connection is gated.
            var bridgeAuth = new BridgeAuthService();
            AppStateService.Instance.BridgeAuth = bridgeAuth;
            _bridge.AuthService = bridgeAuth;
            _bridge.RequireAuth = true;
            _bridge.Clipboard   = _clipboardShare;
            _bridge.Microphone  = _micShare;
            AppStateService.Instance.MicShare          = _micShare;
            AppStateService.Instance.VirtualMicrophone = _virtualMicrophone;
            _micShare.Changed += () => _dispatcher.TryEnqueue(RefreshTrayTooltip);
            // The log or the server's sockets: a client asks the moment it is connected, when the
            // start line may not have been read yet. Never for the session behind a PIN unlock.
            _micShare.StreamIsLive = () => !UnlockUnderWay()
                && (_linkSpeed?.SessionActive == true || LogParser.HasActiveStreamSockets());
            bridgeAuth.ClientsChanged += StopMicrophoneOfRevokedClient;
            _ = Task.Run(async () =>
            {
                // After an abrupt end. For a minute: at sign-in Windows' audio, or a headset, may still be
                // on its way. Never under a microphone in use, or opening: VirtualMicrophone sees to it.
                for (int i = 0; i < 6; i++)
                {
                    _virtualMicrophone.RestoreLeftOverDefaults();
                    if (Services.ConfigService.Get("MicPreviousDefaults").Length == 0) return;
                    await Task.Delay(10_000);
                }
            });
            bridgeAuth.ApprovalRequested += client =>
                _dispatcher.TryEnqueue(() => MainWindow?.ShowBridgeApproval(client));

            _bridge.Start();
            _bridge.StatusProvider     = () => { var (mbps, ok) = GetCurrentSpeed(); return ok ? mbps.ToString() : "UNKNOWN"; };
            _bridge.StatsProvider      = () =>
            {
                string json = _metricsCollector.GetLatestSample().ToJson();
                if (_stopStreamRequested)
                {
                    _stopStreamRequested = false;   // one-shot: consume immediately
                    json = json.TrimEnd('}') + ",\"stop\":1}";
                }
                // The clipboard's sequence number: StreamLight asks CLIPGET when it moves, so the
                // host never has to push. Absent when sharing is off.
                if (ClipboardShare.Enabled)
                    json = json.TrimEnd('}') + $",\"clip\":{ClipboardShare.SequenceNumber}}}";
                // Whose microphone is in use (10.8.0): a client that no longer reads its own session here
                // stops sending and says so.
                json = json.TrimEnd('}') + $",\"mic\":\"{_micShare.SessionId}\"}}";
                // System RAM (10.0.0), for the Dashboard of StreamLight 8.0's host section. Read per
                // request — one call — so it is current without anything sampling it in between.
                var (ramUsed, ramTotal) = SystemMemory.Read();
                json = json.TrimEnd('}') + $",\"ram_used\":{ramUsed},\"ram_total\":{ramTotal}}}";
                return json;
            };
            _bridge.GameStateProvider  = () => _launchWatcher.ToJson();
            _bridge.GameAliveProvider  = () => _launchWatcher.GameAliveJson();
            _bridge.LastSessionProvider = () => LastSessionReport.BuildJson();
            _bridge.AppStoresProvider  = () => GameLibraryState.Current.ToAppStoresJson();
            _bridge.TailscaleProvider  = () =>
            {
                var (detected, ip) = TailscaleDetector.Detect();
                return detected && !string.IsNullOrEmpty(ip) && ip != "IP unknown" ? ip : "NOT_DETECTED";
            };
            _bridge.UpdateStateProvider = () => WindowsUpdateState.ToJson();
            _bridge.LockStateProvider   = () => LockState.ToJson();
            _bridge.KeyboardToggler     = TouchKeyboard.ToggleAsync;
            _bridge.PowerCapsProvider   = () => HostPowerCapabilities.ToJson(_linkSpeed?.AdapterName);
            // StreamLight 8.0's host section (10.0.0) — App.HostSection.cs.
            RegisterHostSection();
            // 10.1.0: Hue Sync started only while the lights are free (Services/HueSyncGate.cs).
            // 10.5.1: also who talks to this host and whether a PIN unlock is under way.
            HueSyncGate.Instance.Start(id => bridgeAuth.GetClientName(id), () => bridgeAuth.GetClients(), UnlockUnderWay);

            // Status's first read runs while the window is built, so the page opens full (10.0.0).
            ViewModels.StatusViewModel.Prewarm();

            // ── UI: window + tray ────────────────────────────────────────────
            // Deliberately here, AFTER the bridge is listening and its providers are wired.
            // A client that woke this host by WOL is waiting on port 47998, not on our window,
            // and building the window is the single most expensive thing in startup: the pages
            // are constructed and navigated by its own ctor, and under --minimized it is never
            // shown at all. Nothing above this point touches MainWindow or the tray —
            // `_trayIcon` is null-guarded at every use, and the one MainWindow reference
            // (bridgeAuth.ApprovalRequested) is null-conditional inside a dispatcher callback,
            // which cannot run before this method returns. Even if it somehow did, the client
            // is already stored as Pending by BridgeAuthService and is approvable from the
            // Clients page, so nothing is lost.
            //
            // ⚠️ This ordering is DELIBERATELY unconditional — it is not gated on --minimized,
            // and that is a decision, not an oversight. Gating it would give a manual launch its
            // window back a fraction sooner, but the block that now precedes the window measured
            // 0,12 s on a cold boot (Dolby at 22.273 → bridge listening at 22.395, 05/09/2026)
            // and less on a warm machine. Not worth a second init path to keep in step forever.
            //
            // When launched at Windows login the exe is invoked with --minimized: skip
            // Activate() so the window never appears. The tray icon is the entry point.
            bool startMinimized = Environment.GetCommandLineArgs()
                .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

            MainWindow = new MainWindow();
            // Set before Activate(): the pages are constructed and navigated by the window's
            // own ctor, so their timers consult this on the way up. Under --minimized the
            // window is never shown, and nothing on it should be polling.
            AppStateService.Instance.SetMainWindowVisible(!startMinimized);
            // ShowMainWindow, not a bare Activate(): it brings the window up maximized when it
            // was maximized at the last run.
            if (!startMinimized)
                ShowMainWindow();
            SetupTrayIcon();
            // Startup marker, kept on purpose. The gap between "StreamTweakBridge listening"
            // and this line is the cost of building the window and the tray — measured 0,58 s
            // and 0,36 s on two cold boots (05/09/2026), which is what settled the question of
            // deferring MainWindow entirely under --minimized: not worth it. One line per
            // launch; leave it, it is the only handle on this part of startup.
            DebugLogger.Log("[Startup] UI ready (window + tray)");

            // GitHub releases poll — populates AppStateService.UpdateAvailable
            // so the sidebar and Settings can surface "update available" indicators.
            // Fire-and-forget: silent on network failure, no UI blocking.
            _ = AppStateService.Instance.CheckForUpdatesAsync();

            // Covers of past sessions' games that left the cache and the library: fetched again
            // 30 s after startup, one at a time (10.0.4, §95.9). Nothing to do when none is missing.
            _ = CoverRecovery.SweepAsync();

            // The tile guard. Enabled state comes from config rather than from the backup files
            // still sitting in the assets folder: an updater that wipes the folder would take
            // those with it, and the guard would then quietly stop guarding.
            _hostAssetsGuard = new HostAssetsGuard(
                Path.Combine(AppContext.BaseDirectory, "Resources"),
                () => HostAssetsManager.GetAssetsDirectory(LogParser.FindStreamingAppInfo()),
                (dir, desktopSrc, steamSrc) => HostAssetsManager.SwapAsync(dir, desktopSrc, steamSrc))
            {
                EnabledProvider = () => ConfigService.GetBool("HostTilesApplied")
            };
            AppStateService.Instance.HostAssetsGuard = _hostAssetsGuard;
            _hostAssetsGuard.Start();
            _bridge.UnlockSessionMarked += OnBridgeUnlockSessionMarked;

            // Remote "Update host" — relay scan/install/poll to the LocalSystem service,
            // which drives Windows Update Agent. UPDATE_NOW reboots, so the bridge only
            // raises UpdateInstallRequested for a verified-authenticated command.
            _bridge.UpdateCheckRequested   += () => SpeedChanger.StartUpdateCheck();
            _bridge.UpdateInstallRequested += scope => SpeedChanger.StartUpdateInstall(scope);
            _bridge.UpdateProgressProvider  = () => SpeedChanger.GetUpdateProgress();

            // Wire AppStateService action delegates
            AppStateService.Instance.RequestStopStreamAction   = () => _stopStreamRequested = true;
            AppStateService.Instance.StartDebugModeAction      = StartDebugSession;
            AppStateService.Instance.StopDebugModeAction       = () => { StopDebugSession(); return Task.CompletedTask; };

            // Audio live-update actions: called by AudioViewModel when the user
            // changes device/format/enabled in the Audio tab — no restart required.
            AppStateService.Instance.SetAudioMonitorEnabledAction = enabled =>
            {
                _isAudioMonitorEnabled = enabled;
                if (enabled)
                {
                    StartDolbyMonitor();
                    StartAutoStreamingMonitor();
                }
                else
                {
                    _dolbyMonitor.Disable();
                }
                AppStateService.Instance.RaiseSettingsChanged();
            };
            AppStateService.Instance.SetAudioDeviceAction = device =>
            {
                _audioOutputDevice             = device;
                _dolbyMonitor.TargetDeviceName = device;
                AppStateService.Instance.CurrentAudioDeviceName = device;
            };
            AppStateService.Instance.SetAudioFormatAction = fmt =>
            {
                _audioSpatialFormat        = fmt;
                _dolbyMonitor.SpatialFormat = fmt;
                AppStateService.Instance.RaiseSettingsChanged();
            };

            // Manual spatial-audio control (Audio tab buttons).
            // Both actions run on a background thread to match the threading context of
            // TryEnableSpatialAudioAsync and are fully independent from the auto monitor.
            AppStateService.Instance.ActivateSpatialAudioNowAction =
                () => Task.Run(() => _dolbyMonitor.ForceActivateAsync());

            AppStateService.Instance.DeactivateSpatialAudioAction = async () =>
            {
                string result = await Task.Run(() => _dolbyMonitor.ForceDeactivateAsync());
                if (string.IsNullOrEmpty(result))
                    _dolbyMonitor.OnStreamingStopped(); // cancel any pending auto-activation
                return result;
            };

            // Auto-sync game library if enabled.
            // After completion, raise SettingsChanged so HomeViewModel refreshes
            // the "last sync" tile with the timestamp just written by the sync.
            _ = Task.Run(async () =>
            {
                if (GameLibraryState.Current.SyncEnabled)
                {
                    await GameLibraryService.PerformSyncAsync();
                    _dispatcher.TryEnqueue(AppStateService.Instance.RaiseSettingsChanged);
                }
            });

            // Windows session-end cleanup
            Microsoft.Win32.SystemEvents.SessionEnding += OnSystemSessionEnding;
            RegisterPowerTrace(OnPowerTransition);
        }

        // ── Single-instance activation watcher ───────────────────────────────

        /// <summary>
        /// Background thread: blocks on the named event. When a second launch signals it
        /// (because the user relaunched the exe while it was already running), bring the
        /// main window to the foreground on the UI thread.
        /// </summary>
        private void WatchActivationRequests()
        {
            while (true)
            {
                // Capture reference atomically — prevents NullReferenceException if
                // Cleanup() sets _activationEvent to null between the null check and WaitOne().
                var ev = _activationEvent;
                if (ev == null) return;
                try { ev.WaitOne(); }
                catch (ObjectDisposedException) { return; } // handle disposed during shutdown
                if (_activationEvent == null) return;       // disposed while waiting — skip ShowMainWindow
                _dispatcher?.TryEnqueue(ShowMainWindow);
            }
        }

        // ── Config ───────────────────────────────────────────────────────────

        private void LoadConfig()
        {
            _adapterName            = ConfigService.Get("NetworkAdapterName", "Ethernet");
            _isAudioMonitorEnabled  = ConfigService.GetBool("AudioMonitorEnabled", false);
            _audioOutputDevice      = ConfigService.Get("AudioOutputDevice", "Steam Streaming Speakers");
            string fmt              = ConfigService.Get("AudioSpatialFormat", "DolbyAtmos");
            _audioSpatialFormat     = fmt == "WindowsSonic" ? SpatialAudioFormat.WindowsSonic : SpatialAudioFormat.DolbyAtmos;

            _dolbyMonitor.TargetDeviceName = _audioOutputDevice;
            _dolbyMonitor.SpatialFormat    = _audioSpatialFormat;
            AppStateService.Instance.CurrentAudioDeviceName = _audioOutputDevice;
        }

        // ── Public API (called by ViewModels / tray menu handlers) ───────────

        public void ShowMainWindow()
        {
            if (MainWindow == null) return;
            // Shown first, in the state it had: Activate() on a hidden window shows it as a
            // normal window, and a window that was maximized came back un-maximized.
            MainWindow.BringToFront();
            MainWindow.Activate();
        }

        public void ExitApp()
        {
            Cleanup();
            _trayIcon?.Dispose();
            // Environment.Exit is the only reliable way to terminate a WinUI 3
            // unpackaged process: Application.Exit() may not flush the message pump,
            // and MainWindow.Close() is intercepted by the hide-instead-of-close handler.
            Environment.Exit(0);
        }

        /// <summary>Updates the tray icon and the tooltip's session line.</summary>
        public void UpdateTrayStreamingState(bool isActive)
        {
            _trayStreamingActive = isActive;
            RefreshTrayTooltip();
            SetTrayIcon(isActive);
        }

        private void SetTrayIcon(bool sessionActive)
        {
            if (_trayIcon == null) return;
            string name     = sessionActive ? "streammodeok.ico" : "streammodeko.ico";
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Resources", name);
            // The 32-pixel image, as before 9.2.4 (System.Drawing.Icon(path, 32, 32) handed to
            // H.NotifyIcon); the shell scales it to the tray's size for the display's DPI.
            _trayIcon.SetIcon(iconPath, 32);
        }

        // ── NIC helpers ──────────────────────────────────────────────────────

        private (long mbps, bool connected) GetCurrentSpeed()
        {
            var ni = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Name.Equals(_adapterName, StringComparison.OrdinalIgnoreCase));
            return ni?.OperationalStatus == OperationalStatus.Up
                ? (ni.Speed / 1_000_000, true)
                : (0, false);
        }

        // ── TCP Bridge handlers ───────────────────────────────────────────────

        // The client stopped the session deliberately (quit the app / the Desktop tile), as opposed
        // to merely disconnecting. That is the one case where the host can be certain the user has
        // finished, so the link goes back immediately instead of parking — and it is the only way
        // to know it for a Desktop session, which has no process to watch.
        private void OnBridgeRestoreRequested()
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_isAutoSessionActive)
                    _ = HandleAutoStreamStop("User");

                _linkSpeed?.RestoreNow("the client stopped the session");
            });
        }

        // An approved StreamLight client asked the host to power off (Power → Host/Both).
        // The bridge only raises this for a verified-authenticated SHUTDOWN, so no further
        // auth check is needed here. Runs in the interactive UI process, which already
        // holds SeShutdownPrivilege — no service/pipe round-trip required.
        private void OnBridgeShutdownRequested(bool installUpdates)
        {
            _dispatcher.TryEnqueue(() =>
            {
                try
                {
                    // No on-screen toast here: the host is typically unattended for a
                    // remote power-off, and the shutdown tears down the notification
                    // shell, so a toast would race it. DebugLogger is the trace.
                    DebugLogger.Log($"[Bridge] {(installUpdates ? "SHUTDOWN_UPDATE" : "SHUTDOWN")} requested by approved client — powering off host");

                    _micShare.Stop("the host powers off");
                    EndSessionForPowerAction("Host Shutdown");
                    ShutdownHost(installUpdates);
                }
                catch (Exception ex) { DebugLogger.Log($"[Bridge] OnBridgeShutdownRequested failed: {ex}"); }
            });
        }

        // Best-effort: close out any active session so it is not left dangling.
        private void EndSessionForPowerAction(string reason)
        {
            if (!_isAutoSessionActive) return;
            FinalizeSessionTelemetry();
            StopCheckpointTimer();
            var games = _sessionProcessMonitor?.GetDetectedGames();
            SessionLogger.EndSession(reason, games);
        }

        // POWER <mode> [UPDATE] from an approved client (8.6.0). The bridge has already checked
        // the signature, that this machine supports the mode, and written OK back.
        private void OnBridgePowerRequested(string mode, bool installUpdates)
        {
            _dispatcher.TryEnqueue(() =>
            {
                try
                {
                    DebugLogger.Log($"[Bridge] POWER {mode}{(installUpdates ? " + updates" : "")} requested by approved client");
                    _micShare.Stop($"the host is asked to {mode}");
                    switch (mode)
                    {
                        case HostPowerCapabilities.Shutdown:
                            EndSessionForPowerAction("Host Shutdown");
                            ShutdownHost(installUpdates);
                            break;

                        case HostPowerCapabilities.Restart:
                            EndSessionForPowerAction("Host Restart");
                            RestartHost(installUpdates);
                            break;

                        case HostPowerCapabilities.Sleep:
                        case HostPowerCapabilities.Hibernate:
                        {
                            bool hibernate = mode == HostPowerCapabilities.Hibernate;
                            EndSessionForPowerAction(hibernate ? "Host Hibernate" : "Host Sleep");
                            // Off the UI thread: the restore takes seconds (link down, link up,
                            // settle) and SetSuspendState only returns once the machine resumes.
                            var link = _linkSpeed;
                            _ = Task.Run(async () =>
                            {
                                if (link != null && link.IsSwitched)
                                {
                                    bool restored = await link.RestoreBeforeSuspendAsync(TimeSpan.FromSeconds(40));
                                    DebugLogger.Log($"[Power] link {(restored ? "restored" : "NOT restored")} before {mode}");
                                }
                                SuspendHost(hibernate);
                            });
                            break;
                        }
                    }
                }
                catch (Exception ex) { DebugLogger.Log($"[Bridge] OnBridgePowerRequested failed: {ex}"); }
            });
        }

        // Suspend / resume trace (8.6.0). Nothing in StreamTweak reacted to a resume before
        // remote sleep existed, and nothing is changed on resume yet: this records what state
        // the bridge and the link come back in, so a sleep cycle can be read in debug.log
        // instead of guessed.
        // ⚠️ Fed by PowerRegisterSuspendResumeNotification (App.Power.cs), not by
        // SystemEvents.PowerModeChanged: that one was wired first and never fired in this
        // WinUI process — the first real sleep on 19/09/2026 left no trace at all.
        private void OnPowerTransition(string what)
        {
            DebugLogger.Log($"[Power] {what}: link switched {_linkSpeed?.IsSwitched}, "
                          + $"link state {_linkSpeed?.State}, {_linkSpeed?.CurrentMbps} Mbps, "
                          + $"session active {_isAutoSessionActive}");
            if (what == "Suspend") { _micShare.Stop("the host sleeps"); return; }
            // The adapter is usually still down at the resume notification: log it again once
            // it has had time to renegotiate.
            _ = Task.Run(async () =>
            {
                await Task.Delay(15_000);
                DebugLogger.Log($"[Power] 15 s after resume: {_linkSpeed?.CurrentMbps} Mbps, "
                              + $"lock state {LockState.ToJson()}");
            });
        }

        private void OnSessionDataReceived(ClientBatch batch, string? clientId)
        {
            try
            {
                // 10.0.0: who is streaming, for the host section's "Streaming now" line and for
                // the session history ("this device / all").
                NoteSessionClient(clientId);

                if (SessionLogger.ActiveSessionId == null)
                {
                    // Move the entire one-shot logic onto the UI thread to avoid a race
                    // where two concurrent SESSIONDATA batches both see _bridgeRetrospectiveArmed=true
                    // before either resets it, potentially launching two parallel sessions.
                    _dispatcher.TryEnqueue(() =>
                    {
                        // 10.5.1: a start held at startup in case it was a PIN unlock. An unlock
                        // session sends no telemetry, so this one is real: take it on now, once.
                        if (_deferredRetroStart != null)
                        {
                            _bridgeRetrospectiveArmed = false;
                            TakeOnDeferredRetroStart("telemetry from the client: a real stream — taking it on now");
                            return;
                        }

                        if (_bridgeRetrospectiveArmed
                            && !_isAutoSessionActive
                            && !_sessionStartInProgress)
                        {
                            _bridgeRetrospectiveArmed = false; // one-shot, safe on UI thread
                            _dolbyMonitor.OnStreamingStarted(isRetrospective: true);
                            _ = HandleAutoStreamStart(retrospective: true);
                        }
                    });
                    return;
                }

                // Client heartbeat: a session is active and the client is still sending data.
                // Arms/refreshes the watchdog that ends the session if this telemetry goes
                // silent (client gone) even when the server never logs a disconnect.
                //
                // This method runs on the bridge's TCP thread (see the TryEnqueue above), but a
                // DispatcherQueueTimer must be created and started on its dispatcher thread —
                // doing it here left the watchdog silently never ticking. The null check just
                // avoids queueing work every second; EnsureHeartbeatWatchdog re-checks on the
                // UI thread, where it is the only writer, so a racy read here is harmless.
                _lastSessionDataUtc = DateTime.UtcNow;
                if (_heartbeatWatchdog == null)
                    _dispatcher.TryEnqueue(EnsureHeartbeatWatchdog);

                var hostSample = _metricsCollector.GetLatestSample();
                _telemetryAccumulator.AddBatch(batch, hostSample);

            }
            catch (Exception ex) { DebugLogger.Log($"[Bridge] OnSessionDataReceived failed: {ex}"); }
        }

        // ── Spatial audio ─────────────────────────────────────────────────────

        private void StartDolbyMonitor()
        {
            if (!_isAudioMonitorEnabled || _dolbyMonitor.IsEnabled) return;
            _dolbyMonitor.TargetDeviceName = _audioOutputDevice;
            _dolbyMonitor.SpatialFormat    = _audioSpatialFormat;
            _dolbyMonitor.Enable();
        }

        private void OnDolbyStatusChanged(string status)
        {
            DebugLogger.Log($"[Dolby] {status}");
            AppStateService.Instance.RaiseSpatialAudioStatus(status);
        }

        // ── Cleanup ───────────────────────────────────────────────────────────

        private void Cleanup()
        {
            if (_isAutoSessionActive)
            {
                // Collect detected games BEFORE ending the session — mirrors OnSystemSessionEnding.
                // Closing StreamTweak mid-session used to record GamesDetected=null even with the
                // monitor running all along, which also made the session look game-less to the
                // "only record sessions with a game" rule.
                List<string>? detectedGames = null;
                if (_sessionProcessMonitor != null)
                {
                    detectedGames = _sessionProcessMonitor.GetDetectedGames();
                    _sessionProcessMonitor.Dispose();
                    _sessionProcessMonitor = null;
                }
                FinalizeSessionTelemetry();
                StopCheckpointTimer();
                SessionLogger.EndSession("App Closed", detectedGames);
            }
            try
            {
                _bridge.RestoreRequested     -= OnBridgeRestoreRequested;
                _bridge.ShutdownRequested    -= OnBridgeShutdownRequested;
                _bridge.PowerRequested       -= OnBridgePowerRequested;
                _bridge.SessionDataReceived  -= OnSessionDataReceived;
                _bridge.UnlockSessionMarked  -= OnBridgeUnlockSessionMarked;
                _bridge.Dispose();
            }
            catch { }
            // After the bridge: no CLIPSET can arrive while a password we hold is being cleared.
            try { _clipboardShare.Dispose(); } catch { }
            try { _micShare.Dispose(); } catch { }
            _traySpeedTimer?.Stop();
            _traySpeedTimer = null;
            _metricsCollector.Dispose();
            StopLogMonitorForced();
            _dolbyMonitor.Disable();
            try { _nvidiaSentinel?.Dispose(); } catch { }
            _nvidiaSentinel = null;
            Microsoft.Win32.SystemEvents.SessionEnding -= OnSystemSessionEnding;
            UnregisterPowerTrace();

            // Release single-instance resources so the watcher thread can exit cleanly.
            _activationEvent?.Set();   // unblocks WatchActivationRequests if waiting
            _activationEvent?.Dispose();
            _activationEvent = null;
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }

        // An approval taken back while that device's microphone is in use, or opening (10.8.0).
        private void StopMicrophoneOfRevokedClient()
        {
            if (_bridge.AuthService is not { } auth) return;
            var approved = auth.GetClients().Where(c => c.Status == "approved").Select(c => c.UniqueId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _micShare.StopRevoked(approved.Contains);
        }

        private void OnSystemSessionEnding(object sender, Microsoft.Win32.SessionEndingEventArgs e)
        {
            try { _micShare.Stop("Windows is closing"); } catch { }
            if (_isAutoSessionActive)
            {
                // Collect detected games BEFORE ending the session — mirrors HandleAutoStreamStop.
                // Previously this called EndSession without gamesDetected, so sessions that
                // ended via host shutdown always had GamesDetected=null (monitor never ran)
                // even though the process monitor was active throughout the session.
                List<string>? detectedGames = null;
                if (_sessionProcessMonitor != null)
                {
                    detectedGames = _sessionProcessMonitor.GetDetectedGames();
                    _sessionProcessMonitor.Dispose();
                    _sessionProcessMonitor = null;
                }
                FinalizeSessionTelemetry();
                StopCheckpointTimer();
                SessionLogger.EndSession("Host Shutdown", detectedGames);
            }
        }

    }
}
