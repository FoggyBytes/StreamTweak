using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace StreamTweak.Mic
{
    /// <summary>The virtual microphone the client's voice is played into.</summary>
    public interface IMicOutput
    {
        /// <summary>Whether there is one on this PC. Asked by CAPS, so it must be cheap.</summary>
        bool IsReady { get; }

        /// <summary>
        /// Opens it and plays from <paramref name="source"/> until the result is disposed.
        /// <paramref name="lost"/> is raised at most once, from any thread, if the device goes away.
        /// Null, with the reason, when it cannot be opened.
        /// </summary>
        IDisposable? Open(MicPlayout source, Action<string> lost, out string why);
    }

    /// <summary>
    /// Host side of the microphone shared by StreamLight (10.8.0, issue StreamLight #68): the voice of
    /// the device one streams to, in this PC's games and voice apps.
    ///
    /// <para>MICSTART and MICEND travel over the bridge like every other command and need a verified
    /// signature. The audio comes over UDP <see cref="Port"/>, open only while a microphone is in use,
    /// sealed with a key made for that MICSTART (<see cref="MicPacket"/>). Nothing is ever sent back.</para>
    ///
    /// <para>One microphone at a time. It ends with MICEND, with the stream, when the client is
    /// revoked, when sharing is switched off, when the virtual microphone goes away, or after
    /// 30 seconds without one valid packet (a muted client still sends one a second).</para>
    ///
    /// <para>Opening the virtual microphone can take seconds, and all of the above can happen meanwhile.
    /// Whatever ends a session also gives up the one being opened (<see cref="Attempt"/>), which then
    /// closes again and is refused with the reason, without ever having listened to the network.</para>
    ///
    /// <para>⚠️ Nothing here logs or keeps audio, at any level — counts only.</para>
    /// </summary>
    public sealed class MicShare : IDisposable
    {
        /// <summary>
        /// "Accept StreamLight's microphone". On by default, as the clipboard is: an approved device is
        /// already trusted with the keyboard of this PC, and its own switch starts OFF.
        /// </summary>
        public static bool Enabled { get; set; } = true;

        /// <summary>Next to the bridge's, and not one of the streaming server's: 47998 UDP is its video.</summary>
        public const int Port = 47997;

        internal const int DefaultIdleMs = 30_000;

        // A device silent for this long has gone without saying so, and no longer keeps another out.
        internal const int DefaultAbandonedMs = 5_000;

        private readonly IMicOutput _output;
        private readonly IPEndPoint _listenOn;
        private readonly int _idleMs, _abandonedMs;
        private readonly object _gate = new();      // one start or stop at a time, held while a device opens
        private readonly object _now = new();       // the two below; for a moment only, and taken after _gate
        private Attempt? _opening;
        private volatile Session? _session;
        private bool _disposed;

        /// <summary>Whether a real stream is running: not the one behind a PIN unlock. Unset = never.</summary>
        public Func<bool>? StreamIsLive { get; set; }

        /// <summary>A microphone started or stopped. Raised on any thread.</summary>
        public event Action? Changed;

        public MicShare(IMicOutput output) : this(output, new(IPAddress.Any, Port), DefaultIdleMs, DefaultAbandonedMs) { }

        internal MicShare(IMicOutput output, IPEndPoint listenOn, int idleMs, int abandonedMs)
        {
            _output = output;
            _listenOn = listenOn;
            _idleMs = idleMs;
            _abandonedMs = abandonedMs;
        }

        // ── What others ask ───────────────────────────────────────────────────

        /// <summary>For CAPS: "on", "off", or "setup" when this PC has no virtual microphone.</summary>
        public string CapsToken => !Enabled ? "off" : _output.IsReady ? "on" : "setup";

        /// <summary>
        /// The session in progress, for STATS, or "". Its id and not a yes: a client whose microphone
        /// was taken over by another device must see that the one in use is not its own.
        /// </summary>
        public string SessionId => _session?.SidHex ?? "";

        /// <summary>Whose microphone is in use, or null.</summary>
        public string? ClientId => _session?.ClientId;

        public bool IsMuted => _session?.Muted ?? false;

        internal MicPlayoutStats? CurrentStats => _session?.Playout.Stats;

        // ── Bridge verbs ──────────────────────────────────────────────────────

        /// <summary>
        /// MICSTART. Replaces this client's own microphone if it had one. The reply carries the key,
        /// wrapped for the client's certificate by <paramref name="wrapForClient"/>.
        /// </summary>
        public string HandleStart(string clientId, Func<byte[], string?> wrapForClient)
        {
            if (!Enabled) return Refuse(clientId, "ERR_NOT_ALLOWED");
            // Outside the gate: it looks at processes and sockets, and a stop must not wait for it.
            if (StreamIsLive?.Invoke() != true) return Refuse(clientId, "ERR_NO_STREAM");

            string reply;
            bool changed = false;
            lock (_gate)
            {
                if (_disposed) return "ERR";
                if (_session is { } current)
                {
                    bool own = string.Equals(current.ClientId, clientId, StringComparison.OrdinalIgnoreCase);
                    if (!own && current.QuietMs < _abandonedMs) return Refuse(clientId, "ERR_BUSY");
                    StopLocked(own ? "started again" : "abandoned, another device starts");
                    changed = true;
                }

                // Before the key is wrapped, which is where a client that is not approved is refused: an
                // approval taken back from here on finds this attempt.
                var attempt = new Attempt(clientId);
                lock (_now) _opening = attempt;
                try { reply = OpenLocked(attempt, wrapForClient); }
                finally { lock (_now) _opening = null; }
                changed |= _session != null;
            }
            if (changed) Changed?.Invoke();
            return reply;
        }

        private string OpenLocked(Attempt attempt, Func<byte[], string?> wrapForClient)
        {
            string clientId = attempt.ClientId;
            byte[] key = RandomNumberGenerator.GetBytes(MicPacket.KeyBytes);
            try
            {
                string? wrapped = wrapForClient(key);
                if (string.IsNullOrEmpty(wrapped)) return Refuse(clientId, "ERR");

                if (!TryBind(out Socket? socket, out string why))
                {
                    DebugLogger.Log($"[Mic] UDP {_listenOn.Port} cannot be opened: {why}");
                    return Refuse(clientId, "ERR_PORT");
                }

                var session = new Session(attempt, key, socket!);
                session.Device = _output.Open(session.Playout, reason => StopSoon(attempt, reason), out why);
                if (session.Device == null)
                {
                    session.Close();
                    DebugLogger.Log($"[Mic] no virtual microphone: {why}");
                    return Refuse(clientId, "ERR_NO_DEVICE");
                }

                // That took a while. What was true before it is asked again, also for what nobody announced.
                if (!Enabled) GiveUp(attempt, "sharing switched off", "ERR_NOT_ALLOWED");
                else if (StreamIsLive?.Invoke() != true) GiveUp(attempt, "the stream ended", "ERR_NO_STREAM");

                // In use, or given up: decided once, and seen whole by whoever stops it.
                (string Why, string Reply)? gaveUp;
                lock (_now)
                {
                    gaveUp = attempt.GivenUp;
                    _opening = null;
                    if (gaveUp == null) _session = session;
                }
                if (gaveUp is { } given)
                {
                    session.Close();
                    DebugLogger.Log($"[Mic] given up while opening: {given.Why}");
                    return Refuse(clientId, given.Reply);
                }

                session.Start(() => Receive(session));
                DebugLogger.Log($"[Mic] in use by {clientId}, UDP {session.LocalPort}");
                return $"{{\"v\":1,\"port\":{session.LocalPort},\"sid\":\"{session.SidHex}\",\"key\":\"{wrapped}\","
                     + $"\"rate\":{MicPacket.SampleRate},\"frame_ms\":{MicPacket.FrameMs}}}";
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        private void GiveUp(Attempt attempt, string why, string reply)
        {
            lock (_now) attempt.GivenUp ??= (why, reply);
        }

        /// <summary>MICEND. Ends this client's microphone; another client's is left alone.</summary>
        public string HandleEnd(string clientId)
        {
            StopIf(a => string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase), "ended by the client", "ERR_NO_STREAM");
            return "OK";
        }

        // ── Ends ──────────────────────────────────────────────────────────────

        /// <summary>Whoever's it is. Returns once it is closed, and one that was opening too.</summary>
        public void Stop(string why)
        {
            StopIf(_ => true, why, "ERR_NO_STREAM");
            lock (_gate) { }
        }

        /// <summary>
        /// The approvals have changed: the microphone of a device that has none any more ends, in use or
        /// still opening. ⚠️ Asked of the one there is at that moment, never read first and stopped after:
        /// in between it may have become another device's.
        /// </summary>
        public void StopRevoked(Func<string, bool> isApproved) =>
            StopIf(a => !isApproved(a.ClientId), "the device was revoked", "ERR_UNAUTHORIZED");

        /// <summary>
        /// A client has just disconnected. StreamLight sends MICEND itself, so this is for the one that
        /// could not. Looked at again a moment later: a stream that restarts at once, or another
        /// device's, keeps its microphone.
        /// </summary>
        public void StreamEnded(int graceMs = 3_000)
        {
            Attempt? which;
            lock (_now) which = _opening ?? _session?.Attempt;
            if (which == null) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(graceMs).ConfigureAwait(false);
                if (StreamIsLive?.Invoke() != true) StopIf(a => ReferenceEquals(a, which), "the stream ended", "ERR_NO_STREAM");
            });
        }

        private string Refuse(string clientId, string reply)
        {
            DebugLogger.Log($"[Mic] {clientId}: {reply}");
            return reply;
        }

        // One still opening is only told: HandleStart closes it, and nobody waits here for the device.
        private void StopIf(Func<Attempt, bool> which, string why, string reply)
        {
            lock (_now)
            {
                if (_opening is { } attempt && which(attempt)) attempt.GivenUp ??= (why, reply);
                if (_session is not { } there || !which(there.Attempt)) return;
            }
            lock (_gate)
            {
                if (_session is not { } session || !which(session.Attempt)) return;
                StopLocked(why);
            }
            Changed?.Invoke();
        }

        private void StopLocked(string why)
        {
            var session = _session!;
            lock (_now) _session = null;
            session.Close();
            var s = session.Playout.Stats;
            DebugLogger.Log($"[Mic] off ({why}): {s.Received} packets, {s.Recovered} frames recovered, {s.Lost} lost, "
                          + $"{s.Late} late, {s.RanDry} times dry, {s.Skipped} skipped, {s.Stretched} stretched, "
                          + $"{session.Refused} refused");
        }

        // From the session's own threads, which Close() waits for: never on them.
        private void StopSoon(Attempt attempt, string why) =>
            Task.Run(() => StopIf(a => ReferenceEquals(a, attempt), why, "ERR_NO_DEVICE"));

        public void Dispose()
        {
            lock (_now)
                if (_opening is { } attempt) attempt.GivenUp ??= ("StreamTweak closes", "ERR");
            lock (_gate)
            {
                _disposed = true;
                if (_session != null) StopLocked("StreamTweak closes");
            }
        }

        // ── Network ───────────────────────────────────────────────────────────

        // IPv4 only, as the bridge: the client reaches both at the same address.
        private bool TryBind(out Socket? socket, out string why)
        {
            socket = null;
            why = "";
            Socket? s = null;
            try
            {
                s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    ExclusiveAddressUse = true,
                    ReceiveBufferSize = 64 * 1024,
                    ReceiveTimeout = 500,
                };
                s.Bind(_listenOn);
                socket = s;
                return true;
            }
            catch (SocketException ex)
            {
                s?.Dispose();
                why = ex.Message;
                return false;
            }
        }

        private void Receive(Session session)
        {
            // One byte more than the longest packet: a longer one fills it, and is refused by its size.
            byte[] packet = new byte[MicPacket.AudioPacketBytes + 1];
            byte[] audio = new byte[MicPacket.AudioBytes];
            var window = new MicReplayWindow();

            while (!session.Closed)
            {
                if (!Enabled) { StopSoon(session.Attempt, "sharing switched off"); return; }
                if (session.QuietMs > _idleMs) { StopSoon(session.Attempt, "no packets"); return; }

                int length;
                try { length = session.Socket.Receive(packet); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut) { continue; }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize) { session.Refused++; continue; }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    if (!session.Closed) StopSoon(session.Attempt, $"network: {ex.Message}");
                    return;
                }

                var p = packet.AsSpan(0, length);
                if (!MicPacket.TryReadHeader(p, session.Sid, out ulong counter, out bool muted)
                    || !window.IsNew(counter)
                    || !MicPacket.TryOpen(session.Gcm, p, audio))
                {
                    session.Refused++;
                    continue;
                }
                window.Accept(counter);
                session.Heard(counter, muted, out bool changed);

                if (muted) session.Playout.PushMuted(counter);
                else
                {
                    // Little endian on the wire, as this PC.
                    var samples = MemoryMarshal.Cast<byte, short>(audio);
                    session.Playout.Push(counter, samples[..MicPacket.FrameSamples], samples[MicPacket.FrameSamples..]);
                }
                if (changed) Changed?.Invoke();
            }
        }

        /// <summary>One MICSTART, from before its device is open to the end of its session: what "this
        /// microphone" means to whoever wants it stopped.</summary>
        private sealed class Attempt(string clientId)
        {
            public readonly string ClientId = clientId;
            /// <summary>Under _now: set while it was still opening. The first reason stays.</summary>
            public (string Why, string Reply)? GivenUp;
        }

        private sealed class Session
        {
            public readonly Attempt Attempt;
            public readonly byte[] Sid = RandomNumberGenerator.GetBytes(MicPacket.SidBytes);
            public readonly string SidHex;
            public readonly Socket Socket;
            public readonly int LocalPort;
            public readonly AesGcm Gcm;
            public readonly MicPlayout Playout = new();
            public IDisposable? Device;
            public long Refused;

            private Thread? _thread;
            private long _heardAt = Environment.TickCount64;
            private volatile bool _muted, _closed;
            private ulong _newest;

            public Session(Attempt attempt, byte[] key, Socket socket)
            {
                Attempt = attempt;
                SidHex = Convert.ToHexString(Sid).ToLowerInvariant();
                Socket = socket;
                LocalPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
                Gcm = new AesGcm(key, MicPacket.TagBytes);
            }

            public string ClientId => Attempt.ClientId;
            public bool Muted  => _muted;
            public bool Closed => _closed;
            public long QuietMs => Environment.TickCount64 - Interlocked.Read(ref _heardAt);

            /// <summary>A valid packet. Only the newest says whether it is muted: one that comes late, and
            /// may still fill a gap in the sound, is about a moment already gone.</summary>
            public void Heard(ulong counter, bool muted, out bool changed)
            {
                Interlocked.Exchange(ref _heardAt, Environment.TickCount64);
                changed = counter > _newest && muted != _muted;
                if (counter <= _newest) return;
                _newest = counter;
                _muted = muted;
            }

            public void Start(ThreadStart receive)
            {
                _thread = new Thread(receive) { IsBackground = true, Name = "Mic receive", Priority = ThreadPriority.AboveNormal };
                _thread.Start();
            }

            /// <summary>Never from the session's own threads.</summary>
            public void Close()
            {
                _closed = true;
                Socket.Dispose();                     // wakes the receive
                bool ended = _thread?.Join(2_000) ?? true;
                try { Device?.Dispose(); } catch (Exception ex) { DebugLogger.Log($"[Mic] closing the device: {ex.Message}"); }
                // Still in use by a receive that did not end: left to the collector.
                if (ended) Gcm.Dispose();
            }
        }
    }
}
