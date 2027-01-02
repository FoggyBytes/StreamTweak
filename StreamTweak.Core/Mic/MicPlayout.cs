using System;

namespace StreamTweak.Mic
{
    /// <summary>What a microphone session did, for the line written at its end. Counts only.</summary>
    public readonly record struct MicPlayoutStats(long Received, long Recovered, long Lost, long Late,
                                                  long RanDry, long Skipped, long Stretched);

    /// <summary>
    /// The short queue between the network and the virtual microphone (10.8.0). Packets go in as they
    /// arrive, samples come out at the pace of the audio device, and the two are never quite in step.
    ///
    /// <para>It starts two frames (20 ms) deep, on top of the ~30 ms the device itself holds. Every
    /// time it runs dry the depth grows by one frame, up to eight; half a minute without that takes
    /// one back. The client's clock and this one drift apart as well: a queue that stays too deep has
    /// two frames blended into one, a queue that stays too thin plays one frame longer.</para>
    ///
    /// <para>A lost frame comes from the next packet, which carries it too. When that one is missing as
    /// well the last frame is played backwards, fading, for 30 ms at most: it joins what was playing
    /// without a click, which a plain repeat does not.</para>
    ///
    /// <para>Thread-safe: the network writes, the audio thread reads.</para>
    /// </summary>
    public sealed class MicPlayout
    {
        internal const int StartDepth = 2;
        internal const int DeepestStart = 8;
        internal const int Overflow = 16;
        private const int Slots = 64;
        private const int ConcealFrames = 3;
        private const int JoinSamples = 60;              // 2.5 ms
        private const int DriftWindow = 200;             // 2 s
        private const int CalmFrames = 3_000;            // 30 s
        private const int N = MicPacket.FrameSamples;

        private readonly object _lock = new();
        private readonly short[][] _frames = new short[Slots][];
        private readonly ulong[] _tags = new ulong[Slots];     // the counter held in the slot, 0 = none
        private readonly bool[] _silent = new bool[Slots];

        private ulong _highest;      // newest counter received
        private ulong _next;         // next one to play
        private bool _playing;
        private int _target = StartDepth;

        private readonly short[] _last = new short[N];   // what was played last, for the joins
        private bool _hasLast;
        private int _tail;                               // samples of _last already replayed
        private int _concealed;

        private int _windowFrames, _windowMin = int.MaxValue, _calm;

        private readonly short[] _out = new short[N];
        private int _outPos = N;

        private long _received, _recovered, _lost, _late, _ranDry, _skipped, _stretched;

        public MicPlayout()
        {
            for (int i = 0; i < Slots; i++) _frames[i] = new short[N];
        }

        public MicPlayoutStats Stats
        {
            get { lock (_lock) return new(_received, _recovered, _lost, _late, _ranDry, _skipped, _stretched); }
        }

        internal int Target { get { lock (_lock) return _target; } }
        internal int Depth  { get { lock (_lock) return DepthNow(); } }

        // ── In ────────────────────────────────────────────────────────────────

        /// <summary>A muted packet: the client is there, and has nothing to say.</summary>
        public void PushMuted(ulong counter)
        {
            lock (_lock)
            {
                _received++;
                if (!Admit(counter)) return;
                Store(counter, default, silent: true);
            }
        }

        /// <summary>An audio packet: its frame and the one before it.</summary>
        public void Push(ulong counter, ReadOnlySpan<short> current, ReadOnlySpan<short> before)
        {
            lock (_lock)
            {
                _received++;
                bool first = _highest == 0;
                // Read before Admit: the frame it repeats may still be due when its own is late.
                ulong repeated = counter - 1;
                if (!Admit(counter)) return;
                if (!first && repeated >= _next && _tags[repeated % Slots] != repeated)
                {
                    Store(repeated, before, silent: false);
                    _recovered++;
                }
                Store(counter, current, silent: false);
            }
        }

        // False for a frame whose moment has passed.
        private bool Admit(ulong counter)
        {
            if (_highest == 0) _next = counter;
            else if (counter < _next) { _late++; return false; }
            else if (counter - _next >= Slots)
            {
                // Seconds are missing, not frames: start over from here.
                _next = counter;
                _playing = false;
            }
            if (counter > _highest) _highest = counter;
            return true;
        }

        private void Store(ulong counter, ReadOnlySpan<short> samples, bool silent)
        {
            int slot = (int)(counter % Slots);
            if (_tags[slot] == counter) return;
            _tags[slot] = counter;
            _silent[slot] = silent;
            if (silent) Array.Clear(_frames[slot]);
            else samples.CopyTo(_frames[slot]);
        }

        // ── Out ───────────────────────────────────────────────────────────────

        /// <summary>Fills <paramref name="into"/>, always completely: silence when there is nothing to play.</summary>
        public void Read(Span<short> into)
        {
            lock (_lock)
            {
                while (into.Length > 0)
                {
                    if (_outPos == N)
                    {
                        NextFrame();
                        _outPos = 0;
                    }
                    int take = Math.Min(into.Length, N - _outPos);
                    _out.AsSpan(_outPos, take).CopyTo(into);
                    _outPos += take;
                    into = into[take..];
                }
            }
        }

        private int DepthNow() => _highest >= _next && _highest != 0 ? (int)(_highest - _next) + 1 : 0;

        private bool Has(ulong counter) => _tags[counter % Slots] == counter;

        private void NextFrame()
        {
            int depth = DepthNow();

            if (!_playing)
            {
                // A muted packet closes the phrase: what is queued before it need not wait for more.
                bool closed = depth > 0 && Has(_highest) && _silent[_highest % Slots];
                if (depth < _target && !closed) { Silence(); return; }
                _playing = true;
                ResetDrift();
            }

            if (depth == 0)
            {
                if (_concealed == 0)
                {
                    _ranDry++;
                    _target = Math.Min(_target + 1, DeepestStart);
                    _calm = 0;
                }
                if (_concealed < ConcealFrames) Conceal();
                else { _playing = false; Silence(); }
                return;
            }

            if (depth > Overflow)
            {
                int drop = depth - _target;
                _next += (ulong)drop;
                _skipped += drop;
                depth = _target;
                ResetDrift();
            }

            if (!Has(_next))
            {
                _next++;
                _lost++;
                if (_concealed < ConcealFrames) Conceal(); else Silence();
                return;
            }

            if (_silent[_next % Slots])
            {
                _next++;
                if (_hasLast && _concealed < ConcealFrames) Fade(); else Silence();
                if (DepthNow() == 0) _playing = false;
                return;
            }

            if (++_calm >= CalmFrames)
            {
                _calm = 0;
                if (_target > StartDepth) _target--;
            }

            switch (Drift(depth))
            {
                case < 0 when _hasLast && _concealed == 0:
                    // Too thin: one frame more, and the queue gains its 10 ms.
                    _stretched++;
                    Continue(1, 1);
                    return;

                case > 0 when Has(_next + 1) && !_silent[(_next + 1) % Slots]:
                {
                    // Too deep: two frames in the time of one.
                    short[] a = _frames[_next % Slots], b = _frames[(_next + 1) % Slots];
                    for (int i = 0; i < N; i++) _out[i] = (short)((a[i] * (N - i) + b[i] * i) / N);
                    _next += 2;
                    _skipped++;
                    break;
                }

                default:
                    _frames[_next % Slots].CopyTo(_out, 0);
                    _next++;
                    break;
            }
            Played();
        }

        // The thinnest the queue has been over two seconds says which way the clocks are pulling:
        // jitter moves single readings, drift moves the whole window.
        private int Drift(int depth)
        {
            _windowMin = Math.Min(_windowMin, depth);
            if (++_windowFrames < DriftWindow) return 0;
            int min = _windowMin;
            ResetDrift();
            return min > _target + 1 ? 1 : min < _target - 1 ? -1 : 0;
        }

        private void ResetDrift()
        {
            _windowFrames = 0;
            _windowMin = int.MaxValue;
        }

        // ── Joins ─────────────────────────────────────────────────────────────

        // _out holds a real frame: blend its start into whatever was being played in its place, or
        // ease it in from silence, and remember it.
        private void Played()
        {
            if (_tail > 0 || !_hasLast)
            {
                double gain = _hasLast ? Level(_concealed) : 0;
                for (int i = 0; i < JoinSamples; i++)
                {
                    double was = _hasLast ? Echo(_tail + i) * gain : 0;
                    _out[i] = (short)((was * (JoinSamples - i) + _out[i] * i) / JoinSamples);
                }
            }
            _out.CopyTo(_last, 0);
            _hasLast = true;
            _tail = 0;
            _concealed = 0;
        }

        private void Conceal()
        {
            if (!_hasLast) { _concealed++; Silence(); return; }
            Continue(Level(_concealed), Level(_concealed + 1));
            _concealed++;
        }

        private void Fade()
        {
            Continue(Level(_concealed), 0);
            _hasLast = false;
            _tail = 0;
            _concealed = 0;
        }

        private static double Level(int concealed) => Math.Max(0, 1 - concealed / (double)ConcealFrames);

        private void Continue(double from, double to)
        {
            for (int i = 0; i < N; i++)
                _out[i] = (short)(Echo(_tail + i) * (from + (to - from) * i / N));
            _tail += N;
        }

        // The last frame read backwards from its end, then forwards, and so on: no jump anywhere.
        private short Echo(int i)
        {
            i %= 2 * (N - 1);
            return _last[i < N - 1 ? N - 2 - i : i - (N - 2)];
        }

        private void Silence()
        {
            Array.Clear(_out);
            _hasLast = false;
            _tail = 0;
            if (!_playing) _concealed = 0;
        }
    }
}
