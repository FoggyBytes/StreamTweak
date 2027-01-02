using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StreamTweak
{
    /// <summary>
    /// Listens on TCP port 47998 for commands from the StreamTweak Moonlight fork.
    /// 
    /// Protocol (plain text, one command per connection):
    ///   NETINFO  — client queries the managed wired adapter: current speed, the speeds it
    ///              supports (in Mbps, with the driver's display string as an opaque key),
    ///              whether client control is permitted, and whether a session is running.
    ///   SETSPEED <mbps> — client asks the host to run at that speed before it connects.
    ///              Replies OK / ERR_NOT_ALLOWED / ERR_UNSUPPORTED / ERR_BUSY / ERR_NOT_LAN.
    ///              Requires a verified AUTH1 signature. The change runs in the background;
    ///              the client polls NETINFO until `state` is idle at the requested speed.
    ///   RESTORE  — client has ended the stream; ends the session, after which the host
    ///              restores the captured speed on its own (after a grace period).
    ///   STATUS   — client queries the current NIC link speed.
    ///              Server replies with the speed in Mbps (e.g. "1000") or "UNKNOWN".
    ///   SHUTDOWN — client asks the host to power off. Requires a verified AUTH1
    ///              signature (destructive); replies "OK", or "ERR" if unauthenticated.
    ///   SHUTDOWN_UPDATE — like SHUTDOWN, plus SHUTDOWN_INSTALL_UPDATES. Same verified-signature
    ///              requirement as SHUTDOWN. ⚠️ That flag installs only updates staged for a shut
    ///              down, never the ones UPDATESTATE reports (installed, waiting for a RESTART):
    ///              with those the host just shuts down (§120). StreamLight 8.8.4 no longer
    ///              sends it, nor POWER shutdown UPDATE; it offers POWER restart UPDATE instead.
    ///   POWERCAPS — which power modes this machine supports, read from the running system
    ///              (8.6.0): {"v":1,"modes":["sleep","hibernate","restart","shutdown"],
    ///              "wake_lan":bool}. Read-only, gated like STATS.
    ///   POWER <mode> [UPDATE] — sleep / hibernate / restart / shutdown (8.6.0). Same verified-
    ///              signature requirement as SHUTDOWN, but the reply is meant to be READ:
    ///              OK / ERR_UNSUPPORTED (a mode this machine lacks, or UPDATE with a mode that
    ///              cannot install updates) / ERR (not authenticated). SHUTDOWN and
    ///              SHUTDOWN_UPDATE stay for clients that predate it.
    ///   UPDATESTATE — client asks whether the host has updates waiting for a reboot.
    ///              Server replies with {"pending":true|false}.
    ///   UPDATECHECK — client asks the host to start an async Windows-update scan.
    ///              Requires a verified AUTH1 signature (it triggers host activity).
    ///              Replies "OK"/"ERR". Progress/result polled via UPDATEPROGRESS.
    ///   UPDATE_NOW <SEC|ALL> — install the scanned updates and reboot if required.
    ///              Destructive; requires a verified AUTH1 signature. Replies "OK"/"ERR".
    ///   UPDATEPROGRESS — poll the current update job state. Server replies with JSON
    ///              {"phase":…,"percent":…,"message":…,"updates":[…],"counts":{…}}.
    ///   CLIPKEY / CLIPSET / CLIPGET / CLIPEND — the shared clipboard (8.7.0), see
    ///              <see cref="ClipboardShare"/>. All four need a verified AUTH1 signature.
    ///              CLIPKEY → "KEY &lt;base64&gt;" | ERR_NOT_ALLOWED; CLIPSET + one sealed
    ///              payload line → OK | ERR_*; CLIPGET → "CLIP &lt;seq&gt; &lt;base64&gt;" | OWN | EMPTY |
    ///              NOTEXT | ERR_*; CLIPEND → OK. CAPS carries "clip=on|off".
    ///   MICSTART / MICEND — the microphone shared by StreamLight (10.8.0), see
    ///              <see cref="Mic.MicShare"/>. Both need a verified AUTH1 signature.
    ///              MICSTART → {"v":1,"port":…,"sid":…,"key":…,"rate":24000,"frame_ms":10} |
    ///              ERR_NOT_ALLOWED | ERR_NO_STREAM | ERR_NO_DEVICE | ERR_BUSY | ERR_PORT | ERR;
    ///              MICEND → OK. The audio itself is UDP. CAPS carries "mic=on|off|setup".
    ///   DASHBOARD / APPS / NVIDIA — StreamLight 8.0's host section (10.0.0): one JSON read per
    ///              tab, gated like STATS, each carrying "host_management" for the asking device.
    ///   SETAUDIO ON|OFF, SETAPP &lt;id&gt; ON|OFF, SETSENTINEL ON|OFF — the matching writes:
    ///              switches only, never a path or a command line. A verified signature AND
    ///              the device's Host management permission, or ERR_NO_MANAGEMENT.
    ///              CAPS carries "host=1 ver=&lt;version&gt;" from 10.0.0.
    ///   SESSIONS &lt;offset&gt; &lt;count&gt; ALL|MINE, SESSION &lt;id&gt;, SERIES &lt;id&gt; &lt;track&gt;,
    ///              COVER &lt;id&gt; &lt;n&gt; — the Sessions tab of the same section (10.0.0): the history a
    ///              page at a time, one session's report, one track of its timeline, one cover.
    ///              Read-only, gated like STATS; sessions are named by id, never by a game.
    ///   DELETESESSION &lt;id&gt; — removes one finished session from the history (10.0.6), as the
    ///              Sessions page can. A verified signature AND Host management, like the writes
    ///              above: OK | ERR_UNKNOWN_SESSION | ERR_NO_MANAGEMENT | ERR.
    ///   KEYBOARD — opens Windows' touch keyboard on this host, or closes it (10.6.0), for
    ///              StreamLight's Mouse control. No argument; a verified AUTH1 signature.
    ///              OK | ERR_KEYBOARD (it did not open: the client falls back) | ERR.
    ///
    /// Each connection is short-lived: client sends one line, server replies "OK",
    /// the speed string, or "ERR".
    /// 
    /// Wire up StatusProvider, StatsProvider and AppStoresProvider in App.xaml.cs after _bridge.Start():
    ///   _bridge.StatusProvider     = () => GetCurrentLinkSpeedMbps().ToString();
    ///   _bridge.StatsProvider      = () => _metricsCollector.GetLatestSample().ToJson();
    ///   _bridge.AppStoresProvider  = () => GameLibraryState.Current.ToAppStoresJson();
    /// </summary>
    public sealed class StreamTweakBridge : IDisposable
    {
        public const int Port = 47998;

        // ── DoS hardening ──────────────────────────────────────────────────────
        // The bridge listens on the LAN without authentication, so a single bad or
        // hostile peer must not be able to exhaust resources. These caps bound the
        // blast radius: idle connections time out, oversized lines are rejected
        // before they can be buffered, and the number of concurrent handlers is
        // limited so a flood of half-open sockets cannot pile up unbounded.
        private const int MaxConcurrentConnections = 32;
        private const int ReadTimeoutMs            = 10_000;
        private const int MaxCommandLineLength     = 256;
        private const int MaxPayloadLineLength     = 64 * 1024;

        private readonly SemaphoreSlim _connectionLimiter =
            new(MaxConcurrentConnections, MaxConcurrentConnections);

        // ── Bridge authentication (StreamTweak 7.1.0) ───────────────────────────
        // When RequireAuth is true, only commands carrying a valid AUTH1 signature
        // from an approved client are executed; legacy unauthenticated commands are
        // rejected with ERR_UNAUTHORIZED. CAPS and ENROLL are always accepted so a
        // client can negotiate capabilities and enroll its certificate.
        // The AUTH1 first line (verb + uniqueId + timestamp + base64 RSA-2048
        // signature ≈ 400 chars) needs a larger cap than a bare command.
        private const int MaxFirstLineLength = 1024;
        public BridgeAuthService? AuthService { get; set; }
        public bool RequireAuth { get; set; } = true;

        /// <summary>
        /// Optional delegate that returns the current NIC link speed in Mbps
        /// as a string (e.g. "1000", "2500"). Called when a STATUS command arrives.
        /// Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? StatusProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns a JSON string of real-time host metrics.
        /// Called when a STATS command arrives. Should return the output of
        /// HostMetricsSample.ToJson(), or "STATS_UNAVAILABLE" on failure.
        /// Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? StatsProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns the launch state of the app the streaming server
        /// started, as JSON — see <see cref="LaunchWatcher.ToJson"/>. Called when a GAMESTATE
        /// command arrives. Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? GameStateProvider { get; set; }

        /// <summary>
        /// Optional delegate (9.2.3): whether the last game launched still has a process running,
        /// as JSON — see <see cref="LaunchWatcher.GameAliveJson"/>. Called when a GAMEALIVE
        /// command arrives.
        /// </summary>
        public Func<string>? GameAliveProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns the host's most recent finished session as JSON —
        /// see <see cref="LastSessionReport.BuildJson"/>. Called when a LASTSESSION command
        /// arrives. Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? LastSessionProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns a JSON object {"Game Name": "Store", ...}
        /// for all games currently synced to Sunshine by the Game Library feature.
        /// Called when an APPSTORES command arrives. Returns "{}" if no games are synced.
        /// Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? AppStoresProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns the Tailscale IPv4 address of the host
        /// (e.g. "100.64.1.2") if Tailscale is installed and active, or "NOT_DETECTED".
        /// Called when a TAILSCALE command arrives. Set this in App.xaml.cs after
        /// creating the bridge.
        /// </summary>
        public Func<string>? TailscaleProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns the host's Windows-update state as JSON
        /// ({"pending":true|false}). Called when an UPDATESTATE command arrives.
        /// Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? UpdateStateProvider { get; set; }

        /// <summary>
        /// Optional delegate that returns whether the host is sitting at a lock or logon
        /// screen, as JSON ({"v":1,"locked":true|false}). Called when a LOCKSTATE command
        /// arrives. Set this in App.xaml.cs after creating the bridge.
        /// </summary>
        public Func<string>? LockStateProvider { get; set; }

        /// <summary>
        /// Raised when UNLOCKBEGIN (true) or UNLOCKEND (false) arrives from an authenticated
        /// client, around a remote PIN-unlock attempt.
        ///
        /// <para>The client is about to open a streaming session purely to type a PIN into the
        /// host's logon screen. That session is plumbing, not something the user did: it must
        /// not reach the session history, spatial audio, managed apps or game capture. The host
        /// cannot tell such a session apart from a real one by looking at it — only the client
        /// knows why it opened — so the client says so, and the host obeys. Same split as the
        /// 8.1.0 link-speed inversion: the client owns intent, the host owns policy.</para>
        /// </summary>
        public event Action<bool>? UnlockSessionMarked;

        /// <summary>
        /// Raised when a SESSIONDATA command is received from StreamLight.
        /// The argument is the deserialized ClientBatch for the current session.
        /// Subscribe in App.xaml.cs to feed the TelemetryAccumulator.
        /// </summary>
        public event Action<ClientBatch, string?>? SessionDataReceived;

        // ── Host section (10.0.0) ────────────────────────────────────────────────

        /// <summary>This host's version, sent in CAPS as "ver=" so StreamLight 8.0 can tell a host
        /// too old for its host section apart from one without StreamTweak. Null leaves it out.</summary>
        public string? HostVersion { get; set; }

        /// <summary>The three reads of StreamLight's host section. The argument is the asking
        /// device's uniqueId (null on the legacy path), so the reply can say whether that device
        /// holds Host management. Null answers "ERR", like a host that predates them.</summary>
        public Func<string?, Task<string>>? DashboardProvider { get; set; }
        public Func<string?, Task<string>>? AppsProvider      { get; set; }
        public Func<string?, Task<string>>? NvidiaProvider    { get; set; }

        /// <summary>The writes: (verb, argument) → reply line. Called only for a verified
        /// signature from a device holding Host management; the bridge has already checked both.</summary>
        public Func<string, string, string>? HostSettingWriter { get; set; }

        /// <summary>The Sessions tab's reads (10.0.0): (verb, argument, asking device's uniqueId or
        /// null) → reply line. Null answers "ERR", like a host that predates them.</summary>
        public Func<string, string, string?, string>? SessionsProvider { get; set; }

        /// <summary>The Library tab's read (10.0.0): LIBRARY — (verb, argument,
        /// asking device's uniqueId or null) → reply line. Its one action, LIBSYNC, goes through
        /// <see cref="HostSettingWriter"/> like the switches. Null answers "ERR".</summary>
        public Func<string, string, string?, string>? LibraryProvider { get; set; }

        /// <summary>StreamLight 9.0.0's Home (10.5.0): GAMEART &lt;16 hex&gt; — the game's wallpaper
        /// and logo as checked addresses, see <see cref="GameArt"/>. Read-only, gated like STATS.
        /// Null answers "ERR", like a host that predates it.</summary>
        public Func<string, Task<string>>? GameArtProvider { get; set; }

        /// <summary>The Hue Sync tab (10.1.0): (verb, argument, asking device's uniqueId or null) →
        /// reply line. HUESYNC is a read gated like STATS; HUEPAIR and SETHUE reach it only with a
        /// verified signature from a device holding Host management. Null answers "ERR".
        /// SECURITY.md, "Hue Sync (10.1.0)".</summary>
        public Func<string, string, string?, Task<string>>? HueProvider { get; set; }

        /// <summary>KEYBOARD (10.6.0): see <see cref="TouchKeyboard"/>. Called only for a verified
        /// signature. Null answers "ERR", like a host that predates it.</summary>
        public Func<Task<string>>? KeyboardToggler { get; set; }

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;
        private bool _disposed;

        public event Action? RestoreRequested;

        /// <summary>
        /// The host's link-speed state machine: serves NETINFO and executes SETSPEED.
        /// Null when no manageable wired adapter exists, in which case NETINFO reports
        /// an empty adapter and clients skip the whole flow.
        /// </summary>
        public LinkSpeedManager? LinkSpeed { get; set; }

        /// <summary>
        /// Raised when a SHUTDOWN / SHUTDOWN_UPDATE command is received from an
        /// authenticated StreamLight client. Powers off the host PC; the bool argument is
        /// true when pending Windows updates should be installed first ("Update and shut
        /// down"). Subscribe in App.xaml.cs.
        /// Both commands are destructive, so they are only ever raised for a command that
        /// carried a verified AUTH1 signature — never from the legacy/open code path.
        /// </summary>
        public event Action<bool>? ShutdownRequested;

        /// <summary>
        /// Raised for a verified POWER &lt;mode&gt; [UPDATE] (8.6.0): mode is one of the
        /// <see cref="HostPowerCapabilities"/> constants, already checked against what this
        /// machine supports; the bool asks for pending updates to be installed first (restart
        /// and shutdown only). Raised AFTER the reply has been written, so the client learns
        /// the command was taken before the host goes away.
        /// </summary>
        public event Action<string, bool>? PowerRequested;

        /// <summary>POWERCAPS reply. Set in App.xaml.cs; null answers "ERR".</summary>
        public Func<string>? PowerCapsProvider { get; set; }

        /// <summary>
        /// The clipboard shared with StreamLight (8.7.0). Null leaves the CLIP* verbs answering
        /// "ERR" and CAPS without a "clip=" token, exactly like a host that predates them.
        /// </summary>
        public ClipboardShare? Clipboard { get; set; }

        /// <summary>
        /// The microphone shared by StreamLight (10.8.0). Null leaves MICSTART and MICEND answering
        /// "ERR" and CAPS without a "mic=" token, like a host that predates them.
        /// </summary>
        public Mic.MicShare? Microphone { get; set; }

        /// <summary>Where the bridge listens. Only the tests (10.8.0) change it, to stay clear of a
        /// StreamTweak that is running.</summary>
        internal IPEndPoint ListenOn { get; set; } = new(IPAddress.Any, Port);

        /// <summary>
        /// Raised when an UPDATECHECK command is received: start an async Windows-update
        /// scan on the host. Not destructive; gated by RequireAuth like the read commands.
        /// </summary>
        public event Action? UpdateCheckRequested;

        /// <summary>
        /// Raised when an UPDATE_NOW &lt;scope&gt; command is received from an authenticated
        /// client: install the scanned updates ("SEC" or "ALL") and reboot if required.
        /// Destructive (reboots the host) — only ever raised for a verified AUTH1 signature.
        /// </summary>
        public event Action<string>? UpdateInstallRequested;

        /// <summary>
        /// Optional delegate returning the current Windows-update job state as JSON.
        /// Called when an UPDATEPROGRESS command arrives. Set in App.xaml.cs.
        /// </summary>
        public Func<string>? UpdateProgressProvider { get; set; }

        public void Start()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamTweakBridge));
            if (_listener != null) return;

            try
            {
                _cts = new CancellationTokenSource();
                _listener = new TcpListener(ListenOn);
                _listener.Start();
                _listenTask = ListenAsync(_cts.Token);
                DebugLog($"StreamTweakBridge listening on {ListenOn}");
            }
            catch (Exception ex)
            {
                DebugLog($"StreamTweakBridge failed to start: {ex.Message}");
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop(); // closes the socket → port released immediately
                _listener = null;
                _listenTask = null; // ListenAsync exits on its own on the thread pool
            }
            catch { }
        }

        private async Task ListenAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener!.AcceptTcpClientAsync(ct);

                    // Reject immediately (no queueing) once the concurrency cap is hit,
                    // so a flood of connections cannot accumulate accepted sockets.
                    if (!_connectionLimiter.Wait(0))
                    {
                        var peer = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                        NoteThrottled($"limit|{peer}",
                            $"StreamTweakBridge: connection limit reached — rejecting {peer}");
                        try { client.Dispose(); } catch { }
                        continue;
                    }

                    _ = HandleClientAsync(client, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        DebugLog($"StreamTweakBridge accept error: {ex.Message}");
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ReadTimeoutMs);
            CancellationToken token = timeoutCts.Token;

            try
            {
                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream))
                using (var writer = new StreamWriter(stream) { AutoFlush = true })
                {
                    string? first = await ReadLineLimitedAsync(reader, MaxFirstLineLength, token);
                    if (string.IsNullOrWhiteSpace(first))
                    {
                        await writer.WriteLineAsync("ERR");
                        return;
                    }
                    first = first.Trim();
                    var remote = client.Client.RemoteEndPoint as IPEndPoint;
                    // The local endpoint tells which of our NICs the client reached us on, so a
                    // SETSPEED arriving over Tailscale or Wi-Fi can be refused rather than
                    // renegotiating a LAN link the requester isn't even using.
                    var local  = client.Client.LocalEndPoint as IPEndPoint;

                    // ── CAPS: capability negotiation (always unauthenticated) ──────
                    if (first.Equals("CAPS", StringComparison.OrdinalIgnoreCase))
                    {
                        // "clip=" tells StreamLight's settings whether this host shares its clipboard,
                        // before any stream: a host without the token predates the feature. Harmless
                        // to reveal unauthenticated — it is a yes/no about a setting, not the clipboard.
                        string clip = Clipboard == null ? "" : ClipboardShare.Enabled ? " clip=on" : " clip=off";
                        // "host=1" = the verbs of StreamLight 8.0's host section exist (10.0.0); the
                        // version lets the client name the host as too old rather than missing.
                        string host = DashboardProvider == null ? "" : " host=1";
                        string ver  = string.IsNullOrEmpty(HostVersion) ? "" : $" ver={HostVersion}";
                        // "time=" (10.5.0, 04/12/2026): this PC's clock in Unix ms, so StreamLight can SAY
                        // when its own is off by more than the ±60 s the signatures allow — a SER9 at +67 s
                        // had every command refused and nothing on screen said why. Never used to sign:
                        // an unsigned clock must not move the window (Marcello's choice, SECURITY.md).
                        // "mic=" (10.8.0): whether a microphone can be shared with this host, or what is
                        // missing — "setup" = no virtual microphone here.
                        string mic  = Microphone == null ? "" : $" mic={Microphone.CapsToken}";
                        string time = $" time={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                        await writer.WriteLineAsync($"CAPS1 auth={(RequireAuth ? "required" : "optional")}{clip}{mic}{host}{ver}{time}");
                        return;
                    }

                    // ── ENROLL <uniqueId> <pin> <base64 name> + <base64 PEM cert> (unauthenticated) ──
                    if (first.StartsWith("ENROLL ", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] tok = first.Substring(7).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string uid = tok.Length > 0 ? tok[0] : "";
                        string pin = tok.Length > 1 ? tok[1] : "";
                        string name = DecodeClientName(tok.Length > 2 ? tok[2] : "", remote);
                        string? certB64 = await ReadLineLimitedAsync(reader, MaxPayloadLineLength, token);
                        EnrollResult res = AuthService?.Enroll(uid, certB64 ?? "", name, pin) ?? EnrollResult.Denied;
                        await writer.WriteLineAsync(res switch
                        {
                            EnrollResult.Approved => "ENROLLED",
                            EnrollResult.Denied   => "DENIED",
                            _                     => "PENDING",
                        });
                        return;
                    }

                    // ── AUTH1 <uid> <ts> <sig> + <command> (authenticated) ─────────
                    if (first.StartsWith("AUTH1 ", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string? cmdLine = await ReadLineLimitedAsync(reader, MaxCommandLineLength, token);
                        if (parts.Length != 4 || string.IsNullOrWhiteSpace(cmdLine))
                        {
                            await writer.WriteLineAsync("ERR_UNAUTHORIZED");
                            return;
                        }
                        string commandRaw = cmdLine.Trim();
                        string why = "";
                        bool ok;
                        if (!long.TryParse(parts[2], out long ts)) { ok = false; why = "timestamp is not a number"; }
                        else if (AuthService == null)              { ok = false; why = "no client list"; }
                        else ok = AuthService.TryVerify(parts[1], ts, parts[3], commandRaw, out why);
                        // When RequireAuth is off the bridge is open (legacy mode): an
                        // unverified signature falls through and the command still runs.
                        // When on, only an approved client's valid signature is accepted.
                        if (!ok && RequireAuth)
                        {
                            // The verb only (never its arguments): CLIPSET's payload is on the next line anyway.
                            string verb = commandRaw.Split(' ', 2)[0].ToUpperInvariant();
                            NoteThrottled($"reject|{remote?.Address}|{why}",
                                $"StreamTweakBridge: rejected unauthorized command from {remote?.Address} — {why} ({verb})");
                            await writer.WriteLineAsync("ERR_UNAUTHORIZED");
                            return;
                        }
                        // `ok` is the genuine signature-verification result. In open mode
                        // (RequireAuth off) a forged AUTH1 line falls through here with
                        // ok=false; destructive commands (SHUTDOWN) gate on this flag, so
                        // they never fire on an unverified signature regardless of RequireAuth.
                        await ProcessCommandAsync(commandRaw.ToUpperInvariant(), reader, writer, remote, local, parts[1], ok, token);
                        return;
                    }

                    // ── Legacy bare command ────────────────────────────────────────
                    if (RequireAuth)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated '{first.ToUpperInvariant()}' from {remote} (RequireAuth on)");
                        await writer.WriteLineAsync("ERR_UNAUTHORIZED");
                        return;
                    }
                    await ProcessCommandAsync(first.ToUpperInvariant(), reader, writer, remote, local, clientId: null, authenticated: false, token);
                }
            }
            catch (OperationCanceledException)
            {
                // Idle timeout or service shutdown — drop the connection silently.
            }
            catch (InvalidDataException)
            {
                DebugLog("StreamTweakBridge: input exceeded size limit — connection dropped");
            }
            catch (Exception ex)
            {
                DebugLog($"StreamTweakBridge client handler error: {ex.Message}");
            }
            finally
            {
                try { _connectionLimiter.Release(); } catch { }
            }
        }

        // Executes a verified (or, when RequireAuth is off, a legacy) command.
        // SESSIONDATA consumes its JSON payload from a following line.
        // `authenticated` is true only when the command arrived with a verified AUTH1
        // signature; destructive commands (SHUTDOWN) require it regardless of RequireAuth.
        private async Task ProcessCommandAsync(
            string command, StreamReader reader, StreamWriter writer,
            IPEndPoint? remote, IPEndPoint? local, string? clientId, bool authenticated, CancellationToken token)
        {
            // Routine traffic: STATUS/STATS poll at ~1 Hz whenever a client has the host list
            // open, and SESSIONDATA arrives every second for the whole session. Logging every
            // expected packet said nothing and drowned the anomalies. Rejections, unknown
            // verbs and parse failures below stay unconditional.
            DebugLogger.Verbose($"StreamTweakBridge received: {command} from {remote}");

            // A streaming client polls STATS every second: any verified command keeps its
            // clipboard key alive, and silence lets it expire.
            if (authenticated && clientId != null)
                Clipboard?.Touch(clientId);

            // Split off an optional argument (only UPDATE_NOW carries one). For every other
            // command verb == command, so the existing exact-match cases are unaffected.
            int sp = command.IndexOf(' ');
            string verb = sp < 0 ? command : command.Substring(0, sp);
            string arg  = sp < 0 ? "" : command.Substring(sp + 1).Trim();

            switch (verb)
            {
                // PREPARE was removed in 8.1.0. It meant "apply the target you have configured",
                // and the host no longer configures one — the client picks the speed and names it
                // in SETSPEED. A pre-4.6.0 client therefore gets no automatic switch, which is the
                // documented compatibility cost of dropping the log-triggered path.

                case "NETINFO":
                {
                    // 10.5.0: and which kind of card this client reached us on (StreamLight 9.0.0's
                    // host link badge: cable, Wi-Fi, Tailscale).
                    string via = NetworkManager.MediumOf(local?.Address, LinkSpeed?.AdapterName);
                    await writer.WriteLineAsync(LinkSpeed?.ToNetInfoJson(via)
                        ?? "{\"v\":1,\"adapter\":\"\",\"via\":" + System.Text.Json.JsonSerializer.Serialize(via)
                           + ",\"current_mbps\":0,\"state\":\"idle\",\"allow_client_control\":false,\"session_active\":false,\"switched\":false,\"supported\":[]}");
                    break;
                }

                case "SETSPEED":
                {
                    // Changes host system state and briefly drops its connectivity: gate on the
                    // verified-signature flag, like UPDATECHECK, not merely on RequireAuth.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated SETSPEED from {remote}");
                        await writer.WriteLineAsync("ERR_UNAUTHORIZED");
                        break;
                    }
                    if (LinkSpeed == null)
                    {
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    if (!long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out long wanted) || wanted <= 0)
                    {
                        DebugLog($"StreamTweakBridge: malformed SETSPEED argument '{arg}' from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }

                    string who = ResolveClientLabel(clientId, remote);
                    var result = LinkSpeed.RequestSpeed(wanted, who, local?.Address);
                    await writer.WriteLineAsync(result switch
                    {
                        SpeedRequestResult.Accepted    => "OK",
                        SpeedRequestResult.NotAllowed  => "ERR_NOT_ALLOWED",
                        SpeedRequestResult.Unsupported => "ERR_UNSUPPORTED",
                        SpeedRequestResult.Busy        => "ERR_BUSY",
                        SpeedRequestResult.NotLan      => "ERR_NOT_LAN",
                        _                              => "ERR_NO_ADAPTER"
                    });
                    break;
                }

                case "RESTORE":
                    RestoreRequested?.Invoke();
                    await writer.WriteLineAsync("OK");
                    break;

                case "SHUTDOWN":
                case "SHUTDOWN_UPDATE":
                    // Destructive: powers off the host. Require a verified signature even
                    // in open mode — a forged/unauthenticated SHUTDOWN must never fire.
                    // SHUTDOWN_UPDATE adds SHUTDOWN_INSTALL_UPDATES (staged updates only, see above).
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated {command} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    ShutdownRequested?.Invoke(command == "SHUTDOWN_UPDATE");
                    await writer.WriteLineAsync("OK");
                    break;

                case "POWERCAPS":
                    // Read-only: what the client may offer for this host. Gated like STATS.
                    await writer.WriteLineAsync(PowerCapsProvider?.Invoke() ?? "ERR");
                    break;

                case "POWER":
                {
                    // Destructive, exactly like SHUTDOWN: never on an unverified signature.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated {command} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    string[] words = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string mode = words.Length > 0 ? words[0].ToLowerInvariant() : "";
                    bool withUpdates = words.Length > 1 && words[1] == "UPDATE";
                    bool canUpdate = mode == HostPowerCapabilities.Restart || mode == HostPowerCapabilities.Shutdown;
                    if (words.Length > 2 || (words.Length == 2 && !withUpdates)
                        || !HostPowerCapabilities.IsSupported(mode) || (withUpdates && !canUpdate))
                    {
                        DebugLog($"StreamTweakBridge: POWER '{arg}' not supported on this host (from {remote})");
                        await writer.WriteLineAsync("ERR_UNSUPPORTED");
                        break;
                    }
                    // Reply first: the host may be gone a moment later.
                    await writer.WriteLineAsync("OK");
                    PowerRequested?.Invoke(mode, withUpdates);
                    break;
                }

                case "UPDATESTATE":
                    string updateState = UpdateStateProvider?.Invoke() ?? "{\"pending\":false}";
                    await writer.WriteLineAsync(updateState);
                    break;

                case "LOCKSTATE":
                    // Whether a lock/logon screen is up, so the client knows whether to offer
                    // its PIN pad and whether a PIN it sent worked. Read-only, so gated like
                    // STATS rather than like SETSPEED. A host that predates the verb answers
                    // ERR, which the client reads as "no unlock flow available".
                    string lockState = LockStateProvider?.Invoke()
                                       ?? "{\"v\":1,\"locked\":false}";
                    await writer.WriteLineAsync(lockState);
                    break;

                case "UNLOCKBEGIN":
                case "UNLOCKEND":
                    // Changes how the host treats the next session, so it takes a verified
                    // signature: an unauthenticated peer must not be able to make sessions
                    // vanish from the history.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated {command} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    UnlockSessionMarked?.Invoke(command == "UNLOCKBEGIN");
                    await writer.WriteLineAsync("OK");
                    break;

                case "KEYBOARD":
                {
                    // Puts something on this screen, so a verified signature even in open mode. No
                    // Host management: it changes no setting, and a client that streams can already
                    // press any key here.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated KEYBOARD from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    await writer.WriteLineAsync(KeyboardToggler != null ? await KeyboardToggler() : "ERR");
                    break;
                }

                case "UPDATECHECK":
                    // Triggers a real Windows-update scan on the host (network + CPU) and
                    // reveals pending updates, so gate it on a verified signature too — not
                    // just RequireAuth — as defense-in-depth if the bridge is ever opened.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated UPDATECHECK from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    UpdateCheckRequested?.Invoke();
                    await writer.WriteLineAsync("OK");
                    break;

                case "UPDATE_NOW":
                    // Destructive: installs updates and reboots. Require a verified signature
                    // even in open mode, exactly like SHUTDOWN.
                    if (!authenticated)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated UPDATE_NOW from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    UpdateInstallRequested?.Invoke(string.IsNullOrWhiteSpace(arg) ? "SEC" : arg.ToUpperInvariant());
                    await writer.WriteLineAsync("OK");
                    break;

                case "UPDATEPROGRESS":
                    string updateProgress = UpdateProgressProvider?.Invoke() ?? "{\"phase\":\"IDLE\"}";
                    await writer.WriteLineAsync(updateProgress);
                    break;

                case "STATUS":
                    string status = StatusProvider?.Invoke() ?? "UNKNOWN";
                    await writer.WriteLineAsync(status);
                    break;

                case "STATS":
                    string stats = StatsProvider?.Invoke() ?? "STATS_UNAVAILABLE";
                    await writer.WriteLineAsync(stats);
                    break;

                case "GAMESTATE":
                    // How far along the launch is, so the client can keep its curtain up until the
                    // game is actually on screen. Read-only and non-destructive, so it is gated
                    // like STATS rather than like SETSPEED. A host that doesn't know answers
                    // "idle" and the client simply shows no curtain.
                    string gameState = GameStateProvider?.Invoke()
                                       ?? "{\"v\":1,\"phase\":\"idle\"}";
                    await writer.WriteLineAsync(gameState);
                    break;

                case "GAMEALIVE":
                    // 9.2.3. Asked by StreamLight a few seconds after a Quit: is the game it
                    // launched still running? The streaming server can report the app ended while
                    // the game lives on (an Xbox app game it could not terminate). Read-only, gated
                    // like GAMESTATE. "known":false is an answer the client reads as "say nothing".
                    string gameAlive = GameAliveProvider?.Invoke()
                                       ?? "{\"v\":1,\"known\":false,\"running\":false}";
                    await writer.WriteLineAsync(gameAlive);
                    break;

                case "LASTSESSION":
                    // The host's last finished session, so the client can show it on its own
                    // home screen. Read-only, so it is gated like STATS: an approved client
                    // may read it, and a host that predates the verb answers ERR — which the
                    // client reads as "nothing to show", never as an error worth reporting.
                    string lastSession = LastSessionProvider?.Invoke()
                                         ?? "{\"v\":1,\"has\":false}";
                    await writer.WriteLineAsync(lastSession);
                    break;

                case "APPSTORES":
                    string appStores = AppStoresProvider?.Invoke() ?? "{}";
                    await writer.WriteLineAsync(appStores);
                    break;

                case "TAILSCALE":
                    string tailscale = TailscaleProvider?.Invoke() ?? "NOT_DETECTED";
                    await writer.WriteLineAsync(tailscale);
                    break;

                case "SESSIONID":
                    string sessionId = SessionLogger.ActiveSessionId ?? "NONE";
                    await writer.WriteLineAsync(sessionId);
                    break;

                case "SESSIONDATA":
                    string? payload = await ReadLineLimitedAsync(reader, MaxPayloadLineLength, token);
                    if (string.IsNullOrWhiteSpace(payload))
                    {
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    try
                    {
                        var batch = JsonSerializer.Deserialize<ClientBatch>(payload,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        // The device is named only when its signature checked out (10.0.0): it is
                        // what the session history records as the session's client.
                        if (batch != null)
                            SessionDataReceived?.Invoke(batch, authenticated ? clientId : null);
                        await writer.WriteLineAsync("OK");
                    }
                    catch
                    {
                        DebugLog("StreamTweakBridge: failed to parse SESSIONDATA payload");
                        await writer.WriteLineAsync("ERR");
                    }
                    break;

                case "CLIPKEY":
                case "CLIPSET":
                case "CLIPGET":
                case "CLIPEND":
                {
                    // CLIPSET's sealed payload is read before any check, so a refusal never
                    // leaves the line unread on the stream.
                    string? sealedLine = verb == "CLIPSET"
                        ? await ReadLineLimitedAsync(reader, MaxPayloadLineLength, token)
                        : null;

                    // Moves data on and off this machine: a verified signature, always.
                    if (!authenticated || clientId == null || Clipboard == null || AuthService == null)
                    {
                        if (!authenticated) DebugLog($"StreamTweakBridge: rejected unauthenticated {verb} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    string reply = verb switch
                    {
                        "CLIPKEY" => Clipboard.HandleKey(clientId, key => AuthService.WrapForClient(clientId, key)),
                        "CLIPSET" => await Clipboard.HandleSetAsync(clientId, sealedLine),
                        "CLIPGET" => await Clipboard.HandleGetAsync(clientId),
                        _         => await Clipboard.HandleEndAsync(clientId),
                    };
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "MICSTART":
                case "MICEND":
                {
                    // A voice that this PC's apps will hear: a verified signature, always. Not Host
                    // management: it changes no setting, and a device that streams already types here.
                    if (!authenticated || clientId == null || Microphone == null || AuthService == null)
                    {
                        if (!authenticated) DebugLog($"StreamTweakBridge: rejected unauthenticated {verb} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    await writer.WriteLineAsync(verb == "MICSTART"
                        ? Microphone.HandleStart(clientId, key => AuthService.WrapForClient(clientId, key))
                        : Microphone.HandleEnd(clientId));
                    break;
                }

                // ── StreamLight 8.0's host section (10.0.0) ───────────────────────────
                case "DASHBOARD":
                case "APPS":
                case "NVIDIA":
                {
                    // Read-only, gated like STATS. Each reply names the device's own permission,
                    // so the client draws the switches live or greyed without a second round trip.
                    var provider = verb switch
                    {
                        "DASHBOARD" => DashboardProvider,
                        "APPS"      => AppsProvider,
                        _           => NvidiaProvider,
                    };
                    string reply = "ERR";
                    try { if (provider != null) reply = await provider(authenticated ? clientId : null); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} provider failed: {ex.Message}"); }
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "SESSIONS":
                case "SESSION":
                case "SERIES":
                case "COVER":
                {
                    // Read-only, gated like STATS. The device is passed so "this device" can be told
                    // apart from the rest of the history.
                    string reply = "ERR";
                    try { if (SessionsProvider != null) reply = SessionsProvider(verb, arg, authenticated ? clientId : null); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} provider failed: {ex.Message}"); }
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "LIBRARY":
                {
                    // Read-only, gated like STATS: games by a hex id. No covers: StreamLight shows its
                    // own box art, the host page's (21/10/2026).
                    string reply = "ERR";
                    try { if (LibraryProvider != null) reply = LibraryProvider(verb, arg, authenticated ? clientId : null); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} provider failed: {ex.Message}"); }
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "GAMEART":
                {
                    // Read-only, gated like STATS (10.5.0): a game named by the same 16 hex as
                    // LIBRARY — never a name on the wire. The reply is two addresses the host has
                    // checked; the client downloads the pictures itself.
                    string reply = "ERR";
                    bool hex = arg.Length == 16 && arg.All(Uri.IsHexDigit);
                    try { if (GameArtProvider != null && hex) reply = await GameArtProvider(arg); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} provider failed: {ex.Message}"); }
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "HUESYNC":
                case "HUEPAIR":
                case "SETHUE":
                {
                    // HUESYNC reads, gated like STATS. The two writes change this host: a verified
                    // signature and Host management, as for the switches below. SETHUE passes the
                    // signer on because "give way to this device" records which device that is.
                    if (verb != "HUESYNC")
                    {
                        if (!authenticated || clientId == null)
                        {
                            DebugLog($"StreamTweakBridge: rejected unauthenticated {verb} from {remote}");
                            await writer.WriteLineAsync("ERR");
                            break;
                        }
                        if (AuthService == null || !AuthService.HasHostManagement(clientId))
                        {
                            DebugLog($"StreamTweakBridge: {verb} refused — {ResolveClientLabel(clientId, remote)} has no Host management");
                            await writer.WriteLineAsync("ERR_NO_MANAGEMENT");
                            break;
                        }
                    }
                    string reply = "ERR";
                    try { if (HueProvider != null) reply = await HueProvider(verb, arg, authenticated ? clientId : null); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} failed: {ex.Message}"); }
                    if (verb != "HUESYNC")
                        DebugLog($"StreamTweakBridge: {verb} {arg} from {ResolveClientLabel(clientId, remote)} → {reply}");
                    await writer.WriteLineAsync(reply);
                    break;
                }

                case "SETAUDIO":
                case "SETAPP":
                case "SETSENTINEL":
                case "LIBSYNC":    // Sync and restart (10.0.0): no argument; SECURITY.md
                case "DELETESESSION":   // 10.0.6: one session out of the history, by id
                {
                    // Changes a setting of this host: a verified signature AND the permission this
                    // host granted that device. Arguments are switches and ids, never a path or a
                    // command — the writer only flips state that already exists here.
                    if (!authenticated || clientId == null)
                    {
                        DebugLog($"StreamTweakBridge: rejected unauthenticated {verb} from {remote}");
                        await writer.WriteLineAsync("ERR");
                        break;
                    }
                    if (AuthService == null || !AuthService.HasHostManagement(clientId))
                    {
                        DebugLog($"StreamTweakBridge: {verb} refused — {ResolveClientLabel(clientId, remote)} has no Host management");
                        await writer.WriteLineAsync("ERR_NO_MANAGEMENT");
                        break;
                    }
                    string reply = "ERR";
                    try { if (HostSettingWriter != null) reply = HostSettingWriter(verb, arg); }
                    catch (Exception ex) { DebugLog($"StreamTweakBridge: {verb} failed: {ex.Message}"); }
                    DebugLog($"StreamTweakBridge: {verb} {arg} from {ResolveClientLabel(clientId, remote)} → {reply}");
                    await writer.WriteLineAsync(reply);
                    break;
                }

                default:
                    DebugLog($"StreamTweakBridge unknown command: {command}");
                    await writer.WriteLineAsync("ERR");
                    break;
            }
        }

        // Decodes the optional base64 client hostname sent with ENROLL into the device
        // label (the bare device name, e.g. "Foggy-Ally"). Falls back to the remote IP for
        // older clients that don't send a name. Newlines stripped and length capped so a
        // hostile peer cannot inject control characters or an oversized label.
        // Label shown in the host UI ("switched by …"). Prefers the approved client's friendly
        // name over its IP, which is what the user recognises.
        private string ResolveClientLabel(string? clientId, IPEndPoint? remote)
        {
            string? name = clientId != null ? AuthService?.GetClientName(clientId) : null;
            return !string.IsNullOrWhiteSpace(name)
                ? name!
                : remote?.Address.ToString() ?? "a client";
        }

        private static string DecodeClientName(string base64Name, IPEndPoint? remote)
        {
            if (!string.IsNullOrEmpty(base64Name))
            {
                try
                {
                    string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64Name))
                        .Replace("\r", "").Replace("\n", "").Trim();
                    if (decoded.Length > 64) decoded = decoded.Substring(0, 64);
                    if (decoded.Length > 0) return decoded;
                }
                catch { }
            }
            return remote != null ? remote.Address.ToString() : "StreamLight";
        }

        // Reads a single '\n'-terminated line, capping the length at maxChars so an
        // unbounded line cannot be buffered into memory (OOM guard). '\r' is ignored
        // and the supplied token enforces the idle timeout. Returns null on EOF with
        // no data; throws InvalidDataException when the cap is exceeded.
        private static async Task<string?> ReadLineLimitedAsync(
            StreamReader reader, int maxChars, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var buf = new char[1];
            while (true)
            {
                int n = await reader.ReadAsync(buf.AsMemory(0, 1), ct);
                if (n == 0)
                    return sb.Length == 0 ? null : sb.ToString();

                char c = buf[0];
                if (c == '\n')
                    return sb.ToString();
                if (c == '\r')
                    continue;
                if (sb.Length >= maxChars)
                    throw new InvalidDataException("line exceeds maximum length");
                sb.Append(c);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _cts?.Dispose();
            _connectionLimiter.Dispose();
            _disposed = true;
        }

        private static void DebugLog(string message) => DebugLogger.Log(message);

        // ── Log lines that a misbehaving client can repeat hundreds of times a second ──
        //
        // 10.4.3 (StreamTweak #17): a client caught in a loop wrote 32,746 identical "rejected" lines in
        // 13 minutes, ~500 a second, and the 133 "connection limit" lines among them were the only
        // other thing in the file. Each distinct line (key = what + who + why) is now written once,
        // then counted; a later occurrence after QuietMs writes how many were skipped and starts over.
        // A NEW reason from the same client is a new key, so it is never hidden behind an old one.
        private const long QuietMs = 30_000;
        private readonly object _quietLock = new();
        private readonly Dictionary<string, (long lastMs, int skipped)> _quiet = new();

        private void NoteThrottled(string key, string line)
        {
            long now = Environment.TickCount64;
            int skipped;
            lock (_quietLock)
            {
                if (_quiet.TryGetValue(key, out var e) && now - e.lastMs < QuietMs)
                {
                    _quiet[key] = (e.lastMs, e.skipped + 1);
                    return;
                }
                skipped = e.skipped;          // default (0, 0) when the key is new
                _quiet[key] = (now, 0);
                // Bounded: a flood from many addresses cannot grow the table without end.
                if (_quiet.Count > 256)
                    foreach (var stale in _quiet.Where(kv => now - kv.Value.lastMs >= QuietMs)
                                                .Select(kv => kv.Key).ToList())
                        _quiet.Remove(stale);
            }
            DebugLog(skipped > 0 ? $"{line} — and {skipped} more like it since the last such line" : line);
        }
    }
}
