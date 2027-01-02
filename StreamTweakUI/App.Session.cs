using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.UI.Dispatching;
using StreamTweak.Services;

namespace StreamTweak
{
    // Streaming-session lifecycle: telemetry finalize/checkpoint, the auto-streaming log
    // monitor, manual/auto session start & stop, the debug session, and the inactivity
    // timer. Split out of App.xaml.cs; operates on the session fields declared there.
    public partial class App
    {
        // ── Session telemetry ────────────────────────────────────────────────

        private void FinalizeSessionTelemetry()
        {
            try
            {
                string? sid = SessionLogger.ActiveSessionId;
                if (sid == null) return;
                var (stats, rtt, drops, bitrate, decode, hostLat) = _telemetryAccumulator.Finalize();
                var (hostGpu, hostEnc, hostCpu) = _telemetryAccumulator.GetHostSeries();
                var (hostPower, hostPowerLimit, hostGpuTemp, hostPowerCapped) = _telemetryAccumulator.GetHostPowerSeries();
                if (stats.SampleCount >= 2)
                {
                    var grade = QualityGradeCalculator.Evaluate(stats, _telemetryAccumulator.TargetFps);
                    SessionLogger.UpdateSessionTelemetry(sid, stats, grade, rtt, drops, bitrate, decode, hostLat,
                        hostGpu, hostEnc, hostCpu, hostPower, hostPowerLimit, hostGpuTemp, hostPowerCapped);
                }
                _telemetryAccumulator.Reset();
            }
            catch (Exception ex) { DebugLogger.Log($"[Session] FinalizeSessionTelemetry failed: {ex}"); }
        }

        // ── Periodic telemetry checkpoint ────────────────────────────────────

        /// <summary>
        /// Starts a timer that writes the checkpoint every 30 s.
        /// Call immediately after <see cref="SessionLogger.StartSession"/>.
        /// </summary>
        private void StartCheckpointTimer()
        {
            string? sessionId = SessionLogger.ActiveSessionId;
            if (sessionId == null) return;
            _checkpointTimer?.Dispose();
            _checkpointTimer = new System.Threading.Timer(
                _ => WriteCheckpoint(sessionId),
                state: null,
                dueTime:  TimeSpan.FromSeconds(30),
                period:   TimeSpan.FromSeconds(30));
        }

        /// <summary>
        /// Serializes the current accumulator snapshot to disk atomically.
        /// Called from the timer's thread pool — does not touch the UI thread.
        /// </summary>
        private void WriteCheckpoint(string sessionId)
        {
            try
            {
                var (stats, rtt, drops, bitrate, decode, hostLat) = _telemetryAccumulator.Finalize();
                var (hostGpu, hostEnc, hostCpu) = _telemetryAccumulator.GetHostSeries();
                var (hostPower, hostPowerLimit, hostGpuTemp, hostPowerCapped) = _telemetryAccumulator.GetHostPowerSeries();

                // Snapshot detected games BEFORE the SampleCount guard.
                // A retrospective session (StreamTweak started mid-stream with no prior
                // telemetry) or a desktop session (no StreamLight connected) may have
                // SampleCount < 2 but still have games detected by the process monitor.
                // Previously the early return on SampleCount < 2 also skipped this
                // snapshot, so if the host was shut down the checkpoint was never written
                // and Initialize() would recover the session with no game data.
                var detectedGames = _sessionProcessMonitor?.GetDetectedGames();

                bool hasTelemetry = stats.SampleCount >= 2;
                bool hasGames     = detectedGames is { Count: > 0 };

                // Nothing useful to persist — skip this tick.
                if (!hasTelemetry && !hasGames) return;

                var grade = hasTelemetry
                    ? QualityGradeCalculator.Evaluate(stats, _telemetryAccumulator.TargetFps)
                    : QualityGrade.NoData;

                var cp = new TelemetryCheckpoint
                {
                    SessionId     = sessionId,
                    Timestamp     = DateTime.Now,
                    Stats         = stats,      // SampleCount may be 0; Initialize() checks before using
                    Grade         = (int)grade,
                    RttSeries     = rtt,
                    DropsSeries   = drops,
                    BitrateSeries = bitrate,
                    DecodeSeries  = decode,
                    HostLatencySeries = hostLat,
                    HostGpuSeries = hostGpu,
                    HostEncSeries = hostEnc,
                    HostCpuSeries = hostCpu,
                    HostPowerSeries      = hostPower,
                    HostPowerLimitSeries = hostPowerLimit,
                    HostGpuTempSeries    = hostGpuTemp,
                    HostPowerCappedSeries = hostPowerCapped,
                    GamesDetected = hasGames ? detectedGames : null,
                    StreamSpans   = SessionLogger.SnapshotStreamSpans() ?? [],
                };

                // Scrittura atomica: .tmp → File.Move overwrite per evitare file corrotti.
                string tmp = SessionLogger.CheckpointPath + ".tmp";
                System.IO.File.WriteAllText(tmp,
                    System.Text.Json.JsonSerializer.Serialize(cp));
                System.IO.File.Move(tmp, SessionLogger.CheckpointPath, overwrite: true);
            }
            catch (Exception ex) { DebugLogger.Log($"[Session] WriteCheckpoint failed: {ex}"); }
        }

        /// <summary>
        /// Stops the timer and deletes the checkpoint file.
        /// Call after <see cref="FinalizeSessionTelemetry"/> + <see cref="SessionLogger.EndSession"/>
        /// to prevent a stale checkpoint from being read on the next startup.
        /// </summary>
        private void StopCheckpointTimer()
        {
            _checkpointTimer?.Dispose();
            _checkpointTimer = null;
            try { System.IO.File.Delete(SessionLogger.CheckpointPath); } catch { }
        }

        // ── Auto streaming monitor (log watcher) ─────────────────────────────

        /// <summary>
        /// Starts the streaming-server log watcher. Unconditional since 8.1.0.
        /// <para>It used to be gated on "Auto Streaming" (the link-speed auto-switch) or spatial
        /// audio, which made sense when those were the only things it fed. It is now the app's
        /// only way to know a session exists at all — sessions, telemetry, spatial audio and
        /// played-game capture all hang off it — so gating it on a link-speed setting that no
        /// longer exists would have silently switched off session history for anyone who had
        /// that toggle off.</para>
        /// </summary>
        private void StartAutoStreamingMonitor()
        {
            if (_logMonitor != null) return;
            try
            {
                _logMonitor = new StreamingLogMonitor();
                _logMonitor.StreamingEventDetected += LogMonitor_StreamingEventDetected;
                _logMonitor.GameLaunchDetected += OnGameLaunchDetected;
                _logMonitor.AppLaunchDetected += _launchWatcher.OnAppLaunched;
                _logMonitor.StreamingEventDetected += LaunchWatcher_StreamingEvent;
                _logMonitor.StreamingEventDetected += Sentinel_StreamingEvent;
                _logMonitor.EncoderDetected += OnEncoderDetected;
                _logMonitor.StartMonitoring();
            }
            catch { }
        }

        // Straight from the log reader's thread, not through the session handler: that one is
        // gated on debug mode and auto-session state, and LaunchWatcher must see every stream
        // start, the ones inside a grace period included (LaunchWatcher.OnStreamStarted).
        private void LaunchWatcher_StreamingEvent(object? sender, StreamingLogMonitor.StreamingEventArgs e)
        {
            if (e.Event == LogParser.StreamingEvent.StreamStarted && !e.IsRetrospective)
                _launchWatcher.OnStreamStarted();
        }

        // Same raw feed, for the same reason: NVIDIA Sentinel must sleep through every stream —
        // a PIN-unlock one and a stream outside an auto session included — because the server
        // changes the driver profile for each of them (frame limiter V-Sync, §94).
        private void Sentinel_StreamingEvent(object? sender, StreamingLogMonitor.StreamingEventArgs e)
        {
            if (e.Event == LogParser.StreamingEvent.StreamStarted)
                _nvidiaSentinel?.SetStreamActive(true);
            else if (e.Event == LogParser.StreamingEvent.StreamStopped)
                _nvidiaSentinel?.SetStreamActive(false);
        }

        // The monitor is infrastructure now and only stops when the app does —
        // see StopLogMonitorForced, called from the shutdown path.

        private void StopLogMonitorForced()
        {
            try
            {
                if (_logMonitor == null) return;
                _logMonitor.StreamingEventDetected -= LogMonitor_StreamingEventDetected;
                _logMonitor.GameLaunchDetected -= OnGameLaunchDetected;
                _logMonitor.AppLaunchDetected -= _launchWatcher.OnAppLaunched;
                _logMonitor.StreamingEventDetected -= LaunchWatcher_StreamingEvent;
                _logMonitor.StreamingEventDetected -= Sentinel_StreamingEvent;
                _logMonitor.EncoderDetected -= OnEncoderDetected;
                _logMonitor.StopMonitoring();
                _logMonitor.Dispose();
                _logMonitor = null;
            }
            catch { }
        }

        private void LogMonitor_StreamingEventDetected(object? sender, StreamingLogMonitor.StreamingEventArgs e)
        {
            try
            {
                _dispatcher.TryEnqueue(() =>
                {
                    if (e.Event == LogParser.StreamingEvent.StreamStarted)
                    {
                        // A client-declared unlock session: plumbing, not something the user
                        // did. Bail out above everything — spatial audio, managed apps, the
                        // history row, game capture, the tray. The 60 s minimum length (§35)
                        // would not cover this: a mistyped PIN makes the session longer than
                        // that, and the side effects fire the moment it starts either way.
                        //
                        // ⚠️ Not only the first start line. Vibeshine and Vibepollo write two per
                        // stream (begin_session, then CLIENT CONNECTED ~0.5 s later) and each one
                        // raises StreamStarted. The mark used to be spent on the first, so the
                        // second opened a real session — history row, spatial audio and all — for
                        // every PIN unlock, and its stop was never suppressed either (28/09/2026).
                        if (IsSecondStartOfUnlockSession(e.SessionUuid))
                        {
                            DebugLogger.Log("[Unlock] second start line of the unlock session suppressed");
                            return;
                        }

                        if (ConsumeUnlockSessionMark(e.SessionUuid))
                        {
                            DebugLogger.Log("[Unlock] session start suppressed (client declared an unlock session)");
                            return;
                        }

                        // 10.5.1: a stream that was already running when StreamTweak started is
                        // held for 10 s before anything happens — see DeferRetrospectiveStart.
                        if (e.IsRetrospective && !ReferenceEquals(e, _replayedRetroStart))
                        {
                            DeferRetrospectiveStart(e);
                            return;
                        }
                        _replayedRetroStart = null;
                        // A stream that starts now is a new one: the held start is not taken on
                        // after it, or it would be counted as a second stream of this session.
                        if (!e.IsRetrospective) CancelDeferredRetroStart("a new stream started");

                        // A start that was NOT declared closes the book on any previous unlock,
                        // whether or not its stop was ever logged. Without this the flag is
                        // sticky: a client killed mid-unlock would leave it set, and the next
                        // real session would have its stop swallowed instead.
                        _unlockSessionActive = false;

                        _dolbyMonitor.OnStreamingStarted(e.IsRetrospective);
                        // Allow session tracking to start even when NIC is already throttled
                        // by manual streaming mode — just skip the NIC change in that case.
                        if (!_isAutoSessionActive && !_sessionStartInProgress)
                            _ = HandleAutoStreamStart(retrospective: e.IsRetrospective);
                        else
                        {
                            StopInactivityTimer(); // reconnected within grace period

                            // A session whose only stream so far lasted seconds — the PIN pad
                            // after a Wake-on-LAN, a Desktop session opened just to reach the host —
                            // is not what the user came for: the session restarts with this stream,
                            // telemetry included, instead of carrying the short one at its head.
                            // The side effects (managed apps, spatial audio) stay as they are:
                            // closing and reopening them seconds apart would help nobody (§82).
                            if (SessionLogger.RestartIfOnlyShortStream(DateTime.Now))
                            {
                                DebugLogger.Log($"[Streaming] the session's only stream lasted under {SessionLogger.ShortFirstStreamSeconds:0} s: the session restarts with this one");
                                _telemetryAccumulator.Reset();
                            }
                            else
                            {
                                // Reconnect inside the grace period: a new live interval in the
                                // same session, which is what lets the chart show the idle gap.
                                SessionLogger.RecordStreamStart(DateTime.Now);
                            }

                            // ⚠️ Load-bearing since the link flag started clearing on disconnect.
                            // This branch is the resume path, and HandleAutoStreamStart — which is
                            // where OnSessionStarted() otherwise runs — is deliberately skipped on
                            // it. Without this the manager would go on believing no stream is live
                            // for the whole resumed session and let a client renegotiate under it.
                            // (LiveSessionProbe would still catch it, but relying on the backstop
                            // when the primary is one line away is not a trade worth making.)
                            _linkSpeed?.OnSessionStarted();
                        }
                    }
                    else if (e.Event == LogParser.StreamingEvent.StreamStopped)
                    {
                        _micShare.StreamEnded();

                        // The other half of a suppressed session. Without this the stop would
                        // still run the spatial-audio teardown for a session that, as far as
                        // everything else here is concerned, never happened.
                        if (_unlockSessionActive)
                        {
                            _unlockSessionActive = false;
                            _unlockSessionUuid   = null;
                            DebugLogger.Log("[Unlock] session end suppressed");
                            return;
                        }

                        // 10.5.1: the stream found running at startup ended inside its 10 s:
                        // nothing was started for it, so there is nothing to stop either.
                        if (_deferredRetroStart != null)
                        {
                            CancelDeferredRetroStart("the stream ended before it was taken on");
                            return;
                        }

                        _dolbyMonitor.OnStreamingStopped();
                        if (_isAutoSessionActive)
                        {
                            // Remember *when* we saw the disconnect, not when the grace period
                            // eventually winds the session up: a launch armed in between belongs
                            // to the next session and must survive the cleanup.
                            _lastStopDetectedUtc = DateTime.UtcNow;
                            SessionLogger.RecordStreamStop(DateTime.Now);

                            // The link manager is told now, not when the grace period is up. Its
                            // flag governs whether a client may renegotiate the adapter, and no
                            // stream is live from here on — holding it for another thirty seconds
                            // turned down the link match for exactly as long, in the window where
                            // starting another game is most likely. The session itself stays open.
                            _linkSpeed?.OnStreamDisconnected();

                            StartInactivityTimer();
                        }
                    }
                });
            }
            catch { }
        }

        /// <summary>
        /// The server created an encoder: attach it to the stream in progress (9.1.0, §82). Same
        /// dispatcher as the start line it follows, so the stream is already open when this runs.
        /// Nothing for a PIN-unlock session, which is kept out of the history altogether.
        /// </summary>
        private void OnEncoderDetected(string encoder)
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_unlockSessionActive) return;
                SessionLogger.RecordStreamEncoder(encoder);
            });
        }

        // The server log names the exact executable it launched (~1 s before CLIENT CONNECTED),
        // which is the authoritative game — more reliable than process scanning for launcher→game
        // handoffs (Ubisoft/EA/Battle.net) the scanner misses. Resolve it to the app's display
        // name via apps.json; the process monitor is seeded at session start, and if a session is
        // already active (second game mid-session) it's credited immediately.
        private string? _lastLaunchedGameName;
        private DateTime _lastLaunchedGameAtUtc = DateTime.MinValue;

        /// <summary>
        /// How long a buffered launch stays eligible for seeding. The Executing: line normally
        /// precedes CLIENT CONNECTED by about a second; anything older means the launch never
        /// became a session (client failed to connect, user backed out) and must not be
        /// credited to whatever session happens to start later.
        /// </summary>
        private const double LAUNCHED_GAME_MAX_AGE_SEC = 120;

        // When the client's disconnect was seen. The session is only wound up a grace period
        // later, and anything armed in between belongs to whatever comes next.
        private DateTime _lastStopDetectedUtc = DateTime.MinValue;

        // ── Client-declared unlock sessions ─────────────────────────────────────────────
        // A remote PIN unlock opens a real streaming session for a few seconds purely to type
        // into the logon screen. Nothing about it is worth recording, and its side effects are
        // actively unwanted. The host cannot recognise such a session by looking at it, so the
        // client declares it over UNLOCKBEGIN and the mark is consumed by the next start.

        // Deadline rather than a plain flag: if the client dies or the user backs out between
        // the declaration and the session, the mark must expire on its own rather than swallow
        // whatever session happens to start next.
        private DateTime _unlockMarkUntilUtc = DateTime.MinValue;

        // Set once a start has actually been suppressed, so the matching stop is too.
        private bool _unlockSessionActive;

        // Which server session the suppressed start belonged to (null on Sunshine and Apollo,
        // which declare no uuid), and when it was seen: together they recognise the further
        // start lines of that same stream.
        private string?  _unlockSessionUuid;
        private DateTime _unlockSessionStartUtc = DateTime.MinValue;

        /// <summary>
        /// For a start line without a uuid, how close to the suppressed one it must be to count as
        /// a second line of the same stream. Those are written within a second of each other; the
        /// real session after an unlock cannot start this soon, because the unlock session itself
        /// lasts several seconds (PIN, logon, teardown) before the client launches anything.
        /// </summary>
        private const double UNLOCK_DUPLICATE_START_SEC = 5;

        /// <summary>
        /// How long a declared unlock stays eligible. Generous next to the few seconds a PIN
        /// takes, because the client may still be waiting for the host to finish booting — and
        /// far shorter than a session anyone would care about losing.
        /// </summary>
        private const double UNLOCK_MARK_MAX_AGE_SEC = 180;

        /// <summary>
        /// 10.5.1, for the Hue Sync gate: a client declared a PIN unlock that has not started yet, or
        /// its masked Desktop session is running. Read from the gate's thread; both fields are single
        /// aligned values written on the dispatcher, and a reading a moment old is good enough.
        /// </summary>
        private bool UnlockUnderWay() => _unlockSessionActive || DateTime.UtcNow < _unlockMarkUntilUtc
                                         || _deferredRetroStart != null;

        // ── A stream already running when StreamTweak starts (10.5.1) ──────────────────
        // A Wake that found the host at its sign-in screen with nobody signed in (a restart
        // Windows made for an update, 15/12/2026): StreamLight 9.2.1 opens the PIN pad without
        // StreamTweak, which only starts with the sign-in the PIN makes — inside that unlock
        // session. The client could not declare it beforehand, so it does so at StreamTweak's
        // first answer, and the start found in the log at startup waits 10 s for that
        // declaration before spatial audio, managed apps and the history row. Nothing else
        // waits: the stream, the bridge and the sign-in go on as before. A stream with client
        // telemetry is a real one and is taken on at once (OnSessionDataReceived), since an
        // unlock session never sends any.
        private const int RETRO_START_HOLD_MS = 10_000;
        private StreamingLogMonitor.StreamingEventArgs? _deferredRetroStart;
        private StreamingLogMonitor.StreamingEventArgs? _replayedRetroStart;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _retroStartTimer;

        private void DeferRetrospectiveStart(StreamingLogMonitor.StreamingEventArgs e)
        {
            // A second start line of the same stream while it waits adds nothing.
            if (_deferredRetroStart != null) return;
            _deferredRetroStart = e;
            DebugLogger.Log("[Unlock] a stream was already running when StreamTweak started — "
                            + $"waiting {RETRO_START_HOLD_MS / 1000} s in case a client declares it a PIN unlock");
            _retroStartTimer ??= _dispatcher.CreateTimer();
            _retroStartTimer.IsRepeating = false;
            _retroStartTimer.Interval = TimeSpan.FromMilliseconds(RETRO_START_HOLD_MS);
            _retroStartTimer.Tick -= RetroStartTimer_Tick;
            _retroStartTimer.Tick += RetroStartTimer_Tick;
            _retroStartTimer.Start();
        }

        private void RetroStartTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
            => TakeOnDeferredRetroStart("no unlock declared for the stream running at startup — taking it on");

        /// <summary>Acts on the held start now: at the end of the wait, or on client telemetry. Dispatcher thread.</summary>
        private void TakeOnDeferredRetroStart(string why)
        {
            _retroStartTimer?.Stop();
            var e = _deferredRetroStart;
            _deferredRetroStart = null;
            if (e == null) return;
            DebugLogger.Log($"[Unlock] {why}");
            _replayedRetroStart = e;
            LogMonitor_StreamingEventDetected(this, e);
        }

        /// <summary>
        /// A declaration that arrives while the start found at startup is held: that stream is the
        /// unlock session, suppressed as if it had been declared before it began — its end too.
        /// </summary>
        private void ClaimDeferredRetroStartAsUnlock()
        {
            var e = _deferredRetroStart;
            if (e == null) return;
            _retroStartTimer?.Stop();
            _deferredRetroStart = null;
            if (ConsumeUnlockSessionMark(e.SessionUuid))
                DebugLogger.Log("[Unlock] the stream running at startup is the declared unlock session — suppressed");
        }

        /// <summary>Drops the held start without acting on it. Dispatcher thread.</summary>
        private void CancelDeferredRetroStart(string why)
        {
            if (_deferredRetroStart == null) return;
            _retroStartTimer?.Stop();
            _deferredRetroStart = null;
            DebugLogger.Log($"[Unlock] stream running at startup: {why}");
        }

        private void OnBridgeUnlockSessionMarked(bool begin)
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (begin)
                {
                    _unlockMarkUntilUtc = DateTime.UtcNow.AddSeconds(UNLOCK_MARK_MAX_AGE_SEC);
                    DebugLogger.Log("[Unlock] client declared an unlock session");
                    // 10.5.1: declared late, from inside a stream StreamTweak found at startup.
                    ClaimDeferredRetroStartAsUnlock();
                }
                else
                {
                    // Only the pending mark. _unlockSessionActive is deliberately left alone:
                    // if the session has already started it was suppressed, and its stop has
                    // to be suppressed too — otherwise clearing up after a successful unlock
                    // would resurrect the teardown for a session nothing else knows about.
                    _unlockMarkUntilUtc = DateTime.MinValue;
                    DebugLogger.Log("[Unlock] client cleared the pending unlock declaration");
                }
            });
        }

        /// <summary>
        /// True once, for the first session start after a declaration. One-shot on purpose:
        /// an unlock is followed almost immediately by the real session the user wanted, and
        /// that one must be recorded normally. The further start lines of the unlock stream
        /// itself are caught by <see cref="IsSecondStartOfUnlockSession"/>.
        /// </summary>
        private bool ConsumeUnlockSessionMark(string? sessionUuid)
        {
            if (DateTime.UtcNow >= _unlockMarkUntilUtc) return false;
            _unlockMarkUntilUtc    = DateTime.MinValue;
            _unlockSessionActive   = true;
            _unlockSessionUuid     = sessionUuid;
            _unlockSessionStartUtc = DateTime.UtcNow;
            return true;
        }

        /// <summary>
        /// True for another start line of the stream an unlock was already suppressed for. With a
        /// uuid on both sides the server says so itself: a different uuid is the next session, never
        /// a duplicate, however soon it comes. Without one, only a line within
        /// <see cref="UNLOCK_DUPLICATE_START_SEC"/> of the suppressed start counts.
        /// </summary>
        private bool IsSecondStartOfUnlockSession(string? sessionUuid)
        {
            if (!_unlockSessionActive) return false;
            if (sessionUuid != null && _unlockSessionUuid != null)
                return string.Equals(sessionUuid, _unlockSessionUuid, StringComparison.OrdinalIgnoreCase);
            return (DateTime.UtcNow - _unlockSessionStartUtc).TotalSeconds < UNLOCK_DUPLICATE_START_SEC;
        }

        private void OnGameLaunchDetected(string exePath)
        {
            try
            {
                string? name = SunshineSync.ResolveAppNameForExecutable(exePath);
                if (string.IsNullOrEmpty(name)) return;
                _dispatcher.TryEnqueue(() =>
                {
                    _lastLaunchedGameName  = name;
                    _lastLaunchedGameAtUtc = DateTime.UtcNow;
                    _sessionProcessMonitor?.AddDetectedByName(name);
                });
            }
            catch (Exception ex) { DebugLogger.Log($"[Session] OnGameLaunchDetected failed: {ex}"); }
        }

        // Seed the just-launched game (buffered from the log) into a freshly-created process
        // monitor — the Executing: line arrives before the session (and monitor) starts.
        private void SeedLaunchedGameIntoMonitor()
        {
            // Consume-once: clear before using, so a launch can never be seeded into two
            // sessions, and an unused one can't linger until the next unrelated session.
            string? name = _lastLaunchedGameName;
            _lastLaunchedGameName = null;
            if (string.IsNullOrEmpty(name)) return;

            if ((DateTime.UtcNow - _lastLaunchedGameAtUtc).TotalSeconds > LAUNCHED_GAME_MAX_AGE_SEC)
            {
                DebugLogger.Log($"[Session] Ignoring stale launched game '{name}' — logged more than {LAUNCHED_GAME_MAX_AGE_SEC}s ago");
                return;
            }
            _sessionProcessMonitor?.AddDetectedByName(name);
        }

        /// <summary>
        /// Starts session tracking when the streaming server logs a client connection.
        /// <para>Since 8.1.0 this no longer touches the link speed. The server log reports a
        /// connection only *after* the session exists, so renegotiating the adapter here killed
        /// the very stream it was meant to help — the client asks beforehand instead, over
        /// SETSPEED. All this method does now is tell <see cref="LinkSpeedManager"/> a session is
        /// live, which suppresses any change while it lasts.</para>
        /// </summary>
        /// <param name="retrospective">True when the session was already running at startup.</param>
        private async Task HandleAutoStreamStart(bool retrospective = false)
        {
            if (_sessionStartInProgress) return;
            _sessionStartInProgress = true;
            try
            {
                _linkSpeed?.OnSessionStarted();

                _telemetryAccumulator.Reset();
                _appsToRelaunch = ManagedAppController.KillRunning();
                _isAutoSessionActive = true;
                AppStateService.Instance.IsSessionActive = true;
                UpdateTrayStreamingState(true);  // updates tray text + icon
                SessionLogger.StartSession(retrospective ? "Retrospective" : "Auto", string.Empty);
                StartCheckpointTimer();

                // Start process monitor to detect which games run during this session
                _sessionProcessMonitor?.Dispose();
                var games = GameLibraryState.Current.Games;
                _sessionProcessMonitor = new SessionProcessMonitor(games);
                // The game the server launched, followed by its own process even when the library
                // does not hold it — before 10.0.0 such a game's span closed a minute after launch.
                var watcher = _launchWatcher;
                if (watcher != null) _sessionProcessMonitor.LaunchedGameProbe = watcher.RunningLaunchedGame;
                _sessionProcessMonitor.Start();
                SeedLaunchedGameIntoMonitor();  // credit the game named in the server log
                // 9.0: the session remembers when each game ran (timeline game lane) and
                // Status asks it which game is on screen right now.
                SessionLogger.ActiveGameSpansProvider = _sessionProcessMonitor.GetGameSpans;

                // Armed for every session, unlike the heartbeat one, which waits for telemetry
                // that a non-StreamLight client never sends.
                EnsureSocketWatchdog();
            }
            catch (Exception ex) { DebugLogger.Log($"[Streaming] HandleAutoStreamStart failed: {ex}"); }
            finally { _sessionStartInProgress = false; }
        }

        private async Task HandleAutoStreamStop(string endReason = "User")
        {
            try
            {
                if (_isDebugModeActive) return;
                if (!_isAutoSessionActive) return;

                // Also for a session whose stop line was never written. Only if nothing streams.
                _micShare.StreamEnded(0);

                // The link goes back on its own: LinkSpeedManager arms a grace period so a
                // client reconnecting within a minute doesn't pay for a second renegotiation.
                _linkSpeed?.OnSessionEnded();

                // A session can end without its stop line ever being written (the socket watchdog,
                // §65): without this the Sentinel would sleep on with nothing to wake it.
                _nvidiaSentinel?.SetStreamActive(false);

                // Forget the launch we were watching: a stale phase would tell the next client's
                // curtain that a game is already on screen before anything has been launched.
                // Passing when the disconnect was seen keeps a launch that started during the
                // grace period — that one belongs to the session about to begin, not this one.
                _launchWatcher.OnSessionEnded(_lastStopDetectedUtc);

                if (_isAutoSessionActive)
                {
                    // Stop process monitor and collect detected games before ending session
                    List<string>? detectedGames = null;
                    if (_sessionProcessMonitor != null)
                    {
                        detectedGames = _sessionProcessMonitor.GetDetectedGames();
                        _sessionProcessMonitor.Dispose();
                        _sessionProcessMonitor = null;
                    }

                    FinalizeSessionTelemetry();
                    StopCheckpointTimer();
                    // Pass detectedGames even when empty: null = monitor never ran (pre-feature / manual mode)
                    //                                   []   = monitor ran but no games found (desktop session etc.)
                    //                                   [...] = games were detected
                    SessionLogger.EndSession(endReason, detectedGames);
                    _isAutoSessionActive = false;
                    _lastLaunchedGameName = null;
                    _lastSessionDataUtc   = DateTime.MinValue;   // disarm the client-heartbeat watchdog
                    StopHeartbeatWatchdog();                     // …and release its timer
                    StopSocketWatchdog();                        // same for the stream-socket one
                    AppStateService.Instance.IsSessionActive = false;
                    UpdateTrayStreamingState(false);
                }

                // Relaunch managed apps after any session end, regardless of whether
                // NIC throttling was active. Apps may have been killed by either
                // HandleAutoStreamStart (log-detected session) or StartManualStreamingMode.
                if (_appsToRelaunch.Count > 0)
                {
                    // 10.1.0: with "Wait while the lights are in use", Hue Sync goes through the
                    // gate instead — reopened now it would take the lights from a device still
                    // syncing, and that device's Hue Sync does not get them back.
                    var gate = HueSyncGate.Instance;
                    if (gate.Hold && gate.Paired && _appsToRelaunch.RemoveAll(HueSyncGate.IsHueSyncPath) > 0)
                        _ = gate.TryStartAsync("Session ended", sessionEnded: true);
                    ManagedAppController.StartApps(_appsToRelaunch);
                    _appsToRelaunch.Clear();
                }
            }
            catch (Exception ex) { DebugLogger.Log($"[Streaming] HandleAutoStreamStop failed: {ex}"); }
        }

        // ── Debug mode ───────────────────────────────────────────────────────

        public async Task StartDebugSession()
        {
            if (_isDebugModeActive || _isAutoSessionActive || _sessionStartInProgress) return;
            _isDebugModeActive = true;
            AppStateService.Instance.IsDebugModeActive = true;
            _sessionStartInProgress = true;
            try
            {
                if (_isAudioMonitorEnabled)
                    _dolbyMonitor.OnStreamingStarted(isRetrospective: false);

                SessionLogger.StartSession("Debug", string.Empty);
                SessionLogger.MarkActiveSessionAsDebug();

                string? sid = SessionLogger.ActiveSessionId;
                if (sid == null) { _isDebugModeActive = false; AppStateService.Instance.IsDebugModeActive = false; return; }

                var fakeStats = new SessionQualityStats
                {
                    SampleCount     = 1800,
                    FpsAvg          = 60f,
                    FpsMin          = 58,
                    TotalDrops      = 3,
                    DropRatePct     = 0.003f,
                    RttAvgMs        = 8f,
                    RttMaxMs        = 18f,
                    JitterAvgMs     = 1.2f,
                    JitterMaxMs     = 4f,
                    DecodeAvgMs     = 2.1f,
                    BitrateAvgMbps  = 70f,
                    HostGpuAvg      = 42,
                    HostGpuPeak     = 61,
                    HostGpuEncAvg   = 35,
                    HostGpuEncPeak  = 48,
                    HostGpuTempAvg  = 61,
                    HostGpuTempMax  = 64,
                    HostCpuAvg      = 18,
                    HostCpuPeak     = 29,
                    HostNetTxAvg    = 72,
                    HostLatencyAvgMs = 6.4f,
                    HostLatencyMaxMs = 11.2f,
                    HostLatencyOverBudgetPct = 0.4f,
                    TargetFps       = 60,
                    TargetBitrateMbps = 80f,
                };

                // 240 points with a little shape (slow drift + the odd spike), so the 9.0
                // timeline, its zoom and its readouts have something worth looking at.
                const int n = 240;
                static float Wave(int i, double period, double amp) => (float)(Math.Sin(i * 2 * Math.PI / period) * amp);
                var rttSeries     = Enumerable.Range(0, n).Select(i => 8f  + Wave(i, 60, 1.5) + (i % 47 == 0 ? 9f : 0f)).ToList();
                var dropsSeries   = Enumerable.Range(0, n).Select(i => i % 53 == 0 ? 2f : 0f).ToList();
                var bitrateSeries = Enumerable.Range(0, n).Select(i => 68f + Wave(i, 90, 6)).ToList();
                var decodeSeries  = Enumerable.Range(0, n).Select(i => 2.1f + Wave(i, 35, 0.2)).ToList();
                var hostLatSeries = Enumerable.Range(0, n).Select(i => 6f  + Wave(i, 70, 1.2) + (i == 5 || i == 130 ? 8f : 0f)).ToList();
                var hostGpuSeries = Enumerable.Range(0, n).Select(i => 72f + Wave(i, 80, 8)).ToList();
                var hostEncSeries = Enumerable.Range(0, n).Select(i => 35f + Wave(i, 50, 6)).ToList();
                var hostCpuSeries = Enumerable.Range(0, n).Select(i => 18f + Wave(i, 40, 5)).ToList();
                // GPU power (9.2.0): a 489 W limit that the load presses against now and then,
                // lowered to 460 W two thirds of the way in, so the limit line shows its step.
                var hostPowerLimitSeries = Enumerable.Range(0, n).Select(i => i < 160 ? 489f : 460f).ToList();
                var hostPowerSeries      = Enumerable.Range(0, n)
                    .Select(i => Math.Min(430f + Wave(i, 70, 70) + Wave(i, 11, 12), hostPowerLimitSeries[i] - (i % 3))).ToList();
                var hostPowerCappedSeries = Enumerable.Range(0, n).Select(i => hostPowerSeries[i] >= hostPowerLimitSeries[i] * 0.9f ? 1f : 0f).ToList();
                var hostGpuTempSeries    = Enumerable.Range(0, n).Select(i => 66f + Wave(i, 120, 4) + (i < 20 ? (i - 20) * 0.6f : 0f)).ToList();

                var fakeGames = GameLibraryState.Current.Games
                    .OrderBy(_ => Random.Shared.Next())
                    .Take(3)
                    .Select(g => g.Name)
                    .ToList();

                var gameMap    = GameLibraryState.Current.UniqueNames();
                var coverPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in fakeGames)
                {
                    if (gameMap.TryGetValue(name, out var g) && g.CoverImagePath != null)
                        coverPaths[name] = g.CoverImagePath;
                }

                await Task.Run(() =>
                {
                    SessionLogger.UpdateSessionTelemetry(sid, fakeStats, QualityGrade.High,
                        rttSeries, dropsSeries, bitrateSeries, decodeSeries, hostLatSeries,
                        hostGpuSeries, hostEncSeries, hostCpuSeries,
                        hostPowerSeries, hostPowerLimitSeries, hostGpuTempSeries, hostPowerCappedSeries);

                    var sessions = SessionLogger.Load();
                    var entry    = sessions.FirstOrDefault(s => s.Id == sid);
                    if (entry != null)
                    {
                        entry.StartTime              = DateTime.Now.AddMinutes(-30);
                        entry.GamesDetected          = fakeGames;
                        if (coverPaths.Count > 0)
                            entry.GamesDetectedCoverPaths = coverPaths;
                        SessionLogger.SavePublic(sessions);
                    }
                });

                // Simulated game ranges for the 9.0 timeline: the first game for the first
                // half of the debug session, the second from just after it until now — so
                // Status also has a "current game" to show.
                if (fakeGames.Count > 0)
                {
                    // The debug record is backdated 30 minutes (above), so the games start there too.
                    var debugStart = DateTime.Now.AddMinutes(-30);
                    var debugGames = fakeGames.Take(2).ToList();
                    SessionLogger.ActiveGameSpansProvider = () =>
                    {
                        var now = DateTime.Now;
                        var half = debugStart + TimeSpan.FromTicks((now - debugStart).Ticks / 2);
                        var list = new List<GameSpan>
                        {
                            new() { Name = debugGames[0], Start = debugStart.AddSeconds(5), End = debugGames.Count > 1 ? half : now },
                        };
                        if (debugGames.Count > 1)
                            list.Add(new GameSpan { Name = debugGames[1], Start = half.AddSeconds(10), End = now });
                        return list;
                    };
                }

                _isAutoSessionActive = true;
                AppStateService.Instance.IsSessionActive = true;
                UpdateTrayStreamingState(true);
            }
            catch { _isDebugModeActive = false; AppStateService.Instance.IsDebugModeActive = false; }
            finally { _sessionStartInProgress = false; }
        }

        public void StopDebugSession()
        {
            if (!_isDebugModeActive) return;
            try
            {
                if (_isAudioMonitorEnabled)
                    _dolbyMonitor.OnStreamingStopped();

                SessionLogger.EndSession("Debug Stop");
                _isDebugModeActive   = false;
                AppStateService.Instance.IsDebugModeActive = false;
                _isAutoSessionActive = false;
                AppStateService.Instance.IsSessionActive = false;
                UpdateTrayStreamingState(false);
            }
            catch { _isDebugModeActive = false; AppStateService.Instance.IsDebugModeActive = false; }
        }

        // ── Client-heartbeat watchdog ────────────────────────────────────────
        // Fallback session-end that does NOT depend on the server log. StreamLight sends
        // SESSIONDATA every second while streaming; its cessation is a reliable "client gone"
        // signal even when the server hangs/crashes on teardown and never logs a disconnect
        // (observed: Sunshine "Fatal: Hang detected! … Stuck waiting for: post-join cleanup",
        // which left the session counter running for hours). Armed only once SESSIONDATA has been
        // seen for the active session, so non-telemetry clients are never force-ended.
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _heartbeatWatchdog;
        private DateTime _lastSessionDataUtc = DateTime.MinValue;
        private const int CLIENT_HEARTBEAT_TIMEOUT_MS = 60_000;

        private void EnsureHeartbeatWatchdog()
        {
            if (_heartbeatWatchdog != null) return;
            _heartbeatWatchdog = _dispatcher.CreateTimer();
            _heartbeatWatchdog.Interval    = TimeSpan.FromSeconds(10);
            _heartbeatWatchdog.IsRepeating = true;
            _heartbeatWatchdog.Tick += (_, _) =>
            {
                if (_isDebugModeActive) return;                          // debug feed bypasses the bridge
                if (!_isAutoSessionActive) return;                      // no session → nothing to end
                if (_lastSessionDataUtc == DateTime.MinValue) return;   // no SESSIONDATA seen yet this session
                if ((DateTime.UtcNow - _lastSessionDataUtc).TotalMilliseconds < CLIENT_HEARTBEAT_TIMEOUT_MS) return;

                DebugLogger.Log($"[Session] Client telemetry silent for >{CLIENT_HEARTBEAT_TIMEOUT_MS / 1000}s — ending session (server logged no disconnect).");
                _lastSessionDataUtc = DateTime.MinValue;                // disarm to avoid a double fire
                _ = HandleAutoStreamStop("Client heartbeat lost");
            };
            _heartbeatWatchdog.Start();
        }

        // ── Stream-socket watchdog ───────────────────────────────────────────
        // The other fallback session-end, and the only one that covers a client which sends no
        // telemetry — stock Moonlight, every non-StreamLight client. The heartbeat watchdog above
        // arms only once SESSIONDATA has been seen, so for those clients nothing at all closed a
        // session whose end the server never logged: it stayed open until StreamTweak was
        // restarted, which is what issue #9 looked like from the outside.
        //
        // The signal is the stream's own UDP sockets (LogParser.HasActiveStreamSockets), measured
        // to appear and disappear within a poll of the client attaching and detaching. Three
        // refusals in a row, not one: a stream restarting mid-session — a reconnect, a settings
        // change — takes the sockets down briefly, and ending a live session over that would be
        // far worse than ending a dead one ninety seconds late.
        //
        // ⚠️ It cannot cover a server hung in its own teardown: the sockets stay open with the
        // process. Nothing available to the host covers that.
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _socketWatchdog;
        private int _socketWatchdogMisses;
        private bool _socketWatchdogChecking;
        private const int SOCKET_WATCHDOG_INTERVAL_MS = 30_000;
        private const int SOCKET_WATCHDOG_STRIKES     = 3;

        private void EnsureSocketWatchdog()
        {
            if (_socketWatchdog != null) return;
            _socketWatchdogMisses = 0;
            _socketWatchdog = _dispatcher.CreateTimer();
            _socketWatchdog.Interval    = TimeSpan.FromMilliseconds(SOCKET_WATCHDOG_INTERVAL_MS);
            _socketWatchdog.IsRepeating = true;
            _socketWatchdog.Tick += (_, _) =>
            {
                if (_isDebugModeActive) return;      // the debug feed has no server behind it
                if (!_isAutoSessionActive) return;   // no session → nothing to end
                if (_socketWatchdogChecking) return; // a slow check is still running

                // The session outlives the disconnect by a grace period, so that a client coming
                // straight back rejoins the same history row. The sockets are already gone for all
                // of it, and this watchdog exists for the case where the log said *nothing* — so
                // while the grace period is counting down there is nothing here to add. Skipping
                // is not only tidier: it kept logging a stray "1/3" after almost every session,
                // which reads like a fault in a log whose whole job is telling faults apart.
                if (_inactivityTimer?.IsRunning == true) return;

                _socketWatchdogChecking = true;
                _ = Task.Run(() =>
                {
                    // Off the UI thread: the probe enumerates processes and the system's UDP table.
                    bool live = LogParser.HasActiveStreamSockets();
                    _dispatcher.TryEnqueue(() =>
                    {
                        _socketWatchdogChecking = false;
                        if (!_isAutoSessionActive) return;

                        if (live) { _socketWatchdogMisses = 0; return; }

                        if (++_socketWatchdogMisses < SOCKET_WATCHDOG_STRIKES)
                        {
                            DebugLogger.Log($"[Session] No stream sockets ({_socketWatchdogMisses}/{SOCKET_WATCHDOG_STRIKES})");
                            return;
                        }

                        DebugLogger.Log($"[Session] No stream sockets for "
                                      + $"{SOCKET_WATCHDOG_STRIKES * SOCKET_WATCHDOG_INTERVAL_MS / 1000}s — "
                                      + "ending session (the server logged no disconnect)");
                        _socketWatchdogMisses = 0;
                        _ = HandleAutoStreamStop("Stream sockets gone");
                    });
                });
            };
            _socketWatchdog.Start();
        }

        private void StopSocketWatchdog()
        {
            _dispatcher.TryEnqueue(() =>
            {
                _socketWatchdog?.Stop();
                _socketWatchdog = null;
                _socketWatchdogMisses = 0;
            });
        }

        /// <summary>
        /// Stops and releases the heartbeat watchdog. Without this the timer created for the
        /// first session kept ticking every 10 s for the rest of the process lifetime — the
        /// guards made it harmless, but it is pure waste once no session is running.
        /// Marshalled: the timer belongs to the UI thread, and callers may be elsewhere.
        /// </summary>
        private void StopHeartbeatWatchdog()
        {
            _dispatcher.TryEnqueue(() =>
            {
                _heartbeatWatchdog?.Stop();
                _heartbeatWatchdog = null;
            });
        }

        // ── Inactivity timer ─────────────────────────────────────────────────

        private void StartInactivityTimer()
        {
            if (_inactivityTimer == null)
            {
                _inactivityTimer = _dispatcher.CreateTimer();
                _inactivityTimer.Interval    = TimeSpan.FromMilliseconds(INACTIVITY_TIMEOUT_MS);
                _inactivityTimer.IsRepeating = false;
                _inactivityTimer.Tick += (_, _) =>
                {
                    StopInactivityTimer();
                    if (_isAutoSessionActive)
                        _ = HandleAutoStreamStop("Disconnected");
                };
            }
            _inactivityTimer.Stop();
            _inactivityTimer.Start();
        }

        private void StopInactivityTimer() => _inactivityTimer?.Stop();
    }
}
