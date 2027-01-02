using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using StreamTweak.Mic;

namespace StreamTweak.Tests;

/// <summary>
/// The shared microphone's host side (10.8.0): packets, queue, session over a real UDP socket on
/// loopback, default microphone, and the bridge verbs end to end. No audio device is touched, except
/// by M90, which runs only when STREAMTWEAK_TEST_MIC=1.
/// </summary>
public static class MicTests
{
    private const int N = MicPacket.FrameSamples;

    public static IEnumerable<TestCase> Cases()
    {
        // ── Packet ────────────────────────────────────────────────────────────
        yield return new("M01", "Packets are byte for byte those of another AES-GCM library", _ =>
        {
            // Made with Node's crypto (OpenSSL): key 00..1f, session a1b2c3d4, samples i*64-15360.
            using var gcm = new AesGcm(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), 16);
            byte[] sid = Convert.FromHexString("a1b2c3d4"), audio = new byte[MicPacket.AudioBytes];
            for (int i = 0; i < 480; i++) BitConverter.TryWriteBytes(audio.AsSpan(i * 2), (short)(i * 64 - 15360));

            byte[] p = MicPacket.Seal(gcm, sid, 0x0102030405, false, audio);
            Check.Equal(992, p.Length, "size");
            Check.Equal("6348c8d6444bf298e9ac0f3902418270646fef6defa6556f48b1b748f05d7193",
                        Convert.ToHexString(SHA256.HashData(p)).ToLowerInvariant(), "audio packet");
            Check.Equal("534d0101a1b2c3d4000000000000000727027f86f6b3ba7bc8338dc479da55f0",
                        Convert.ToHexString(MicPacket.Seal(gcm, sid, 7, true, default)).ToLowerInvariant(), "muted packet");
        });

        yield return new("M02", "Any changed byte, another session or another key is refused", _ =>
        {
            var c = new Client();
            byte[] good = c.Audio(5, Tone(1), Tone(0));
            Check.True(Opens(good, c.Sid, c.Gcm), "the untouched one opens");
            for (int i = 0; i < good.Length; i++)
            {
                byte[] bad = (byte[])good.Clone();
                bad[i] ^= 0x01;
                Check.True(!Opens(bad, c.Sid, c.Gcm), $"byte {i} changed");
            }
            using var other = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
            Check.True(!Opens(good, c.Sid, other), "another key");
            Check.True(!Opens(good, [9, 9, 9, 9], c.Gcm), "another session");
        });

        yield return new("M03", "Wrong sizes, versions, flags and counter zero are refused without the key", dir =>
        {
            var c = new Client();
            byte[] good = c.Audio(5, Tone(1), Tone(0));
            bool Header(byte[] p) => MicPacket.TryReadHeader(p, c.Sid, out _, out _);
            Check.True(Header(good), "good");
            foreach (int size in new[] { 0, 1, 16, 31, 33, 991 }) Check.True(!Header(good[..size]), $"{size} bytes");
            Check.True(!Header([.. good, 0]), "one byte too many");
            foreach (var (at, value) in new[] { (0, 0), (1, 0), (2, 2), (3, 1), (3, 2), (3, 0x80) })
            {
                byte[] bad = (byte[])good.Clone();
                bad[at] = (byte)value;
                Check.True(!Header(bad), $"byte {at} = {value}");
            }
            Check.True(!Header(c.Audio(0, Tone(1), Tone(0))), "counter zero");
        });

        yield return new("M04", "A packet is taken once, out of order within 64, never older", _ =>
        {
            var w = new MicReplayWindow();
            bool Take(ulong n) { if (!w.IsNew(n)) return false; w.Accept(n); return true; }
            Check.True(Take(1) && Take(2) && !Take(2) && !Take(1), "once each");
            Check.True(Take(10) && Take(9) && !Take(9) && Take(3), "out of order");
            Check.True(Take(100) && Take(37) && !Take(36) && !Take(10), "63 back yes, 64 back no");
            Check.True(Take(ulong.MaxValue) && !Take(100) && Take(ulong.MaxValue - 1), "a long jump");
        });

        // ── Queue ─────────────────────────────────────────────────────────────
        yield return new("M10", "With nothing lost what goes in comes out, sample for sample", _ =>
        {
            var q = new MicPlayout();
            var sent = Enumerable.Range(0, 500).Select(Tone).ToArray();
            var heard = Run(q, sent, _ => true);
            Same(sent, heard, from: 1, to: 490);
            Check.Equal(0L, q.Stats.Lost + q.Stats.RanDry + q.Stats.Skipped + q.Stats.Stretched, "nothing mended");
        });

        yield return new("M11", "One packet lost in ten is not heard at all", _ =>
        {
            var q = new MicPlayout();
            var sent = Enumerable.Range(0, 500).Select(Tone).ToArray();
            var heard = Run(q, sent, i => i % 10 != 5);
            Same(sent, heard, from: 1, to: 490);
            Check.Equal(50L, q.Stats.Recovered, "recovered from the next packet");
            Check.Equal(0L, q.Stats.Lost, "lost");
        });

        yield return new("M12", "Two or more lost in a row are covered without a click", _ =>
        {
            foreach (int burst in new[] { 2, 3, 4 })
            {
                var q = new MicPlayout();
                var sent = Enumerable.Range(0, 300).Select(Tone).ToArray();
                // The queue is only two deep, so a burst also runs it dry: both mends are exercised.
                var heard = Run(q, sent, i => i % 50 < 50 - burst);
                Check.True(q.Stats.Lost + q.Stats.RanDry > 0, $"{burst}: something had to be mended");
                int step = Steepest(heard), natural = Steepest(sent.SelectMany(f => f).ToArray());
                Check.True(step < natural * 3, $"{burst} lost: steepest step {step}, the voice's own {natural}");
            }
        });

        yield return new("M13", "Packets in the wrong order, and twice, come out in order and once", _ =>
        {
            var q = new MicPlayout();
            var sent = Enumerable.Range(0, 200).Select(Tone).ToArray();
            var heard = new List<short>();
            q.Push(1, sent[0], Zero);
            q.Push(2, sent[1], sent[0]);
            for (int i = 2; i < 200; i += 2)
            {
                if (i + 1 < 200) q.Push((ulong)i + 2, sent[i + 1], sent[i]);
                q.Push((ulong)i + 1, sent[i], sent[i - 1]);
                q.Push((ulong)i + 1, sent[i], sent[i - 1]);
                heard.AddRange(Read(q, N));
                heard.AddRange(Read(q, N));
            }
            Same(sent, heard.ToArray(), from: 1, to: 190, delay: 0);
        });

        yield return new("M14", "A queue that runs dry gets deeper, and calms down again", _ =>
        {
            var q = new MicPlayout();
            ulong n = 0;
            void Push() { n++; q.Push(n, Tone((int)n), Tone((int)n - 1)); }
            Push(); Push();
            Check.Equal(MicPlayout.StartDepth, q.Target, "at the start");
            for (int pause = 0; pause < 10; pause++)
            {
                for (int i = 0; i < 20; i++) { Push(); Read(q, N); }
                for (int i = 0; i < 25; i++) Read(q, N);
            }
            Check.Equal(MicPlayout.DeepestStart, q.Target, "never beyond the deepest");
            for (int i = 0; i < 21_000; i++) { Push(); Read(q, N); }
            Check.Equal(MicPlayout.StartDepth, q.Target, "after three and a half quiet minutes");
            Check.True(q.Depth <= MicPlayout.StartDepth + 2, $"and the delay went down with it ({q.Depth})");
        });

        yield return new("M15", "Clocks that drift apart do not build up delay, nor gaps", _ =>
        {
            foreach (double speed in new[] { 1.001, 0.999 })
            {
                var q = new MicPlayout();
                ulong n = 0;
                double due = 2;
                int deepest = 0, dryAtFirst = 0;
                const int frames = 60_000;            // ten minutes
                for (int i = 0; i < frames; i++)
                {
                    for (due += speed; due >= 1; due--) { n++; q.Push(n, Tone((int)n), Tone((int)n - 1)); }
                    Read(q, N);
                    if (i > 1_000) deepest = Math.Max(deepest, q.Depth);
                    if (i == 1_000) dryAtFirst = (int)q.Stats.RanDry;
                }
                var s = q.Stats;
                Check.True(deepest <= 8, $"x{speed}: {deepest} frames deep at most");
                Check.True(speed < 1 || s.Skipped is > 40 and < 90, $"x{speed}: {s.Skipped} skipped for 60 too many");
                Check.True(s.RanDry <= 40, $"x{speed}: dry {s.RanDry} times in ten minutes");
                Check.Equal(0L, s.Lost, $"x{speed}: lost");
            }
        });

        yield return new("M16", "Muted is silence at once, and not a fault", _ =>
        {
            var q = new MicPlayout();
            for (int i = 1; i <= 50; i++) { q.Push((ulong)i, Tone(i), Tone(i - 1)); Read(q, N); }
            q.PushMuted(51);
            var tail = Read(q, N * 4);
            Check.True(Steepest(tail) < 3 * Steepest(Tone(1).Concat(Tone(2)).ToArray()), "fades, does not cut");
            for (ulong m = 52; m < 60; m++)
            {
                q.PushMuted(m);
                Check.True(Read(q, N * 100).All(x => x == 0), "nothing while muted");
            }
            Check.Equal(0L, q.Stats.RanDry, "muted is not running dry");

            // One word after another: the first frames after unmuting, and a word shorter than the queue.
            q.Push(60, Tone(60), Zero);
            q.PushMuted(61);
            Check.True(Read(q, N * 3).Any(x => x != 0), "a word of one frame is played, not kept waiting");
        });

        yield return new("M17", "A burst after a stall does not leave the voice behind", _ =>
        {
            var q = new MicPlayout();
            ulong n = 0;
            void Push() { n++; q.Push(n, Tone((int)n), Tone((int)n - 1)); }
            for (int i = 0; i < 20; i++) { Push(); Read(q, N); }
            for (int i = 0; i < 40; i++) Push();          // 400 ms at once
            Read(q, N);
            Check.True(q.Depth <= 3, $"{q.Depth} frames left");
            Check.True(q.Stats.Skipped >= 36, $"{q.Stats.Skipped} skipped");
        });

        yield return new("M18", "Starts again after a long gap, and a late packet is only late", _ =>
        {
            var q = new MicPlayout();
            for (int i = 1; i <= 20; i++) { q.Push((ulong)i, Tone(i), Tone(i - 1)); Read(q, N); }
            q.Push(5_000, Tone(1), Tone(0));
            q.Push(5_001, Tone(2), Tone(1));
            q.Push(5_002, Tone(3), Tone(2));
            Check.True(Read(q, N * 4).Any(x => x != 0), "plays the new part");
            long late = q.Stats.Late;
            q.Push(21, Tone(21), Tone(20));
            Check.Equal(late + 1, q.Stats.Late, "late");
        });

        yield return new("M19", "Reading in any size gives the same sound", _ =>
        {
            short[] Play(int[] sizes)
            {
                var q = new MicPlayout();
                var got = new List<short>();
                int due = 0, k = 0;
                for (int i = 1; i <= 100; i++)
                {
                    q.Push((ulong)i, Tone(i), Tone(i - 1));
                    for (due += N; due >= sizes[k % sizes.Length]; k++) { int s = sizes[k % sizes.Length]; got.AddRange(Read(q, s)); due -= s; }
                }
                return [.. got.SkipWhile(x => x == 0).Take(80 * N)];
            }
            Check.True(Play([N]).SequenceEqual(Play([1, 7, 100, 53, 441 % N])), "the same samples");
        });

        // ── Session ───────────────────────────────────────────────────────────
        yield return new("M20", "MICSTART opens, the voice sent over UDP reaches the microphone", _ =>
        {
            using var host = new Host();
            var c = host.Start("device-a");
            Check.Equal(c.SidHex, host.Share.SessionId, "STATS names the session");
            Check.Equal(24_000, c.Rate, "rate");
            Check.Equal(10, c.FrameMs, "frame");
            for (int i = 1; i <= 60; i++) c.Send(c.Audio((ulong)i, Tone(i), Tone(i - 1)));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 60, "60 packets");
            // 60 at once are more than the queue keeps: the newest must be the ones played.
            var heard = Read(host.Output.Source!, N * 6);
            Check.True(Contains(heard, Tone(59).AsSpan(JoinFree)), "the latest frames come out");
            Check.Equal("OK", host.Share.HandleEnd("device-a"), "MICEND");
            Check.Equal("", host.Share.SessionId, "over");
            Check.Equal(1, host.Output.Closed, "the device was let go");
        });

        yield return new("M21", "Junk, forged, copied and stolen packets change nothing", _ =>
        {
            using var host = new Host();
            var c = host.Start("device-a");
            byte[] first = c.Audio(1, Tone(1), Tone(0));
            c.Send(first);
            c.Send(first);                                                         // a copy
            c.Send([]);
            c.Send(new byte[40]);
            c.Send(new byte[1_400]);
            byte[] forged = c.Audio(ulong.MaxValue, Tone(1), Tone(0));             // would push the window to its end
            forged[500] ^= 1;
            c.Send(forged);
            var thief = new Client { Port = c.Port, Sid = c.Sid };                 // reads the header, lacks the key
            thief.Send(thief.Audio(2, Tone(9), Tone(9)));
            for (int i = 2; i <= 5; i++) c.Send(c.Audio((ulong)i, Tone(i), Tone(i - 1)));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 5, "the five real ones, and no other");
            Thread.Sleep(50);
            Check.Equal(5L, host.Share.CurrentStats!.Value.Received, "still five");
            Check.Equal(c.SidHex, host.Share.SessionId, "the session goes on");
        });

        yield return new("M22", "Refused with its reason: switched off, no stream, no device, port taken, no certificate", _ =>
        {
            using var host = new Host();
            string Ask() => host.Share.HandleStart("device-a", new Client().Wrap);
            host.Live = false;
            Check.Equal("ERR_NO_STREAM", Ask(), "no stream");
            host.Live = true;
            host.Share.StreamIsLive = null;
            Check.Equal("ERR_NO_STREAM", Ask(), "nobody to say there is one");
            host.Share.StreamIsLive = () => true;
            host.Output.Missing = true;
            Check.Equal("ERR_NO_DEVICE", Ask(), "no device");
            Check.Equal("setup", host.Share.CapsToken, "and CAPS says so");
            host.Output.Missing = false;
            Check.Equal("ERR", host.Share.HandleStart("device-a", _ => null), "not approved");
            MicShare.Enabled = false;
            try
            {
                Check.Equal("ERR_NOT_ALLOWED", Ask(), "switched off");
                Check.Equal("off", host.Share.CapsToken, "CAPS");
            }
            finally { MicShare.Enabled = true; }
            Check.Equal("on", host.Share.CapsToken, "CAPS, ready");
            Check.Equal("", host.Share.SessionId, "nothing was left open");

            using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
            taken.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            using var late = new Host(((IPEndPoint)taken.LocalEndPoint!).Port);
            Check.Equal("ERR_PORT", late.Share.HandleStart("device-a", new Client().Wrap), "port taken");
        });

        yield return new("M23", "One device at a time; one that vanished does not keep the others out", _ =>
        {
            using var host = new Host(abandonedMs: 300);
            var a = host.Start("device-a");
            Check.Equal("ERR_BUSY", host.Share.HandleStart("device-b", new Client().Wrap), "in use");
            Check.Equal("OK", host.Share.HandleEnd("device-b"), "another's MICEND");
            Check.Equal(a.SidHex, host.Share.SessionId, "ends nothing");
            Thread.Sleep(400);
            var b = host.Start("device-b");
            Check.Equal("device-b", host.Share.ClientId, "taken over");
            Check.True(a.SidHex != b.SidHex, "and the first can tell");
            Check.Equal(1, host.Output.Closed, "the first device was let go");
        });

        yield return new("M24", "Ends by itself after a silence; a muted device is not silent", _ =>
        {
            using var host = new Host(idleMs: 700);
            var c = host.Start("device-a");
            for (int i = 1; i <= 6; i++) { c.Send(c.Muted((ulong)i)); Thread.Sleep(250); }
            Check.Equal(c.SidHex, host.Share.SessionId, "1.5 s muted");
            Check.True(host.Share.IsMuted, "and known to be muted");
            c.Send(c.Audio(7, Tone(1), Zero));
            host.Until(() => !host.Share.IsMuted, "speaking again");
            host.AllClosed(1, "ends after 0.7 s of nothing", 3_000);
        });

        yield return new("M25", "Starting again changes key and session; the old packets are dead", _ =>
        {
            using var host = new Host();
            var one = host.Start("device-a");
            var two = host.Start("device-a");
            Check.True(one.SidHex != two.SidHex && !one.Key.SequenceEqual(two.Key), "new session, new key");
            one.Port = two.Port;
            one.Send(one.Audio(1, Tone(1), Tone(0)));
            two.Send(two.Audio(1, Tone(1), Tone(0)));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 1, "only the new one's");
            Thread.Sleep(50);
            Check.Equal(1L, host.Share.CurrentStats!.Value.Received, "still one");
        });

        yield return new("M26", "Ends when switched off, when the device goes away, and with the stream", _ =>
        {
            using var host = new Host();
            host.Start("device-a");
            MicShare.Enabled = false;
            try { host.AllClosed(1, "switched off"); }
            finally { MicShare.Enabled = true; }

            host.Start("device-a");
            host.Output.Lost!("unplugged");
            host.AllClosed(2, "device gone");

            var c = host.Start("device-a");
            host.Share.StreamEnded(50);
            Thread.Sleep(200);
            Check.Equal(c.SidHex, host.Share.SessionId, "a stream that is back at once keeps it");
            host.Live = false;
            host.Share.StreamEnded(50);
            host.AllClosed(3, "no stream, no microphone");
        });

        yield return new("M27", "Starts and stops from many sides at once leave nothing open", _ =>
        {
            using var host = new Host();
            Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                string id = "device-" + i % 3;
                host.Share.HandleStart(id, new Client().Wrap);
                if (i % 2 == 0) host.Share.HandleEnd(id);
                if (i % 7 == 0) host.Output.Lost?.Invoke("unplugged");
            });
            host.Share.Dispose();
            Check.Equal("", host.Share.SessionId, "none");
            Check.Equal(host.Output.Opened, host.Output.Closed, "every device opened was let go");
            Check.Equal("ERR", host.Share.HandleStart("device-a", new Client().Wrap), "and none starts after");
        });

        // ── Default microphone ────────────────────────────────────────────────
        yield return new("M28", "A stream that ends while the microphone is still opening leaves none open", _ =>
        {
            using var host = new Host();
            Check.Equal("ERR_NO_STREAM", host.StartWhile("device-a", () =>
            {
                host.Live = false;
                host.Share.StreamEnded(10);
            }), "announced");
            host.AllClosed(1);
            host.Live = true;
            Check.Equal("ERR_NO_STREAM", host.StartWhile("device-a", () => host.Live = false), "and not announced");
            host.AllClosed(2);

            // The look after the grace, told from the two of the start by what flows with its task: it waits
            // for the microphone to be in use, however long that takes here, and finds the stream as set.
            host.Live = true;
            var afterGrace = new AsyncLocal<bool>();
            using var looked = new ManualResetEventSlim(false);
            bool back = true;
            host.Share.StreamIsLive = () =>
            {
                if (!afterGrace.Value) return true;
                SpinWait.SpinUntil(() => host.Share.SessionId != "", 5_000);
                looked.Set();
                return back;
            };
            void Ends()
            {
                afterGrace.Value = true;
                host.Share.StreamEnded(0);
                afterGrace.Value = false;
            }
            string reply = host.StartWhile("device-a", Ends);
            Check.True(looked.Wait(5_000), "looked at after the grace");
            Check.Equal(Client.From(reply).SidHex, host.Share.SessionId, "one that is back at once keeps it, as when in use");
            host.Share.HandleEnd("device-a");
            host.AllClosed(3);

            back = false;
            Client.From(host.StartWhile("device-a", Ends));
            host.AllClosed(4, "the grace runs out after it has opened: it ends then");
        });

        yield return new("M38", "Revoked, switched off, stopped or unplugged while opening: refused with the reason, nothing left", _ =>
        {
            using var host = new Host();
            int told = 0;
            host.Share.Changed += () => Interlocked.Increment(ref told);
            Check.Equal("ERR_UNAUTHORIZED", host.StartWhile("device-a", () => host.Share.StopRevoked(id => id != "device-a")), "revoked");
            host.AllClosed(1);
            try { Check.Equal("ERR_NOT_ALLOWED", host.StartWhile("device-a", () => MicShare.Enabled = false), "switched off"); }
            finally { MicShare.Enabled = true; }
            host.AllClosed(2);
            Check.Equal("ERR_NO_STREAM", host.StartWhile("device-a", () => host.Share.HandleEnd("device-a")), "MICEND");
            host.AllClosed(3);
            Task? sleeping = null;
            Check.Equal("ERR_NO_STREAM", host.StartWhile("device-a", () =>
            {
                sleeping = Task.Run(() => host.Share.Stop("the host sleeps"));
                Check.True(!sleeping.Wait(150), "a stop waits for the device to be closed");
            }), "the host sleeps");
            Check.True(sleeping!.Wait(2_000), "and then returns");
            host.AllClosed(4);
            Check.Equal(0, told, "never in use, so nothing was said");

            string reply = host.StartWhile("device-a", () =>
            {
                host.Share.StopRevoked(id => id != "device-b");
                host.Share.HandleEnd("device-b");
            });
            Check.Equal(Client.From(reply).SidHex, host.Share.SessionId, "another device's revocation or end changes nothing");
            Check.Equal(1, told, "in use: said");
            host.Share.StopRevoked(id => id != "device-a");
            Check.Equal("", host.Share.SessionId, "revoked while in use");
            Check.Equal(2, told, "said");

            host.Start("device-a");
            host.Output.Missing = true;
            Check.Equal("ERR_NO_DEVICE", host.Share.HandleStart("device-a", new Client().Wrap), "started again, and the device is gone");
            Check.Equal(4, told, "the first one's end is said too");
        });

        yield return new("M42", "While a device is still closing no session is in use, and the next one waits for it", _ =>
        {
            using var host = new Host();
            using var let = new ManualResetEventSlim(false);
            using var closing = new ManualResetEventSlim(false);
            host.Start("device-a");
            host.Output.Closing = () => { closing.Set(); let.Wait(5_000); };
            var ending = Task.Run(() => host.Share.HandleEnd("device-a"));
            Task<string>? next = null;
            try
            {
                Check.True(closing.Wait(2_000), "closing");
                Check.Equal("", host.Share.SessionId, "no longer in use");
                Check.Equal(0, host.Output.Closed, "and not closed yet: whoever counts must wait for both");
                next = Task.Run(() => host.Share.HandleStart("device-b", new Client().Wrap));
                Check.True(!next.Wait(150), "the next one waits");
                Check.Equal(1, host.Output.Opened, "two are never open at once");
            }
            finally { host.Output.Closing = null; let.Set(); }
            Check.True(ending.Wait(2_000) && next!.Wait(2_000), "then both go on");
            Check.Equal(1, host.Output.Closed, "the first is closed");
            Check.Equal(Client.From(next!.Result).SidHex, host.Share.SessionId, "the second in use");
        });

        yield return new("M39", "What ends one device's microphone does not end the next one's", _ =>
        {
            using var host = new Host();
            host.Start("device-a");
            host.Live = false;
            host.Share.StreamEnded(200);                  // late: by then it is another device's
            host.Share.HandleEnd("device-a");
            host.Live = true;
            var b = host.Start("device-b");
            host.Live = false;
            Thread.Sleep(400);
            Check.Equal(b.SidHex, host.Share.SessionId, "the stream of the first ended");
            host.Share.StopRevoked(id => id == "device-b");
            Check.Equal(b.SidHex, host.Share.SessionId, "the first was revoked");
            host.Share.StreamEnded(10);
            host.AllClosed(2, "its own end does");
        });

        yield return new("M29", "A late voice packet does not unmute what is shown", _ =>
        {
            using var host = new Host();
            var c = host.Start("device-a");
            c.Send(c.Muted(2));
            host.Until(() => host.Share.IsMuted, "muted");
            c.Send(c.Audio(1, Tone(1), Zero));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 2, "the late one arrived");
            Thread.Sleep(50);
            Check.True(host.Share.IsMuted, "still muted");
            // And the other way round: a late mute, after the voice is back.
            c.Send(c.Audio(4, Tone(4), Tone(3)));
            host.Until(() => !host.Share.IsMuted, "speaking");
            c.Send(c.Muted(3));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 4, "the late mute arrived");
            Thread.Sleep(50);
            Check.True(!host.Share.IsMuted, "still speaking");
        });

        yield return new("M37", "Nothing is changed when what was there cannot be written down", _ =>
        {
            var w = new Windows("headset", "headset", "webcam") { ReadOnly = true };
            var s = w.Switcher();
            s.Switch("virtual");
            Check.Equal("headset headset webcam", w.Now, "left alone");
            s.Restore();
            Check.Equal("headset headset webcam", w.Now, "and after");

            w.ReadOnly = false;
            Check.True(s.Switch("virtual"), "once it can be, it is the default one");
            w.ReadOnly = true;
            s.Restore();                                  // the note cannot be crossed out
            Check.Equal("headset headset webcam", w.Now, "back all the same");
            w.Ids[0] = "studio";
            w.Switcher().RestoreLeftOver();
            Check.Equal("studio headset webcam", w.Now, "and the old note undoes nothing later");
        });

        yield return new("M41", "The restore at startup leaves alone a microphone in use or opening", _ =>
        {
            var w = new Windows("headset", "headset", "webcam") { Note = "virtual\n0|old" };
            var s = w.Switcher();
            Task? startup = null;
            w.OnSet = () => startup ??= Task.Run(s.RestoreLeftOver);        // in the middle of the change
            Check.True(s.Switch("virtual"), "the default one");
            Check.True(startup!.Wait(2_000), "the one at startup ends");
            s.RestoreLeftOver();
            Check.Equal("virtual virtual virtual", w.Now, "still in use");
            w.Ids[1] = "studio";                          // chosen in Windows meanwhile
            s.Restore();
            Check.Equal("headset studio webcam", w.Now, "back at the end, but for the user's choice");

            s.Switch("virtual");
            w.Switcher().RestoreLeftOver();               // killed, and started again
            Check.Equal("headset studio webcam", w.Now, "and back at the next start");
            Check.True(!new Windows("virtual", "virtual", "virtual").Switcher().Switch("virtual"), "there by the user's choice: not ours to announce");
        });

        yield return new("M30", "The default microphones change and come back", _ =>
        {
            var w = new Windows("headset", "headset", "webcam");
            var s = w.Switcher();
            s.Switch("virtual");
            Check.Equal("virtual virtual virtual", w.Now, "in use");
            Check.True(w.Note.Length > 0, "written down");
            s.Restore();
            Check.Equal("headset headset webcam", w.Now, "back");
            Check.Equal("", w.Note, "crossed out");
        });

        yield return new("M31", "They come back at the next start after StreamTweak was killed", _ =>
        {
            var w = new Windows("headset", "headset", "webcam");
            w.Switcher().Switch("virtual");
            w.Switcher().RestoreLeftOver();                       // another process, same note
            Check.Equal("headset headset webcam", w.Now, "back");

            w.Switcher().Switch("virtual");
            w.Switcher().Switch("virtual");               // started again without the restore
            w.Switcher().RestoreLeftOver();
            Check.Equal("headset headset webcam", w.Now, "the real ones, not the virtual one");
        });

        yield return new("M32", "Written down before the first change", _ =>
        {
            var w = new Windows("headset", "headset", "webcam");
            w.OnSet = () => Check.True(w.Note.Contains("0|headset") && w.Note.Contains("2|webcam"), "the note comes first");
            w.Switcher().Switch("virtual");
        });

        yield return new("M33", "A choice the user made is left alone", _ =>
        {
            var w = new Windows("headset", "virtual", "webcam");
            var s = w.Switcher();
            s.Switch("virtual");
            w.Ids[0] = "studio";                          // changed in Windows while in use
            s.Restore();
            Check.Equal("studio virtual webcam", w.Now, "theirs stay, ours go back");
            Check.Equal("", w.Note, "crossed out");
        });

        yield return new("M34", "A microphone unplugged meanwhile comes back when it can", _ =>
        {
            var w = new Windows("headset", "webcam", "webcam");
            var s = w.Switcher();
            s.Switch("virtual");
            w.Missing.Add("headset");
            s.Restore();
            Check.Equal("virtual webcam webcam", w.Now, "the others are back");
            s.Switch("virtual");                          // used again before it is plugged in
            w.Missing.Clear();
            s.Restore();
            Check.Equal("headset webcam webcam", w.Now, "and then it too");
        });

        yield return new("M35", "A damaged note, or a PC with no microphone, does no harm", _ =>
        {
            foreach (string note in new[] { "x", "virtual\n", "virtual\nzero|a\n9|b\n|c", "\n\n\n" })
            {
                var w = new Windows("headset", "headset", "webcam") { Note = note };
                w.Switcher().RestoreLeftOver();
                Check.Equal("headset headset webcam", w.Now, note.Replace('\n', '/'));
            }
            var none = new Windows(null, null, null);
            none.Switcher().Switch("virtual");
            Check.Equal("", none.Note, "nothing to note");
        });

        // ── Bridge ────────────────────────────────────────────────────────────
        yield return new("M36", "At sign-in, before Windows' audio is up, the note is kept", _ =>
        {
            var w = new Windows("virtual", "virtual", "virtual") { Note = "virtual\n0|headset\n1|headset\n2|webcam" };
            string?[] later = [.. w.Ids];
            Array.Clear(w.Ids);
            w.Switcher().RestoreLeftOver();
            Check.True(w.Note.Length > 0, "still noted");
            later.CopyTo(w.Ids, 0);
            w.Switcher().RestoreLeftOver();
            Check.Equal("headset headset webcam", w.Now, "back once it is up");
            Check.Equal("", w.Note, "crossed out");
        });

        yield return new("M40", "Over the bridge: signed it starts, and nobody else can", dir =>
        {
            using var rsa = RSA.Create(2048);
            string pem = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)).ExportCertificatePem();
            var auth = new BridgeAuthService(dir.File("bridgeclients.json"));
            auth.Enroll("device-a", Convert.ToBase64String(Encoding.UTF8.GetBytes(pem)), "Device A", "1234");

            using var host = new Host();
            int port = FreeTcpPort();
            using var bridge = new StreamTweakBridge { AuthService = auth, RequireAuth = true, Microphone = host.Share, ListenOn = new(IPAddress.Loopback, port) };
            bridge.Start();
            long last = 0;
            string Signed(string id, string command)
            {
                long now = last = Math.Max(last + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string sig = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes($"{id}\n{now}\n{command}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                return Ask(port, $"AUTH1 {id} {now} {sig}\n{command}\n");
            }

            Check.True(Ask(port, "CAPS\n").Contains(" mic=on "), "CAPS");
            Check.Equal("ERR_UNAUTHORIZED", Ask(port, "MICSTART\n"), "unsigned");
            Check.Equal("ERR_UNAUTHORIZED", Signed("device-a", "MICSTART"), "asked for, not approved yet");
            auth.Approve("device-a");
            Check.Equal("ERR_UNAUTHORIZED", Ask(port, $"AUTH1 device-a {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} AAAA\nMICSTART\n"), "forged signature");
            Check.Equal("", host.Share.SessionId, "nothing started");

            var c = Client.From(Signed("device-a", "MICSTART"), rsa);
            c.Send(c.Audio(1, Tone(1), Tone(0)));
            host.Until(() => host.Share.CurrentStats!.Value.Received == 1, "the key in the reply is the one in use");
            Check.Equal("ERR_UNAUTHORIZED", Ask(port, "MICEND\n"), "unsigned end");
            Check.Equal(c.SidHex, host.Share.SessionId, "goes on");
            Check.Equal("OK", Signed("device-a", "MICEND"), "signed end");
            Check.Equal("", host.Share.SessionId, "over");

            bridge.Microphone = null;
            Check.Equal("ERR", Signed("device-a", "MICSTART"), "a host without it");
            Check.True(!Ask(port, "CAPS\n").Contains("mic="), "and its CAPS");
        });

        // ── The real device, only when asked ──────────────────────────────────
        // ── The driver ────────────────────────────────────────────────────────
        yield return new("M50", "Only Steam's own file, inside the folder, may be installed", dir =>
        {
            string root = Path.Combine(dir.Path, "Common Files"), folder = Path.Combine(root, "Steam", "drivers"), inf = Path.Combine(folder, "x.inf");
            Directory.CreateDirectory(folder);
            Check.Equal("not there", SteamMicDriver.Problem(inf, root), "missing");

            File.WriteAllText(inf, "[Steam.NTamd64]\r\n%Name%=SteamStreamingMicrophone, root\\steamstreamingmicrophone \r\n");
            Check.Equal(null, SteamMicDriver.Problem(inf, root), "Steam's");
            Check.Equal("outside Program Files", SteamMicDriver.Problem(inf, Path.Combine(dir.Path, "Common")), "a folder whose name only begins the same");
            Check.Equal("not there", SteamMicDriver.Problem(inf, ""), "no Program Files");

            File.WriteAllText(inf, "%Name%=SteamStreamingMicrophone,ROOT\\SteamStreamingMicrophoneEvil\r\n");
            Check.Equal("another device's", SteamMicDriver.Problem(inf, root), "another hardware id");

            // A junction needs no rights, unlike a symbolic link.
            string real = Path.Combine(dir.Path, "elsewhere"), link = Path.Combine(root, "Linked");
            Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real, "x.inf"), "%Name%=S,ROOT\\SteamStreamingMicrophone\r\n");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
                p.WaitForExit();
            Check.True(Directory.Exists(link), "the junction is there");
            Check.Equal("a link", SteamMicDriver.Problem(Path.Combine(link, "x.inf"), root), "through a link");
            Directory.Delete(link);
        });

        yield return new("M91", "Setting it up gives all six default devices back (STREAMTWEAK_TEST_MIC=1)", _ =>
        {
            if (Environment.GetEnvironmentVariable("STREAMTWEAK_TEST_MIC") != "1") throw new Skipped("touches this PC's audio devices: run it on purpose");
            if (VirtualMicrophone.Find() is not { } ends) throw new Skipped("no Steam Streaming Microphone here");
            string?[] Defaults() => (from flow in new[] { CoreAudio.Render, CoreAudio.Capture } from role in Enumerable.Range(0, 3)
                                     select CoreAudio.Enumerator().GetDefaultAudioEndpoint(flow, role, out var d) == 0 && d.GetId(out string id) == 0 ? id : null).ToArray();
            var before = Defaults();
            // As Windows does when the driver arrives.
            string reply = new VirtualMicrophone(() => "", _ => { }).SetUp(() =>
            {
                for (int role = 0; role < 3; role++)
                {
                    CoreAudio.Policy().SetDefaultEndpoint(ends.PlayId, role);
                    CoreAudio.Policy().SetDefaultEndpoint(ends.RecordId, role);
                }
                Check.True(Defaults().All(id => id == ends.PlayId || id == ends.RecordId), "moved");
                return "OK";
            });
            Check.Equal("OK", reply, "reply");
            Check.True(Defaults().SequenceEqual(before), "all six are back");
        });

        yield return new("M90", "Steam's virtual microphone: opens, plays, gives the default back (STREAMTWEAK_TEST_MIC=1)", dir =>
        {
            if (Environment.GetEnvironmentVariable("STREAMTWEAK_TEST_MIC") != "1") throw new Skipped("touches this PC's audio devices: run it on purpose");
            if (VirtualMicrophone.Find() is not { } ends) throw new Skipped("no Steam Streaming Microphone here");
            string note = "";
            string? Default(int role) => CoreAudio.Enumerator().GetDefaultAudioEndpoint(CoreAudio.Capture, role, out var d) == 0 && d.GetId(out string id) == 0 ? id : null;
            var before = Enumerable.Range(0, 3).Select(Default).ToArray();
            CoreAudio.Volume(ends.RecordId).SetMasterVolumeLevel(20, 0);

            var microphone = new VirtualMicrophone(() => note, n => note = n);
            var q = new MicPlayout();
            string? lost = null;
            var playing = microphone.Open(q, why => lost = why, out string failed);
            Check.True(playing != null, $"opens: {failed}");
            var clock = Stopwatch.StartNew();
            try
            {
                Check.True(Enumerable.Range(0, 3).All(r => string.Equals(Default(r), ends.RecordId, StringComparison.OrdinalIgnoreCase)), "is the default");
                CoreAudio.Volume(ends.RecordId).GetMasterVolumeLevel(out float db);
                Check.True(db <= 0.05f, $"level held at 0 dB ({db})");
                // STREAMTWEAK_TEST_MIC_MS: longer, to record the other end meanwhile.
                int length = int.TryParse(Environment.GetEnvironmentVariable("STREAMTWEAK_TEST_MIC_MS"), out int ms) ? ms : 3_000;
                ulong n = 0;
                while (clock.ElapsedMilliseconds < length)
                {
                    while (n * 10 < (ulong)clock.ElapsedMilliseconds + 20) { n++; q.Push(n, Tone((int)n), Tone((int)n - 1)); }
                    Thread.Sleep(1);
                }
            }
            finally { playing!.Dispose(); }
            var s = q.Stats;
            Console.WriteLine($"         {s}, target {q.Target}");
            Check.True(lost == null, $"lost: {lost}");
            Check.True(s.RanDry <= 3, $"dry {s.RanDry} times");
            Check.True(Enumerable.Range(0, 3).Select(Default).SequenceEqual(before), "the default microphones are back");
            Check.Equal("", note, "nothing left noted");
        });
    }

    // ── Sound ─────────────────────────────────────────────────────────────────

    private const int JoinFree = 60;       // past the 2.5 ms blended into what came before
    private static readonly short[] Zero = new short[N];

    // Frame i of one continuous 200 Hz tone.
    private static short[] Tone(int i)
    {
        var f = new short[N];
        for (int k = 0; k < N; k++) f[k] = (short)(8_000 * Math.Sin(2 * Math.PI * 200 * ((long)i * N + k) / MicPacket.SampleRate + 0.7));
        return f;
    }

    private static short[] Read(MicPlayout q, int samples)
    {
        var got = new short[samples];
        q.Read(got);
        return got;
    }

    // One packet in and one frame out at a time, as on a good network.
    private static short[] Run(MicPlayout q, short[][] sent, Func<int, bool> arrives)
    {
        var heard = new List<short>();
        for (int i = 0; i < sent.Length; i++)
        {
            if (arrives(i)) q.Push((ulong)i + 1, sent[i], i == 0 ? Zero : sent[i - 1]);
            heard.AddRange(Read(q, N));
        }
        return [.. heard];
    }

    private static void Same(short[][] sent, short[] heard, int from, int to, int delay = 1)
    {
        for (int i = from; i < to; i++)
            Check.True(heard.AsSpan((i + delay) * N, N).SequenceEqual(sent[i]), $"frame {i}");
    }

    private static int Steepest(short[] x)
    {
        int most = 0;
        for (int i = 1; i < x.Length; i++) most = Math.Max(most, Math.Abs(x[i] - x[i - 1]));
        return most;
    }

    private static bool Contains(short[] heard, ReadOnlySpan<short> what) => heard.AsSpan().IndexOf(what) >= 0;

    private static bool Opens(byte[] p, byte[] sid, AesGcm gcm) =>
        MicPacket.TryReadHeader(p, sid, out _, out _) && MicPacket.TryOpen(gcm, p, new byte[MicPacket.AudioBytes]);

    // ── Stand-ins ─────────────────────────────────────────────────────────────

    /// <summary>StreamLight's half, as far as this host can tell.</summary>
    private sealed class Client
    {
        public byte[] Sid = [1, 2, 3, 4], Key = RandomNumberGenerator.GetBytes(32);
        public int Port, Rate, FrameMs;
        private AesGcm? _gcm;

        public AesGcm Gcm => _gcm ??= new AesGcm(Key, 16);
        public string SidHex => Convert.ToHexString(Sid).ToLowerInvariant();

        public string? Wrap(byte[] key) => Convert.ToBase64String(key);

        public static Client From(string reply, RSA? rsa = null)
        {
            Check.True(reply.StartsWith('{'), $"MICSTART answered {reply}");
            var j = JsonDocument.Parse(reply).RootElement;
            byte[] key = Convert.FromBase64String(j.GetProperty("key").GetString()!);
            return new Client
            {
                Sid = Convert.FromHexString(j.GetProperty("sid").GetString()!),
                Key = rsa?.Decrypt(key, RSAEncryptionPadding.OaepSHA256) ?? key,
                Port = j.GetProperty("port").GetInt32(), Rate = j.GetProperty("rate").GetInt32(), FrameMs = j.GetProperty("frame_ms").GetInt32(),
            };
        }

        public byte[] Audio(ulong n, short[] now, short[] before) =>
            MicPacket.Seal(Gcm, Sid, n, false, MemoryMarshal.AsBytes<short>((short[])[.. now, .. before]));

        public byte[] Muted(ulong n) => MicPacket.Seal(Gcm, Sid, n, true, default);

        public void Send(byte[] packet)
        {
            using var s = new UdpClient();
            s.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, Port));
        }
    }

    private sealed class FakeOutput : IMicOutput
    {
        public bool Missing;
        public MicPlayout? Source;
        public Action<string>? Lost;
        public int Opened, Closed;
        public Action? Opening;              // while the device is being opened
        public Action? Closing;              // and closed: before it counts as closed

        public bool IsReady => !Missing;

        public IDisposable? Open(MicPlayout source, Action<string> lost, out string why)
        {
            why = Missing ? "not installed" : "";
            if (Missing) return null;
            Opening?.Invoke();
            Source = source;
            Lost = lost;
            Interlocked.Increment(ref Opened);
            return new Handle(this);
        }

        private sealed class Handle(FakeOutput of) : IDisposable
        {
            public void Dispose()
            {
                of.Closing?.Invoke();
                Interlocked.Increment(ref of.Closed);
            }
        }
    }

    private sealed class Host : IDisposable
    {
        public readonly FakeOutput Output = new();
        public readonly MicShare Share;
        public volatile bool Live = true;

        public Host(int port = 0, int idleMs = 30_000, int abandonedMs = 5_000)
        {
            Share = new MicShare(Output, new(IPAddress.Loopback, port), idleMs, abandonedMs) { StreamIsLive = () => Live };
        }

        /// <summary>A MICSTART, and what happens while its device is opening. Returns the reply.</summary>
        public string StartWhile(string id, Action meanwhile)
        {
            using var gate = new ManualResetEventSlim(false);
            using var inside = new ManualResetEventSlim(false);
            Output.Opening = () => { inside.Set(); gate.Wait(); };
            var starting = Task.Run(() => Share.HandleStart(id, new Client().Wrap));
            try
            {
                Check.True(inside.Wait(2_000), "opening");
                Check.Equal("", Share.SessionId, "not in use yet");
                meanwhile();
            }
            finally { Output.Opening = null; gate.Set(); }
            Check.True(starting.Wait(3_000), "the start ends");
            return starting.Result;
        }

        /// <summary>⚠️ Waits for the device as well as for the session: that one is over first, and the
        /// device closes after it (M42), on another thread unless the test itself ended it.</summary>
        public void AllClosed(int devices, string what = "over", int ms = 2_000)
        {
            Until(() => Share.SessionId == "" && Output.Closed >= devices, what, ms);
            Check.Equal("", Share.SessionId, "no session");
            Check.Equal(devices, Output.Opened, "opened");
            Check.Equal(devices, Output.Closed, "and let go");
        }

        public Client Start(string id) => Client.From(Share.HandleStart(id, new Client().Wrap));

        public void Until(Func<bool> met, string what, int ms = 2_000)
        {
            var clock = Stopwatch.StartNew();
            while (!met())
            {
                if (clock.ElapsedMilliseconds > ms) throw new CheckFailed($"{what}: not within {ms} ms");
                Thread.Sleep(5);
            }
        }

        public void Dispose() => Share.Dispose();
    }

    private sealed class Windows(params string?[] ids) : IDefaultMicrophones
    {
        public readonly string?[] Ids = ids;
        public readonly HashSet<string> Missing = [];
        public string Note = "";
        public bool ReadOnly;                          // a config.json that cannot be written
        public Action? OnSet;

        public string Now => string.Join(" ", Ids);
        public MicDefaultSwitch Switcher() => new(this, () => Note, n => { if (!ReadOnly) Note = n; });
        public string? Get(int role) => Ids[role];
        public bool Set(int role, string id) { OnSet?.Invoke(); Ids[role] = id; return true; }
        public bool IsActive(string id) => !Missing.Contains(id);
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Ask(int port, string lines)
    {
        using var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        tcp.ReceiveTimeout = 3_000;
        var s = tcp.GetStream();
        s.Write(Encoding.ASCII.GetBytes(lines));
        return new StreamReader(s).ReadLine() ?? "";
    }
}
