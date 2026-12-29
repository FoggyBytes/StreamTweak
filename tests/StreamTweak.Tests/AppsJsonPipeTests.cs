using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using static StreamTweak.Tests.AppsJsonFileTests;

namespace StreamTweak.Tests;

/// <summary>
/// AppsJsonPipe and AppsJsonWriter (10.7.0, block A): a replacement carried over a pipe, and what is known
/// about it when the answer does not come. Each test has a pipe of its own with a random name, never
/// StreamTweakService's; the service's half is the real one, but whose file it is is made up.
/// </summary>
public static class AppsJsonPipeTests
{
    private static string Hash(byte[] content) => AppsJsonFile.HashOf(content);

    public static IEnumerable<TestCase> Cases()
    {
        // ── Answers ───────────────────────────────────────────────────────────

        yield return new("T24a", "Every status, there and back: the right outcome, and the status is kept", dir =>
        {
            string path = WithBackup(dir);
            foreach (var (status, outcome) in new[]
            {
                (AppsJsonReplaceStatus.Written,   AppsJsonOutcome.InPlace), (AppsJsonReplaceStatus.Unchanged, AppsJsonOutcome.InPlace),
                (AppsJsonReplaceStatus.Conflict,  AppsJsonOutcome.Conflict), (AppsJsonReplaceStatus.Refused,   AppsJsonOutcome.Refused),
                (AppsJsonReplaceStatus.Missing,   AppsJsonOutcome.Failed),  (AppsJsonReplaceStatus.Busy,      AppsJsonOutcome.Failed),
                (AppsJsonReplaceStatus.Failed,    AppsJsonOutcome.Failed),
            })
                foreach (bool? pending in new bool?[] { true, false, null })
                {
                    bool success = outcome == AppsJsonOutcome.InPlace;
                    var said = new AppsJsonReplaceResult(status, "why", success ? HashC : "", pending);
                    var r = Told(path, AppsJsonPipe.Format(said));
                    Check.Equal(new AppsJsonWriteResult(outcome, AppsJsonEvidence.Answer, Status: status, Hash: said.Hash, BackupPending: pending, Detail: "why"), r, $"{status}, {pending}");
                }
            Check.Equal(Enum.GetValues<AppsJsonReplaceStatus>().Length, 7, "statuses there are");
            Holding(dir, path, B, A);
        });

        yield return new("T24b", "The errors that come before anything is done: each its own outcome", dir =>
        {
            string path = WithBackup(dir);
            foreach (string error in AppsJsonPipe.KnownErrors)
            {
                var expected = error == "ERROR:unknown command" ? AppsJsonOutcome.ServiceOutdated
                             : error == "ERROR:unauthorized"    ? AppsJsonOutcome.Refused : AppsJsonOutcome.Failed;
                Check.Equal(new AppsJsonWriteResult(expected, AppsJsonEvidence.Answer, Detail: error), Told(path, error), error);
            }
            Check.Equal(6, AppsJsonPipe.KnownErrors.Length, "errors we know");
            Holding(dir, path, B, A);
        });

        yield return new("T24c", "Anything else is no answer: what counts is that the service closed", dir =>
        {
            string path = WithBackup(dir);
            string good = AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Written, "", HashC, false));
            Check.True(AppsJsonPipe.Parse(good, HashC) != null, "the one they are all made from is good");
            foreach (string line in new[]
            {
                "", "OK", "ERROR:", "ERROR:disk on fire", "ERROR:path not allowed", "ERROR:unauthorized ", "error:unauthorized", "ERROR:Unknown Command",
                good[..^1], good + "x", $"[{good}]", "null", "3", "\"Written\"",
                good.Replace(HashC, HashB), good.Replace(HashC, ""), good.Replace(HashC, HashC[..8]),
                good.Replace("\"Written\"", "0"), good.Replace("\"Written\"", "\"0\""), good.Replace("\"Written\"", "\"3\""),
                good.Replace("\"Written\"", "\"written\""), good.Replace("\"Written\"", "\"Installed\""), good.Replace("\"Written\"", "null"),
                good.Replace("false", "\"false\""), good.Replace("false", "0"), good.Replace(",\"backupPending\":false", ""),
                good.Replace("\"status\"", "\"state\""), good.Replace("{", "{\"status\":\"Failed\","),
            })
            {
                var r = Told(path, line);
                Check.Equal(AppsJsonOutcome.Failed, r.Outcome, $"outcome of <{line}>");
                Check.Equal(AppsJsonEvidence.Closed, r.Evidence, $"evidence of <{line}>");
                Check.Equal(AppsJsonObserved.Original, r.Observed, $"file after <{line}>");
                Check.True(r.Status == null && r.BackupPending == null, "no status and no backup made up");
            }
        });

        yield return new("T24e", "A detail with line breaks, accents and no end: one short line, whole characters", dir =>
        {
            string path = WithBackup(dir);
            string detail = "però\r\n\"così\"\t\\";
            detail = detail.PadRight(AppsJsonPipe.MaxDetailChars - 1, 'x') + "\U0001F3AE and more";        // half of it would fit
            string line = AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Busy, detail));
            Check.True(line.IndexOfAny(['\r', '\n']) < 0, "one line");
            var r = Told(path, line);
            Check.Equal(AppsJsonReplaceStatus.Busy, r.Status, "status");
            Check.True(r.Detail.StartsWith("però\r\n\"così\"\t\\x"), r.Detail);
            Check.Equal(AppsJsonPipe.MaxDetailChars - 1, r.Detail.Length, "length");
            Check.True(!r.Detail.Any(char.IsSurrogate) && !r.Detail.Contains('\uFFFD'), "no half character");
            string worst = AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Written, new string('\u0001', 5000), HashC, null));
            Check.True(worst.Length < AppsJsonPipe.MaxAnswerChars / 4, $"the longest answer there can be: {worst.Length} characters");
        });

        // ── No answer ─────────────────────────────────────────────────────────

        yield return new("T26a", "Written, answer lost: in place, worked out from the file and said so", dir =>
        {
            string path = WithBackup(dir);
            var r = Ask(path, C, HashB, async pipe => { await CarryOut(pipe); });
            Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, "outcome");
            Check.Equal(AppsJsonEvidence.Closed, r.Evidence, "evidence");
            Check.Equal(AppsJsonObserved.Requested, r.Observed, "file");
            Check.Equal(HashC, r.Hash, "hash");
            Check.True(r.Status == null && r.BackupPending == null, "neither Written nor Unchanged is made up, nor the backup");
            Holding(dir, path, C, B);
        });

        yield return new("T26b", "Closed without an answer, the original there; T64: just so after B, C and B again", dir =>
        {
            string path = WithBackup(dir);
            var never = Ask(path, C, HashB, async pipe => { await Request(pipe); });
            Holding(dir, path, B, A);
            var undone = Ask(path, C, HashB, async pipe =>
            {
                Check.True((await CarryOut(pipe)).Contains("\"Written\""), "C was written");
                File.WriteAllBytes(path, B);                    // somebody puts B back
            });
            Holding(dir, path, B, B);
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Failed, AppsJsonEvidence.Closed, AppsJsonObserved.Original, Detail: never.Detail), never, "never written");
            Check.Equal(never, undone, "written and put back: the client cannot know, and says the same");
            Check.True(never.Detail.Contains("not known"), $"it says what it does not know ({never.Detail})");
        });

        foreach (var (id, name, now, outcome, observed) in new (string, string, byte[]?, AppsJsonOutcome, AppsJsonObserved)[]
        {
            ("T26c", "another version",    New(20),                 AppsJsonOutcome.Conflict, AppsJsonObserved.Other),
            ("T26j", "a damaged document", Bytes("{\"apps\":["), AppsJsonOutcome.Conflict, AppsJsonObserved.Other),
            ("T26k", "no file",            null,                    AppsJsonOutcome.Failed,   AppsJsonObserved.Missing),
        })
            yield return new(id, $"Closed without an answer, and {name} there", dir =>
            {
                string path = WithBackup(dir);
                var r = Ask(path, C, HashB, async pipe => { await Request(pipe); if (now == null) File.Delete(path); else File.WriteAllBytes(path, now); });
                Check.Equal(new AppsJsonWriteResult(outcome, AppsJsonEvidence.Closed, observed, Detail: r.Detail), r, "result");
                Check.True(now == null ? !File.Exists(path) : File.ReadAllBytes(path).SequenceEqual(now), "the file is left alone");
            });

        yield return new("T26d", "Closed without an answer, and the file cannot be read: uncertain", dir =>
        {
            string path = WithBackup(dir);
            FileStream? held = null;
            try
            {
                var r = Ask(path, C, HashB, async pipe => { await Request(pipe); held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
                Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Closed, AppsJsonObserved.Unreadable, Detail: r.Detail), r, "result");
            }
            finally { held?.Dispose(); }
        });

        foreach (var (id, name, now, observed) in new (string, string, byte[], AppsJsonObserved)[]
        {
            ("T26e", "the original",                       B,       AppsJsonObserved.Original),
            ("T26g", "what was asked for (T69)",           C,       AppsJsonObserved.Requested),
            ("T26l", "another version",                    New(20), AppsJsonObserved.Other),
        })
            yield return new(id, $"No answer in time, the service still at it, and {name} there: uncertain all the same", dir =>
            {
                string path = WithBackup(dir);
                var over = new TaskCompletionSource();
                using var service = new Service(async pipe => { await Request(pipe); File.WriteAllBytes(path, now); await over.Task; });
                var clock = Stopwatch.StartNew();
                var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 150, ExtraMs = 150 });
                long ms = clock.ElapsedMilliseconds;
                over.SetResult();
                Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Timeout, observed, Detail: r.Detail), r, "result");
                Check.True(ms is >= 290 and < 10_000, $"it listened for as long as it should ({ms} ms)");
            });

        yield return new("T26f", "The answer comes while listening on (T62): heard, by the same read", dir =>
        {
            string path = WithBackup(dir);
            var late = new TaskCompletionSource();
            var log = new List<string>();
            using var service = new Service(async pipe => { string answer = await CarryOut(pipe); await late.Task; await Send(pipe, answer + "\n"); });
            var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with
                { AnswerMs = 100, ExtraMs = 20_000, Log = l => { log.Add(l); if (l.Contains("listening")) late.SetResult(); } });
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.InPlace, AppsJsonEvidence.Answer, Status: AppsJsonReplaceStatus.Written, Hash: HashC, BackupPending: false), r, "result");
            Check.Equal(1, log.Count(l => l.Contains("listening")), "said once that it goes on");
            Holding(dir, path, C, B);
        });

        yield return new("T26h", "The service's process dies: before anything, before the comparison, just before the rename, just after it", dir =>
        {
            // The looks at the clock: 1 and 2 on arrival, 3 with the lock, 4 before the comparison, 5 after it.
            foreach (var (when, look, now, outcome, left) in new[]
                { ("lock", 3, B, AppsJsonOutcome.Failed, false), ("comparison", 4, B, AppsJsonOutcome.Failed, true),
                  ("rename", 5, B, AppsJsonOutcome.Failed, true), ("answer", 0, C, AppsJsonOutcome.InPlace, false) })
            {
                var sub = new TestDir(dir.File(when));
                Directory.CreateDirectory(sub.Path);
                string path = WithBackup(sub), name = NewName();
                using var worker = StartWorker("serve", path, name, look);
                try
                {
                    Check.Equal("ready", ReadLine(worker), "the worker");
                    var r = AppsJsonWriter.Replace(path, C, HashB, To(name));
                    Check.True(worker.WaitForExit(20_000), "it is dead");
                    Check.Equal(AppsJsonEvidence.Closed, r.Evidence, $"{when}: evidence ({r.Detail})");
                    Check.Equal(outcome, r.Outcome, $"{when}: outcome");
                    Check.Same(now, File.ReadAllBytes(path), $"{when}: apps.json");
                    Check.Equal(left, File.Exists(path + Pending), $"{when}: temporary files left, so it died where it should");
                }
                finally { if (!worker.HasExited) worker.Kill(); }
                Thread.Sleep(200);
                Check.Same(now, File.ReadAllBytes(path), $"{when}: apps.json a moment later");
                Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(3), Hash(now), Quick).Status, $"{when}: the next run");
                Holding(sub, path, New(3), now);
            }
        });

        // ── Late requests ─────────────────────────────────────────────────────

        yield return new("T26i", "The client gives up while the service waits for the lock, B becomes D and B again (T65): not replaced", dir =>
        {
            string path = WithBackup(dir), answer = "";
            var gaveUp = new TaskCompletionSource();
            long start = AppsJsonPipe.Now();
            // The clock stands still: what stops the request here is that nobody is there, not its age.
            var host = Real with { Now = () => start, Timing = Quick with { LockWaitMs = 20_000, Wait = ms => { if (!gaveUp.Task.Wait(20_000)) throw new TimeoutException(); Thread.Sleep(ms); } } };
            var other = new FileStream(path + ".streamtweak.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            using (var service = new Service(async pipe => answer = await CarryOut(pipe, host)))
            {
                var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 100, ExtraMs = 100 });
                Check.Equal(AppsJsonOutcome.Uncertain, r.Outcome, "to the client");
                File.WriteAllBytes(path, New(20));
                File.WriteAllBytes(path, B);
                other.Dispose();
                gaveUp.SetResult();
            }
            Check.True(answer.Contains("\"Failed\"") && answer.Contains("has gone"), $"the service: {answer}");
            Holding(dir, path, B, A);
        });

        yield return new("T65a", "Whether the client is there: yes, yes with something unread, no", _ =>
        {
            foreach (bool unread in new[] { false, true })
            {
                string name = NewName();
                using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
                var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                client.Connect(5000);
                server.WaitForConnection();
                for (int i = 0; i < 100; i++) Check.True(AppsJsonPipe.ClientIsThere(server), "connected and silent");
                if (unread) { client.WriteByte(1); Check.True(AppsJsonPipe.ClientIsThere(server), "something to read"); server.ReadByte(); }
                client.Dispose();
                Check.True(!AppsJsonPipe.ClientIsThere(server), "closed");
            }
            // One that dies without closing anything is gone just the same: T26h has the mirror image of it.
        });

        yield return new("T65b", "The client leaves after the rename: still written, and the backup is finished", dir =>
        {
            string path = WithBackup(dir);
            FileStream? viewer = null;
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            string answer = Leaving(path, C, HashB, client => new Pause(
                () => { viewer = new FileStream(AppsJsonFile.BackupPathOf(path), FileMode.Open, FileAccess.Read, FileShare.Read); server.Dispose(); },
                () => { Check.Same(C, File.ReadAllBytes(path), "already replaced"); client.Dispose(); viewer!.Dispose(); }));
            Check.True(answer.Contains("\"Written\"") && answer.Contains("\"backupPending\":false"), answer);
            Holding(dir, path, C, B);
        });

        yield return new("T70", "The request expires with the client still there: not replaced, and said so", dir =>
        {
            foreach (string where in new[] { "lock", "rename" })
            {
                var sub = new TestDir(dir.File(where));
                Directory.CreateDirectory(sub.Path);
                string path = WithBackup(sub);
                long ahead = 0;
                FileStream inTheWay = where == "lock"
                    ? new(path + ".streamtweak.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)
                    : new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var pause = new Pause(() => { ahead = 15_001; inTheWay.Dispose(); });       // as after a sleep of the PC
                using var service = new Service(async pipe =>
                    await Send(pipe, await CarryOut(pipe, Real with { Now = () => AppsJsonPipe.Now() + ahead, Timing = pause.Timing }) + "\n"));
                var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 15_000 });
                Check.Equal(AppsJsonOutcome.Failed, r.Outcome, $"{where}: outcome");
                Check.Equal(AppsJsonEvidence.Answer, r.Evidence, $"{where}: evidence");
                Check.True(r.Detail.Contains("expired"), $"{where}: {r.Detail}");
                Check.True(pause.Count >= 1, $"{where}: it was waiting");
                Holding(sub, path, B, A);
            }
        });

        yield return new("T70b", "Expired on arrival, or good for ever: nothing is even looked at", dir =>
        {
            string path = WithBackup(dir);
            int asked = 0;
            var host = Real with { OwnerOf = _ => { asked++; return AppsJsonOwner.Service; } };
            foreach (long deadline in new[] { AppsJsonPipe.Now(), AppsJsonPipe.Now() - 1, 0, -1, long.MaxValue, AppsJsonPipe.Now() + 2 * AppsJsonPipe.MaxValidityMs })
                Check.True(Answer(path, C, HashB, host, deadline: deadline) is var a && (a.Contains("expired") || a.Contains("no sense")), $"{deadline}: {a}");
            Check.Equal(0, asked, "questions about whose file it is");
            Holding(dir, path, B, A);
        });

        yield return new("T71", "The client leaves during the second wait before the rename: not replaced, nothing left behind", dir =>
        {
            string path = WithBackup(dir);
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Pause? pause = null;
            string answer = Leaving(path, C, HashB, client => pause = new Pause(() => { }, () => { client.Dispose(); server.Dispose(); }));
            Check.True(answer.Contains("\"Failed\"") && answer.Contains("has gone"), answer);
            Check.Equal(2, pause!.Count, "pauses");
            Holding(dir, path, B, A);
        });

        // ── Limits ────────────────────────────────────────────────────────────

        foreach (int over in new[] { 0, 1, 2, 3 })
            yield return new("T52" + "abcd"[over], over == 0 ? "A document of exactly 4 MiB: carried, by both sides"
                                                             : $"{over} byte(s) over 4 MiB: refused by either side alone", dir =>
            {
                string path = WithBackup(dir);
                byte[] big = Sized(AppsJsonFile.MaxBytes + over);
                string base64 = Convert.ToBase64String(big);
                Check.Equal(over < 3, base64.Length == AppsJsonPipe.MaxContentChars, $"base64 of the limit's length ({base64.Length})");

                // The service's side, whatever the client let through.
                if (over == 0) Check.True(Answer(path, big, HashB).Contains("\"Written\""), "service");
                else
                {
                    string answer = "";
                    long used = Allocated(() => answer = Answer(path, null, HashB, Real, content: base64));
                    Check.True(answer.Contains("\"Refused\"") && answer.Contains("too large"), $"service: {answer}");
                    Check.True(used < 200_000, $"no room was made for it ({used} bytes)");
                }

                // The client's side: with no service there at all, so it must be the one to say no.
                if (over == 0)
                {
                    var r = Ask(path, C, Hash(big), async pipe => await Send(pipe, await CarryOut(pipe) + "\n"));
                    Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"back to a small one ({r.Detail})");
                    r = Ask(path, big, HashC, async pipe => await Send(pipe, await CarryOut(pipe) + "\n"));
                    Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"client ({r.Detail})");
                    Holding(dir, path, big, C);
                }
                else
                {
                    var r = AppsJsonWriter.Replace(path, big, HashB, To(NewName()) with { ConnectMs = 60_000 });
                    Check.Equal(AppsJsonOutcome.Refused, r.Outcome, "client");
                    Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, "nothing went out");
                    Holding(dir, path, B, A);
                }
            });

        yield return new("T61", "A line is read up to its limit and no further", _ =>
        {
            foreach (string end in new[] { "\n", "\r\n", "\r" })
            {
                Check.Equal(new PipeLine(new string('x', 10_000), PipeLineEnd.Complete), Line(new string('x', 10_000) + end + "more", 10_000), "at the limit");
                Check.Equal(new PipeLine("", PipeLineEnd.TooLong), Line(new string('x', 10_001) + end, 10_000), "one over");
                Check.Equal(new PipeLine("", PipeLineEnd.Complete), Line(end, 10), "an empty line");
            }
            Check.Equal(new PipeLine("half", PipeLineEnd.Closed), Line("half", 10), "no line break");
            Check.Equal(new PipeLine("", PipeLineEnd.Closed), Line("", 10), "nothing");
            var endless = new Endless();
            Check.Equal(PipeLineEnd.TooLong, AppsJsonPipe.ReadLineAsync(endless, 100_000, default).Result.End, "without end");
            Check.True(endless.Given <= 100_000 + 4096, $"and not much was taken of it ({endless.Given})");

            // The limit counts characters as .NET does, not bytes, and neither the line break nor a BOM.
            foreach (var (text, count) in new[] { (new string('è', 10_000), 10_000), (string.Concat(Enumerable.Repeat("\U0001F3AE", 5_000)), 10_000), (new string('\uFBFE', 9_999) + "x", 10_000) })
                foreach (string bom in new[] { "", "\uFEFF" })
                    foreach (int piece in new[] { 1, 7, 4096, int.MaxValue })
                    {
                        Check.Equal(new PipeLine(text, PipeLineEnd.Complete), Read(Bytes(bom + text + "\r\n"), piece, count), $"{text[0]}, pieces of {piece}: at the limit");
                        Check.Equal(new PipeLine("", PipeLineEnd.TooLong), Read(Bytes(bom + text + "\n"), piece, count - 1), $"{text[0]}, pieces of {piece}: one over");
                    }
        });

        yield return new("T61c", "Characters, BOM and line breaks cut anywhere: the same line, and not one read more than it takes", _ =>
        {
            const string text = "{\"k\":\"è€\U0001F3AE\"}";
            foreach (string bom in new[] { "", "\uFEFF" })
                foreach (string end in new[] { "\n", "\r\n", "\r" })
                    for (int piece = 1; piece <= 30; piece++)
                        // Pieces fails if it is read again once the line break is out: nobody would answer then.
                        Check.Equal(new PipeLine(text, PipeLineEnd.Complete), Read(Bytes(bom + text + end), piece), $"BOM {bom.Length}, pieces of {piece}");
            Check.Equal(new PipeLine("\uFEFFa", PipeLineEnd.Complete), Read(Bytes("\uFEFF\uFEFFa\n"), 1), "one BOM is dropped, not two");
            Check.Equal(new PipeLine("a\uFEFF", PipeLineEnd.Complete), Read(Bytes("a\uFEFF\n"), 1), "nor one further on");
            Check.Equal(new PipeLine("", PipeLineEnd.Complete), Read(Bytes("\uFEFF\n"), 1), "a BOM alone");

            // What is not UTF-8 shows as such, as with StreamReader, wherever the cut is.
            foreach (var (what, bytes, expected) in new (string, byte[], string)[]
            {
                ("half a character, then the line break", [(byte)'a', 0xC3, (byte)'\n'],              "a\uFFFD"),
                ("a lone second half",                    [(byte)'a', 0xA8, (byte)'b', (byte)'\n'],   "a\uFFFDb"),
                ("Windows-1252",                          [(byte)'a', 0xE8, (byte)'b', (byte)'\n'],   "a\uFFFDb"),
                ("a line break written the long way",     [(byte)'a', 0xC0, 0x8A, (byte)'\n'],        "a\uFFFD\uFFFD"),
            })
                foreach (int piece in new[] { 1, 2, 100 })
                {
                    Check.Equal(new PipeLine(expected, PipeLineEnd.Complete), Read(bytes, piece), $"{what}, pieces of {piece}");
                    Check.Equal(new StreamReader(new MemoryStream(bytes)).ReadLine(), Read(bytes, piece).Text, $"{what}: as before");
                }
            Check.Equal(new PipeLine("a\uFFFD", PipeLineEnd.Closed), Read([(byte)'a', 0xE2, 0x82], 1, whole: false), "half a character, then the end");
        });

        yield return new("T61d", "Bytes damaged on the way: never a success that was not, on either side", dir =>
        {
            string path = WithBackup(dir);
            byte[] good = Bytes(AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Written, "fine", HashC, false)) + "\n");
            for (int at = 0; at < good.Length - 1; at++)
            {
                byte[] bad = [.. good];
                bad[at] = 0xFF;
                Check.True(AppsJsonPipe.Parse(Read(bad, 4096).Text, HashC) == null, $"an answer with byte {at} damaged");
            }
            Check.True(AppsJsonPipe.Parse(Read(good, 4096).Text, HashC) != null, "and the one they are made from is good");
            var r = Ask(path, C, HashB, async pipe => { await Request(pipe); byte[] bad = [.. good]; bad[^8] = 0xFF; await pipe.WriteAsync(bad); });
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Failed, AppsJsonEvidence.Closed, AppsJsonObserved.Original, Detail: r.Detail), r, "to the client it is no answer");

            byte[] body = AppsJsonPipe.Request(path, C, HashB, AppsJsonPipe.Now() + 30_000).ToArray();
            int content = Encoding.UTF8.GetString(body).IndexOf("\"Content\":\"") + 11, hash = Encoding.UTF8.GetString(body).IndexOf("\"ExpectedHash\":\"") + 16;
            foreach (var (what, at, status) in new[] { ("content", content + 5, "Refused"), ("hash", hash + 5, "Conflict") })
            {
                byte[] bad = [.. body, (byte)'\n'];
                bad[at] = 0xFF;
                using var service = new Service(async pipe => { string answer = await CarryOut(pipe); Check.True(answer.Contains($"\"{status}\""), $"a request with its {what} damaged: {answer}"); await Send(pipe, answer); });
                using var client = Connect(service);
                client.Write(bad);
                client.ReadByte();                  // there until it is answered
            }
            Holding(dir, path, B, A);
        });

        yield return new("T61b", "4 MiB that are half '+' in base64: the request as it really is, measured", dir =>
        {
            string path = WithBackup(dir);
            byte[] head = Bytes("{\"env\":{},\"apps\":[{\"name\":\""), tail = Bytes("\"}]}"), glyph = Bytes("\uFBFE");   // EF AF BE: "76++"
            var doc = new byte[AppsJsonFile.MaxBytes];
            Array.Fill(doc, (byte)' ');
            head.CopyTo(doc, 0);
            int at = head.Length;
            while (at % 3 != 0) doc[at++] = (byte)'x';
            for (; at + 3 + tail.Length <= doc.Length; at += 3) glyph.CopyTo(doc, at);
            tail.CopyTo(doc, at);
            Check.True(AppsJsonFile.Inspect(doc).IsValid, "it is a valid document");

            string base64 = Convert.ToBase64String(doc);
            int plus = base64.Count(c => c == '+');
            Check.True(plus > 2_000_000, $"'+' in it: {plus}");
            byte[] request = AppsJsonPipe.Request(path, doc, HashB, long.MaxValue).ToArray();
            string text = Encoding.UTF8.GetString(request);
            Check.True(text.Contains(base64), "the base64 goes out as it is");
            int around = text.Length - base64.Length;
            Check.True(around < 1000, $"and there is little else ({around})");

            // The longest path there can be, every character of it written as six.
            string longest = @"C:\" + new string('è', 32_760) + @"\apps.json";
            int most = AppsJsonPipe.Request(longest, doc, HashB, long.MinValue).Length;
            Check.True(most < 5_900_000, $"with the longest path: {most}");
            int asString = JsonSerializer.Serialize(new { Content = base64 }).Length;
            Check.True(asString > 2 * text.Length - around, "as a plain string it would be more than twice that");
            Console.WriteLine($"         {doc.Length} bytes, {plus} '+': request {text.Length} characters; longest path {most}; base64 as a plain string {asString}");

            var r = Ask(path, doc, HashB, async pipe => await Send(pipe, await CarryOut(pipe) + "\n"));
            Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"and it arrives ({r.Detail})");
            Holding(dir, path, doc, B);
        });

        // ── The request ───────────────────────────────────────────────────────

        yield return new("T53", "BOM, accents, '+' and '/': the same bytes and the same hash at the other end", dir =>
        {
            string path = WithBackup(dir);
            byte[] doc = AppsJsonFile.Encode("{\"env\":{},\"apps\":[{\"name\":\"Città ﯾﯾﯾ ÿÿÿ >>>???\"}]}", withBom: true);
            string base64 = Convert.ToBase64String(doc);
            Check.True(base64.Contains('+') && base64.Contains('/'), base64);
            var r = Ask(path, doc, HashB.ToLowerInvariant(), async pipe => await Send(pipe, await CarryOut(pipe) + "\n"));
            Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"outcome ({r.Detail})");
            Check.Equal(Hash(doc), r.Hash, "hash");
            Holding(dir, path, doc, B);
        });

        yield return new("T54", "Requests the service cannot honour: said why, and nothing is touched", dir =>
        {
            string path = WithBackup(dir);
            long soon = AppsJsonPipe.Now() + 30_000;
            string c64 = Convert.ToBase64String(C);
            foreach (var (p, content, hash, until) in new (string?, string?, string?, long?)[]
                { (null, c64, HashB, soon), (" ", c64, HashB, soon), (path, null, HashB, soon), (path, c64, null, soon), (path, c64, "", soon), (path, c64, HashB, null) })
                Check.Equal(AppsJsonPipe.MissingFields, AppsJsonPipe.Answer(p, content, hash, until, () => true, _ => { }, Real), "a field is missing");

            foreach (string bad in new[] { "", "ab", "abc!", c64[..^1], c64 + "=", "è" + c64 })
                Check.True(Answer(path, null, HashB, Real, content: bad).Contains("\"Refused\""), $"content <{bad[..Math.Min(8, bad.Length)]}>");
            Check.True(Answer(path, Bytes("{\"apps\":["), HashB).Contains("\"Refused\""), "content that is no document");
            Check.True(Answer(path, C, HashC).Contains("\"Conflict\""), "built from another version");

            foreach (var (owner, status) in new[] { (AppsJsonOwner.User, "Refused"), (AppsJsonOwner.Refused, "Refused"), (AppsJsonOwner.Unknown, "Failed") })
                Check.True(Answer(path, C, HashB, Real with { OwnerOf = _ => owner }).Contains($"\"{status}\""), $"a file that is {owner}");
            Check.True(Answer(path, C, HashB, Real with { OwnerOf = _ => throw new IOException("no") }).Contains("\"Failed\""), "a question that breaks");
            Check.True(Answer(dir.File("other.json"), C, HashB).Contains("\"Refused\""), "another file's name");
            Holding(dir, path, B, A);
        });

        yield return new("T55", "The way is chosen by whose file it is", dir =>
        {
            string path = WithBackup(dir);
            var nobody = To(NewName()) with { ConnectMs = 60_000 };        // a connection would be waited for in vain
            var r = AppsJsonWriter.Replace(path, C, HashB, nobody with { OwnerOf = _ => AppsJsonOwner.User });
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.InPlace, AppsJsonEvidence.Direct, Status: AppsJsonReplaceStatus.Written, Hash: HashC, BackupPending: false), r, "the user's");
            Holding(dir, path, C, B);
            r = AppsJsonWriter.Replace(path, New(3), HashB, nobody with { OwnerOf = _ => AppsJsonOwner.User });
            Check.Equal(AppsJsonOutcome.Conflict, r.Outcome, "the user's, from an older version");

            foreach (var (owner, outcome) in new[] { (AppsJsonOwner.Refused, AppsJsonOutcome.Refused), (AppsJsonOwner.Unknown, AppsJsonOutcome.Failed) })
            {
                r = AppsJsonWriter.Replace(path, New(3), HashC, nobody with { OwnerOf = _ => owner });
                Check.Equal(outcome, r.Outcome, $"{owner}");
                Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, $"{owner}: evidence");
            }
            Holding(dir, path, C, B);

            int served = 0;
            r = Ask(path, New(3), HashC, async pipe => { served++; await Send(pipe, await CarryOut(pipe) + "\n"); });
            Check.Equal(AppsJsonEvidence.Answer, r.Evidence, "the service's: evidence");
            Check.Equal(1, served, "requests");
            Holding(dir, path, New(3), C);
        });

        yield return new("T56", "The service says no, is old, or is not there: nobody writes instead", dir =>
        {
            // This process could write the file: only the rule keeps it from doing so.
            string path = WithBackup(dir);
            var r = Ask(path, C, HashB, async pipe => await Send(pipe, await CarryOut(pipe, Real with { OwnerOf = _ => AppsJsonOwner.User }) + "\n"));
            Check.Equal(AppsJsonOutcome.Refused, r.Outcome, "it says no");
            Holding(dir, path, B, A);

            // As PipeWorker 10.6.2 answers: it reads the line, knows no such command, and leaves.
            Check.Equal(AppsJsonOutcome.ServiceOutdated, Told(path, "ERROR:unknown command\r").Outcome, "it is old");
            Holding(dir, path, B, A);

            r = AppsJsonWriter.Replace(path, C, HashB, To(NewName()) with { ConnectMs = 100 });
            Check.Equal(AppsJsonOutcome.ServiceUnavailable, r.Outcome, "it is not there");
            Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, "it is not there: evidence");
            Holding(dir, path, B, A);
        });

        yield return new("T57", "Two clients at once from the same version: one in place, one conflict", dir =>
        {
            for (int round = 0; round < 15; round++)
            {
                var sub = new TestDir(dir.File(round.ToString()));
                Directory.CreateDirectory(sub.Path);
                string path = WithBackup(sub);
                using var service = new Service(async pipe => await Send(pipe, await CarryOut(pipe, Real with { Timing = AppsJsonTiming.Default }) + "\n"), clients: 2);
                using var start = new Barrier(2);
                var r = new AppsJsonWriteResult[2];
                Parallel.Invoke(Enumerable.Range(0, 2).Select(i => (Action)(() => { start.SignalAndWait(); r[i] = AppsJsonWriter.Replace(path, New(i), HashB, To(service)); })).ToArray());
                int won = Array.FindIndex(r, x => x.Outcome == AppsJsonOutcome.InPlace);
                Check.True(won >= 0, $"round {round}: {r[0]}, {r[1]}");
                Check.Equal(AppsJsonOutcome.Conflict, r[1 - won].Outcome, $"round {round}: the other");
                Holding(sub, path, New(won), B);
            }
        });

        yield return new("T58", "A request that is not finished is no request", dir =>
        {
            string path = WithBackup(dir);
            byte[] body = AppsJsonPipe.Request(path, C, HashB, AppsJsonPipe.Now() + 30_000).ToArray();
            foreach (var (what, sent) in new[] { ("half of it", body[..(body.Length / 2)]), ("all but the line break", body), ("nothing", []) })
            {
                PipeLine got = default;
                using (var service = new Service(async pipe => got = await Request(pipe)))
                using (var client = Connect(service)) client.Write(sent);
                Check.Equal(PipeLineEnd.Closed, got.End, what);
                Check.Equal(sent.Length, got.Text.Length, $"{what}: characters");
                using (var service = new Service(async pipe => Check.Equal("", await CarryOut(pipe), $"{what}: carried out")))
                using (var client = Connect(service)) client.Write(sent);
            }
            // And with the line break it is one: the same bytes.
            using (var service = new Service(async pipe => Check.True((await CarryOut(pipe)).Contains("\"Written\""), "whole")))
            using (var client = Connect(service)) { client.Write([.. body, (byte)'\n']); client.ReadByte(); }
            Holding(dir, path, C, B);
        });

        yield return new("T58b", "How far the request got decides what is certain", dir =>
        {
            string path = WithBackup(dir);
            byte[] large = Sized(1024 * 1024);             // more than the pipe takes in by itself
            var over = new TaskCompletionSource();

            // Refused before it was read: heard, although the sending breaks.
            var r = Ask(path, large, HashB, async pipe => await Send(pipe, "ERROR:unauthorized\r\n"));
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Refused, AppsJsonEvidence.Answer, Detail: "ERROR:unauthorized"), r, "refused early");

            // Closed before it was read, or in the middle of it, without a word: it was never a request. More
            // was still to go than the pipe holds, so the line break had not been tried.
            foreach (int taken in new[] { 0, 300_000 })
            {
                r = Ask(path, large, HashB, async pipe => await Take(pipe, taken));
                Check.Equal(AppsJsonOutcome.ServiceUnavailable, r.Outcome, $"closed after {taken} bytes ({r.Detail})");
                Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, $"closed after {taken} bytes: evidence");
            }

            // Never read: given up without the line break.
            using (var service = new Service(async _ => await over.Task))
            {
                r = AppsJsonWriter.Replace(path, large, HashB, To(service) with { SendMs = 150 });
                over.SetResult();
            }
            Check.Equal(AppsJsonOutcome.ServiceUnavailable, r.Outcome, $"never read ({r.Detail})");
            Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, "never read: evidence");

            // The line break tried, and not read: from then on only the closing says it is over. The client says
            // that it is listening on only after it has tried, and only then does the service close.
            var listening = new TaskCompletionSource();
            using (var service = new Service(async pipe => { await Take(pipe, Length(path, large) - PipeHolds); await listening.Task; }))
                r = AppsJsonWriter.Replace(path, large, HashB, To(service) with
                    { RequestDeadline = FixedDeadline, SendMs = 200, AnswerMs = 100, ExtraMs = 20_000, Log = l => { if (l.Contains("listening")) listening.SetResult(); } });
            Check.Equal(AppsJsonOutcome.Failed, r.Outcome, $"the line break tried and not read ({r.Detail})");
            Check.Equal(AppsJsonEvidence.Closed, r.Evidence, "the line break tried and not read: evidence");
            Check.Equal(AppsJsonObserved.Original, r.Observed, "the line break tried and not read: file");
            Holding(dir, path, B, A);
        });

        // The time to send, for the body and the line break together. With all but PipeHolds bytes of the body
        // read, the pipe is full to the brim: the body is out, and the line break has to wait.

        yield return new("T79d", "No bytes when serialization used up the sending time", dir =>
        {
            string path = WithBackup(dir);
            int reads = 0;
            (int Bytes, bool LineBreak) got = (-1, false);
            AppsJsonWriteResult r;
            using (var service = new Service(async pipe => got = await Rest(pipe)))
                r = AppsJsonWriter.Replace(path, C, HashB, To(service) with
                    { SendMs = 10_000, Now = () => ++reads == 1 ? FixedStart : FixedStart + 10_000 });
            Check.Equal((0, false), got, "no body or terminator");
            Check.Equal(AppsJsonEvidence.NotSent, r.Evidence, "nothing sent");
            Check.Equal(Length(path, C) - 1, AppsJsonPipe.Request(path, C, HashB, FixedStart).Length, "one more digit at the deadline");
            Holding(dir, path, B, A);
        });

        yield return new("T79a", "The body goes out in time and we are too slow to go on: the line break is not even tried", dir =>
        {
            string path = WithBackup(dir);
            byte[] doc = Sized(60_000);
            long ahead = 0;
            (int Bytes, bool LineBreak) got = default;
            AppsJsonWriteResult r;
            using (var service = new Service(async pipe =>
            {
                await Take(pipe, 1);                // the sending has begun, so its end is set
                ahead = 10_000;                     // and is reached before the body is out: that waits for us
                got = await Rest(pipe);
            }))
                r = AppsJsonWriter.Replace(path, doc, HashB, To(service) with { RequestDeadline = FixedDeadline, SendMs = 10_000, Now = () => AppsJsonPipe.Now() + ahead });
            Check.Equal((Length(path, doc) - 1, false), got, "what the service got: the whole body and nothing else");
            Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.ServiceUnavailable, AppsJsonEvidence.NotSent, Detail: r.Detail), r, "result");
            Holding(dir, path, B, A);
        });

        yield return new("T79b", "The line break stuck when the time is over: called off then, and an open pipe does not deliver it later", dir =>
        {
            foreach (bool wanted in new[] { false, true })
            {
                var sub = new TestDir(dir.File($"{wanted}"));
                Directory.CreateDirectory(sub.Path);
                string path = WithBackup(sub);
                byte[] doc = Sized(60_000);
                var listening = new TaskCompletionSource();
                bool open = false;
                int left = 0;
                (int Bytes, bool LineBreak) more = default;
                AppsJsonWriteResult r;
                using (var service = new Service(async pipe =>
                {
                    await Take(pipe, Length(path, doc) - PipeHolds);
                    if (wanted) File.WriteAllBytes(path, doc);          // by other hands
                    await listening.Task;                               // the time to send is long over
                    left = await Take(pipe, PipeHolds);
                    open = AppsJsonPipe.ClientIsThere(pipe);            // it is not our closing that kept it back
                    more = await Rest(pipe);
                }))
                    r = AppsJsonWriter.Replace(path, doc, HashB, To(service) with
                        { RequestDeadline = FixedDeadline, SendMs = 200, AnswerMs = 100, ExtraMs = 700, Log = l => { if (l.Contains("listening")) listening.SetResult(); } });
                Check.Equal(PipeHolds, left, "the rest of the body");
                Check.True(open, "the client was still there");
                Check.Equal((0, false), more, "and after the body");
                Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Timeout,
                    wanted ? AppsJsonObserved.Requested : AppsJsonObserved.Original, Detail: r.Detail), r, "tried is tried: it stays uncertain");
            }
        });

        yield return new("T79c", "The line break stuck for a while: delivered once there is room, and an answer meanwhile is heard", dir =>
        {
            string path = WithBackup(dir);
            byte[] doc = Sized(60_000);
            (int Bytes, bool LineBreak) got = default;
            var r = Ask(path, doc, HashB, async pipe =>
            {
                await Take(pipe, Length(path, doc) - PipeHolds);
                await Task.Delay(100);
                got = await Rest(pipe);
                await Send(pipe, AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Busy, "later")) + "\n");
            }, deadline: FixedDeadline);
            Check.Equal((PipeHolds + 1, true), got, "within the time it does go out");
            Check.Equal(AppsJsonReplaceStatus.Busy, r.Status, "and is answered");

            foreach (var (answer, outcome) in new[] { ("ERROR:request too large", AppsJsonOutcome.Failed),
                (AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Written, "", Hash(doc), true)), AppsJsonOutcome.InPlace) })
            {
                r = Ask(path, doc, HashB, async pipe => { await Take(pipe, Length(path, doc) - PipeHolds); await Task.Delay(50); await Send(pipe, answer + "\n"); await Rest(pipe); }, deadline: FixedDeadline);
                Check.Equal(outcome, r.Outcome, $"<{answer}> with the line break stuck");
                Check.Equal(AppsJsonEvidence.Answer, r.Evidence, "evidence");
            }
            Holding(dir, path, B, A);
        });

        // ── The last look at the clock ────────────────────────────────────────

        yield return new("T78", "Time runs out while the file is read once more: not renamed, at the first attempt or the next", dir =>
        {
            int n = 0;
            foreach (bool again in new[] { false, true })
                foreach (var (what, ahead, other, status, now) in new (string, int, bool, string, byte[])[]
                {
                    ("one ms to go",                15_000 - 1, false, "Written",  C),
                    ("the very last ms",            15_000,     false, "Failed",   B),
                    ("long over",                   60_000,     false, "Failed",   B),
                    ("changed by others meanwhile", 15_000,     true,  "Conflict", New(20)),
                    ("the same, with time left",    0,          true,  "Conflict", New(20)),
                })
                {
                    var sub = new TestDir(dir.File($"{n++}"));
                    Directory.CreateDirectory(sub.Path);
                    string path = WithBackup(sub);
                    // Looks 1 and 2 are on arrival, 3 is with the lock, 4 before the comparison; 5 after it, or, when the
                    // rename was refused once, before the second one. What happens at a look happens after it is over.
                    int looks = 0, last = again ? 6 : 4;
                    long start = AppsJsonPipe.Now(), passed = 0;
                    var host = Real with { Now = () =>
                    {
                        long time = start + passed;
                        if (++looks == last)
                        {
                            Check.Same(B, File.ReadAllBytes(path), "not replaced yet");
                            passed = ahead;
                            if (other) File.WriteAllBytes(path, New(20));
                        }
                        return time;
                    } };
                    FileStream? inUse = again ? new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
                    var pause = new Pause(() => inUse!.Dispose());
                    // The client is there all the time (T70 has a real one): only the clock counts here.
                    var r = AppsJsonPipe.Parse(Answer(path, C, HashB, host with { Timing = pause.Timing }, deadline: start + 15_000), HashC)!;
                    Check.Equal(status, $"{r.Status}", $"{what}, again {again} ({r.Detail})");
                    if (status == "Failed") Check.True(r.Detail.Contains("expired"), $"{what}: {r.Detail}");
                    Check.Equal((bool?)false, r.BackupPending, $"{what}: backup");
                    Check.Equal(again ? 1 : 0, pause.Count, $"{what}: pauses");
                    Holding(sub, path, now, status == "Written" ? B : A);
                }
        });

        yield return new("T78b", "Time runs out after the rename: written, and the backup is finished", dir =>
        {
            string path = WithBackup(dir);
            long start = AppsJsonPipe.Now(), passed = 0;
            FileStream? held = null;
            var inUse = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var pause = new Pause(
                () => { held = new FileStream(path + Pending, FileMode.Open, FileAccess.Read, FileShare.Read); inUse.Dispose(); },
                () => { Check.Same(C, File.ReadAllBytes(path), "already replaced"); passed = 60_000; held!.Dispose(); });
            string answer = Answer(path, C, HashB, Real with { Now = () => start + passed, Timing = pause.Timing }, deadline: start + 15_000);
            Check.True(answer.Contains("\"Written\"") && answer.Contains("\"backupPending\":false"), answer);
            Check.Equal(2, pause.Count, "pauses");
            Holding(dir, path, C, B);

            // Whoever writes a file of their own has no deadline.
            Check.Equal(AppsJsonOutcome.InPlace, AppsJsonWriter.Replace(path, New(3), HashC, To(NewName()) with { OwnerOf = _ => AppsJsonOwner.User }).Outcome, "directly");
        });

        // ── Lines that fill a buffer exactly ──────────────────────────────────

        yield return new("T75", "Requests of every critical length, whoever sent them waiting with the pipe open: read at once", _ =>
        {
            var runs = (from edge in Edges from size in new[] { edge - 1, edge, edge + 1 } from way in Ways from round in Enumerable.Range(0, 3) select (size, way)).ToList();
            Parallel.ForEach(runs, new ParallelOptions { MaxDegreeOfParallelism = 8 }, run =>
            {
                var (size, way) = run;
                var (pieces, text) = Pieces(size, way);
                Check.Equal(size, pieces.Sum(p => p.Length), $"{way} {size}: bytes on the wire");
                PipeLine got = default;
                using var service = new Service(async pipe =>
                {
                    // The limit is outside the read. Whatever makes the read return later is no success.
                    got = await Request(pipe).WaitAsync(TimeSpan.FromSeconds(5));
                    await Send(pipe, "OK\r\n");
                });
                // WRITEFILE as SpeedChanger sends it: synchronous, one WriteLine, then a ReadLine without a limit.
                bool old = way == "WRITEFILE";
                using var client = new NamedPipeClientStream(".", service.Name, PipeDirection.InOut, old ? PipeOptions.None : PipeOptions.Asynchronous);
                client.Connect(10_000);
                if (old) new StreamWriter(client, leaveOpen: true) { AutoFlush = true }.WriteLine(text);
                else foreach (byte[] piece in pieces) client.Write(piece);
                Check.Equal("OK", new StreamReader(client, leaveOpen: true).ReadLine(), $"{way} {size}: answered");
                Check.Equal(new PipeLine(text, PipeLineEnd.Complete), got, $"{way} {size}: the line");
            });
            Console.WriteLine($"         {runs.Count} requests: {Edges.Length * 3} lengths, {Ways.Length} ways, 3 times each");
        });

        yield return new("T75b", "AppsJsonWriter itself with requests of those lengths: in place, every time", dir =>
        {
            int runs = 0;
            foreach (int size in from edge in Edges from s in new[] { edge - 1, edge, edge + 1 } select s)
                for (int round = 0; round < 3; round++)
                {
                    var (path, doc) = Fitting(dir, $"{size}-{round}", size);
                    int got = 0;
                    using var service = new Service(async pipe =>
                    {
                        var line = await Request(pipe).WaitAsync(TimeSpan.FromSeconds(5));
                        got = Encoding.UTF8.GetByteCount(line.Text) + 1;
                        await Send(pipe, await CarryOut(pipe, line, Real with { Now = () => FixedStart }) + "\n");
                    });
                    var r = AppsJsonWriter.Replace(path, doc, HashB, To(service) with { AnswerMs = 8000, RequestDeadline = FixedDeadline });
                    Check.Equal(size, got, "bytes on the wire");
                    Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"{size}: {r.Detail}");
                    Check.Equal(AppsJsonEvidence.Answer, r.Evidence, $"{size}: evidence");
                    Check.Same(doc, File.ReadAllBytes(path), $"{size}: apps.json");
                    runs++;
                }
            Console.WriteLine($"         {runs} replacements through the real client");
        });

        yield return new("T76", "Answers of those lengths from a service that does not close: heard at once by the real client", dir =>
        {
            string path = WithBackup(dir);
            int runs = 0;
            foreach (int size in from edge in Edges.Append(16_384) where edge <= 16_384 from s in new[] { edge - 1, edge, edge + 1 } where s <= 16_384 select s)
                foreach (string way in new[] { "whole", "apart", "CRLF", "UTF-8" })
                {
                    string end = way == "CRLF" ? "\r\n" : "\n";
                    // As many two-byte characters as fit: 4096 bytes are then far fewer characters.
                    string detail = way == "UTF-8" ? new string('è', (size - 200) / 2) : "";
                    string answer = $"{{\"status\":\"Written\",\"hash\":\"{HashC}\",\"backupPending\":false,\"detail\":\"{detail}\"}}";
                    answer += new string(' ', size - end.Length - Encoding.UTF8.GetByteCount(answer));
                    Check.Equal(size, Encoding.UTF8.GetByteCount(answer + end), "bytes on the wire");
                    var over = new TaskCompletionSource();
                    using var service = new Service(async pipe =>
                    {
                        await Request(pipe);
                        if (way == "apart") { await Send(pipe, answer); await Send(pipe, end); } else await Send(pipe, answer + end);
                        await over.Task;                   // stays open until the client has made up its mind
                    });
                    var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 4000 });
                    over.SetResult();
                    Check.Equal(AppsJsonOutcome.InPlace, r.Outcome, $"{way} {size}: {r.Detail}");
                    Check.Equal(AppsJsonEvidence.Answer, r.Evidence, $"{way} {size}: evidence");
                    runs++;
                }
            Console.WriteLine($"         {runs} answers");
        });

        // ── ProgramData, both sides ───────────────────────────────────────────

        yield return new("T80", "ProgramData: what each side makes of a folder, by name, by installation, and by what is not known", dir =>
        {
            string data = dir.File("ProgramData"), programs = dir.File("Program Files");
            int written = 0, rows = 0;

            // folder below the base, what is known, file below the folder, what the client does, what the service answers
            foreach (string folder in new[] { "Sunshine", "vibepollo", @"Hosts\Apollo", @"Sunshine\Custom", "StreamingHost", @"Hosts\Custom", "SunshineX" })
            {
                bool named = folder is not ("StreamingHost" or @"Hosts\Custom" or "SunshineX");
                Row(data, folder, "installed",   named ? AppsJsonOwner.Service : AppsJsonOwner.User);
                Row(data, folder, "none",        AppsJsonOwner.User);
                Row(data, folder, "elsewhere",   AppsJsonOwner.User);
                Row(data, folder, "not asked",   AppsJsonOwner.Unknown);
                Row(data, folder, "not looked",  AppsJsonOwner.Unknown);
                Row(data, folder, "installed",   AppsJsonOwner.User, @"config\old\apps.json");
                Row(data, folder, "not asked",   AppsJsonOwner.Unknown, @"config\old\apps.json");
            }
            foreach (string state in new[] { "installed", "none", "not asked" })
            {
                Row(programs, "Sunshine", state, AppsJsonOwner.Service, questions: 0);
                Row(programs, "StreamingHost", state, AppsJsonOwner.User, questions: 0);
            }
            foreach (string folder in new[] { "Vibeshine", "LinkedHost" })
            {
                string link = Path.Combine(data, folder), target = dir.File("elsewhere-" + folder);
                Directory.CreateDirectory(target);
                Junction(link, target);
                try { foreach (string state in new[] { "installed", "none", "not asked" }) Row(data, folder, state, AppsJsonOwner.Refused, questions: 0); }
                finally { Directory.Delete(link); }
            }
            // Whether there is a link cannot be found out: nobody writes, and nothing else is asked.
            int asked = 0;
            Check.Equal(AppsJsonOwner.Unknown, AppsJsonFile.OwnerOf($@"{data}\a|b\config\apps.json", [programs], data, _ => { asked++; return ServerInstallState.Absent; }), "a name Windows cannot look up");
            Check.Equal(0, asked, "questions about it");
            Console.WriteLine($"         {rows} cases, both sides; {written} written directly");

            void Row(string root, string folder, string state, AppsJsonOwner expected, string file = @"config\apps.json", int questions = 1)
            {
                string home = Path.Combine(root, folder), path = Path.Combine(home, file), what = $"{Path.GetFileName(root)}\\{folder}, {state}, {file}";
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, B);
                foreach (string left in Directory.GetFiles(Path.GetDirectoryName(path)!, "apps.json.streamtweak*")) File.Delete(left);
                string runs = state == "elsewhere" ? @"X:\Program Files\Sunshine" : home;
                var source = new ServerInstall.Source(
                    name => state == "not asked" ? throw new IOException("no answer") : state == "none" || name != "SunshineService" ? null
                            : new($"\"{runs}\\tools\\sunshinesvc.exe\" --service", "LocalSystem"),
                    _ => state == "not looked" ? null : true, [programs, data]);
                int asks = 0;
                AppsJsonOwner OwnerOf(string p) => AppsJsonFile.OwnerOf(p, [programs], data, q => { asks++; Check.Equal(path, q, $"{what}: asked about"); return ServerInstall.Of(q, source); });

                Check.Equal(expected, OwnerOf(path), what);
                Check.Equal(questions, asks, $"{what}: questions");

                // The service, asked although the client would not have.
                string answer = Answer(path, C, HashB, Real with { OwnerOf = OwnerOf });
                string status = expected switch { AppsJsonOwner.Service => "Written", AppsJsonOwner.Unknown => "Failed", _ => "Refused" };
                Check.True(answer.Contains($"\"{status}\""), $"{what}: the service says {answer}");
                Check.Same(expected == AppsJsonOwner.Service ? C : B, File.ReadAllBytes(path), $"{what}: after the service");
                File.WriteAllBytes(path, B);

                // The client, with no service to be had: what is the service's stays as it is.
                var r = AppsJsonWriter.Replace(path, C, HashB, To(NewName()) with { ConnectMs = 1, OwnerOf = OwnerOf });
                var (outcome, evidence) = expected switch
                {
                    AppsJsonOwner.Service => (AppsJsonOutcome.ServiceUnavailable, AppsJsonEvidence.NotSent),
                    AppsJsonOwner.User    => (AppsJsonOutcome.InPlace, AppsJsonEvidence.Direct),
                    AppsJsonOwner.Unknown => (AppsJsonOutcome.Failed, AppsJsonEvidence.NotSent),
                    _                     => (AppsJsonOutcome.Refused, AppsJsonEvidence.NotSent),
                };
                Check.Equal(outcome, r.Outcome, $"{what}: the client");
                Check.Equal(evidence, r.Evidence, $"{what}: the client's way");
                Check.Same(expected == AppsJsonOwner.User ? C : B, File.ReadAllBytes(path), $"{what}: after the client");
                if (expected == AppsJsonOwner.User) written++;
                rows++;
            }
        });

        yield return new("T80b", "A file that is the user's to write but that they may not: a failure, and the service is not asked", dir =>
        {
            string path = WithBackup(dir);
            // The folder takes no new files from this account: as an installed server's own folder might.
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var deny = new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
            var info = new DirectoryInfo(dir.Path);
            var acl = info.GetAccessControl(); acl.AddAccessRule(deny); info.SetAccessControl(acl);
            var log = new List<string>();
            AppsJsonWriteResult r;
            try { r = AppsJsonWriter.Replace(path, C, HashB, To(NewName()) with { ConnectMs = 60_000, OwnerOf = _ => AppsJsonOwner.User, Log = log.Add }); }
            finally { acl = info.GetAccessControl(); acl.RemoveAccessRule(deny); info.SetAccessControl(acl); }
            Check.Equal(AppsJsonOutcome.Failed, r.Outcome, $"outcome ({r.Detail})");
            Check.Equal(AppsJsonEvidence.Direct, r.Evidence, "evidence");
            Check.Equal(1, log.Count, "lines in the log: one attempt, one way");
            Holding(dir, path, B, A);
        });

        // ── Our own closing, and answers cut off ──────────────────────────────

        yield return new("T63", "Time over and we close: never taken for the service's closing, and nothing is left running", dir =>
        {
            string path = WithBackup(dir);
            Exception? unseen = null;
            EventHandler<UnobservedTaskExceptionEventArgs> note = (_, e) => unseen = e.Exception;
            TaskScheduler.UnobservedTaskException += note;
            try
            {
                for (int i = 0; i < 5; i++)
                {
                    bool gone = false;
                    using (var service = new Service(async pipe =>
                    {
                        await Request(pipe);
                        gone = await pipe.ReadAsync(new byte[1]) == 0;      // until the client closes
                    }))
                    {
                        var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 30, ExtraMs = 30 });
                        Check.Equal(AppsJsonEvidence.Timeout, r.Evidence, "evidence");
                        Check.Equal(AppsJsonOutcome.Uncertain, r.Outcome, "outcome");
                    }
                    Check.True(gone, "the service saw us leave: the connection is not kept");
                }
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Check.True(unseen == null, $"an exception nobody saw: {unseen}");
            }
            finally { TaskScheduler.UnobservedTaskException -= note; }
        });

        yield return new("T74", "An answer too long, or cut short by the closing: no answer, whatever it began to say", dir =>
        {
            string path = WithBackup(dir);
            string good = AppsJsonPipe.Format(new(AppsJsonReplaceStatus.Written, "", HashC, false));
            var over = new TaskCompletionSource();
            foreach (string sent in new[] { good, good[..20], "ERROR:unauthorized", good + new string(' ', AppsJsonPipe.MaxAnswerChars) + "\n", new string('x', 100_000) })
            {
                var r = Ask(path, C, HashB, async pipe => { await Request(pipe); await Send(pipe, sent); });
                Check.Equal(new AppsJsonWriteResult(AppsJsonOutcome.Failed, AppsJsonEvidence.Closed, AppsJsonObserved.Original, Detail: r.Detail), r, $"{sent.Length} characters");
            }
            // Not understood, and the service does not close: it may still be at it.
            foreach (string sent in new[] { "what?\n", new string('x', 100_000) })
            {
                using var service = new Service(async pipe => { await Request(pipe); await Send(pipe, sent); await over.Task; });
                var r = AppsJsonWriter.Replace(path, C, HashB, To(service) with { AnswerMs = 100, ExtraMs = 100 });
                Check.Equal(AppsJsonOutcome.Uncertain, r.Outcome, "still open");
                Check.Equal(AppsJsonEvidence.Timeout, r.Evidence, "still open: evidence");
                over.TrySetResult();
                over = new();
            }
            Holding(dir, path, B, A);
        });

        // ── The backup, and trouble after the rename ──────────────────────────

        yield return new("T59", "What is known of the backup, one case after another", dir =>
        {
            int n = 0;
            (string Path, TestDir Dir) Fresh(bool cutShort = false)
            {
                var sub = new TestDir(dir.File($"{n++}"));
                Directory.CreateDirectory(sub.Path);
                return (cutShort ? CutShort(sub) : WithBackup(sub), sub);
            }
            void Is(bool? expected, AppsJsonReplaceStatus status, AppsJsonReplaceResult r, string what)
            {
                Check.Equal(status, r.Status, $"{what}: status ({r.Detail})");
                Check.Equal(expected, r.BackupPending, $"{what}: backup ({r.Detail})");
            }

            var (path, _) = Fresh();
            Is(false, AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, C, HashB, Quick), "written");
            Is(false, AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, HashC, Quick), "unchanged");
            Is(false, AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, B, HashB, Quick), "conflict");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Is(false, AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, B, HashC, Quick), "the rename refused");
            Is(null, AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, Bytes("x"), HashC, Quick), "refused before the lock");
            using (new FileStream(path + ".streamtweak.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
                Is(null, AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, B, HashC, Quick), "no lock");

            // Promotion kept from happening, with a backup before it and for the very first one.
            foreach (bool first in new[] { false, true })
            {
                (path, var sub) = Fresh();
                if (first) File.Delete(AppsJsonFile.BackupPathOf(path));
                FileStream? held = null;
                var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var r = AppsJsonFile.Replace(path, C, HashB, new Pause(() =>
                {
                    held = new FileStream(path + Pending, FileMode.Open, FileAccess.Read, FileShare.Read);     // may not be renamed
                    server.Dispose();
                }).Timing);
                Is(true, AppsJsonReplaceStatus.Written, r, $"not promoted, first {first}");
                Check.True(r.Detail.Contains(".bak.tmp") && !r.Detail.Contains("version behind"), $"it says where, and claims no earlier one ({r.Detail})");
                Is(true, AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(3), HashC, Quick), "the next run, still held");
                held!.Dispose();
                Is(false, AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, HashC, Quick), "finished by an unchanged");
                Holding(sub, path, C, B);
            }

            // T66: something is there, and what it is worth is not known, or is known to be nothing.
            (path, _) = Fresh(cutShort: true);
            using (new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Is(null, AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashC, Quick), "a copy that cannot be read");
            File.WriteAllBytes(path, Bytes("{\"apps\":["));
            Is(null, AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, New(3), HashC, Quick), "nothing to compare it with");
            Check.Same(B, File.ReadAllBytes(path + Pending), "and it is kept");

            (path, _) = Fresh();
            Directory.CreateDirectory(path + Pending);
            Is(null, AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashB, Quick), "a folder by that name");

            (path, _) = Fresh();
            File.WriteAllBytes(path + ".streamtweak.tmp", C);
            using (new FileStream(path + ".streamtweak.tmp", FileMode.Open, FileAccess.Read, FileShare.Read))
                Is(false, AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashB, Quick), "a remnant known to be useless, held");
            (path, _) = Fresh();
            File.WriteAllBytes(path + Pending, B);
            using (new FileStream(path + Pending, FileMode.Open, FileAccess.Read, FileShare.Read))
                Is(false, AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashB, Quick), "a copy of what apps.json holds, held");
        });

        yield return new("T72", "Trouble after the rename changes nothing about it", dir =>
        {
            // While the backup is put in place.
            string path = WithBackup(dir);
            FileStream? viewer = null;
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var r = AppsJsonFile.Replace(path, C, HashB, new Pause(
                () => { viewer = new FileStream(AppsJsonFile.BackupPathOf(path), FileMode.Open, FileAccess.Read, FileShare.Read); server.Dispose(); },
                () => throw new InvalidOperationException("boom")).Timing);
            viewer!.Dispose();
            Check.Equal(AppsJsonReplaceStatus.Written, r.Status, $"backup: status ({r.Detail})");
            Check.Equal(HashC, r.Hash, "backup: hash");
            Check.Equal((bool?)true, r.BackupPending, "backup: pending");
            Check.Same(C, File.ReadAllBytes(path), "backup: apps.json");
            Check.Same(B, File.ReadAllBytes(path + Pending), "backup: the copy is kept");

            // In the logs, the service's and the client's.
            string answer = AppsJsonPipe.Answer(path, Convert.ToBase64String(New(3)), HashC, AppsJsonPipe.Now() + 30_000, () => true, _ => throw new IOException("disk full"), Real);
            Check.True(answer.Contains("\"Written\""), $"service's log: {answer}");
            var w = AppsJsonWriter.Replace(path, C, Hash(New(3)), To(NewName()) with { OwnerOf = _ => AppsJsonOwner.User, Log = _ => throw new IOException("disk full") });
            Check.Equal(AppsJsonOutcome.InPlace, w.Outcome, "client's log");
            Holding(dir, path, C, New(3));

            // In the answering: the service cannot send it, so the client finds out by itself.
            w = Ask(path, B, HashC, async pipe => { await CarryOut(pipe); throw new IOException("cannot answer"); }, mayThrow: true);
            Check.Equal(AppsJsonOutcome.InPlace, w.Outcome, "answer");
            Check.Equal(AppsJsonEvidence.Closed, w.Evidence, "answer: evidence");
        });

        // ── What the other commands send ──────────────────────────────────────

        yield return new("T73", "The limited reader gives the other commands the same line as before", _ =>
        {
            string document = JsonSerializer.Serialize(new { apps = Enumerable.Range(0, 3000).Select(i => new { name = $"Città \"{i}\" + più", cmd = "C:\\x\\y.exe" }) },
                                                       new JsonSerializerOptions { WriteIndented = true });
            object[] commands =
            {
                new { Command = "SetSpeed", AdapterName = "Ethernet è 2", RegistryValue = "6" },
                new { Command = "WriteFile", Path = @"C:\Program Files\Sunshine\config\apps.json", Content = document },
                new { Command = "SwapAssets", AssetsDir = "a", DesktopSource = "b", SteamSource = "c" },
                new { Command = "UpdateProgress" }, new { Command = "RestartServer", Scope = "SunshineService" },
                new { Command = "XboxSet", Scope = "sleep", Content = "1" }, new { Command = "GpuPowerState" },
                // On the wire, exactly what fills a buffer: T75 has all the lengths.
                new { Command = "RestartServer", Scope = new string('x', 1024 - 38 - 2) }, new { Command = "RestartServer", Scope = new string('x', 3072 - 38 - 2) },
            };
            foreach (object command in commands[^2..])
                Check.Equal(0, (JsonSerializer.Serialize(command).Length + 2) % 1024, "the length of the last two, with the line break");
            foreach (object command in commands)
                foreach (string? newLine in new[] { null, "\n", "\r" })           // null: StreamWriter's own, as the clients have it
                {
                    string json = JsonSerializer.Serialize(command);
                    PipeLine now = default;
                    string? before = null;
                    foreach (bool old in new[] { true, false })
                    {
                        using var service = new Service(async pipe =>
                        {
                            if (old) before = await new StreamReader(pipe, leaveOpen: true).ReadLineAsync();
                            else now = await Request(pipe).WaitAsync(TimeSpan.FromSeconds(5));
                            await Send(pipe, "OK\r\n");
                        });
                        // As SpeedChanger and GpuPowerClient do it.
                        using var client = new NamedPipeClientStream(".", service.Name, PipeDirection.InOut, old ? PipeOptions.None : PipeOptions.Asynchronous);
                        client.Connect(5000);
                        using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
                        using var reader = new StreamReader(client, leaveOpen: true);
                        if (newLine != null) writer.NewLine = newLine;
                        writer.WriteLine(json);
                        if (old && newLine == "\r") writer.Write("x");            // ReadLine waits to see whether "\n" follows
                        Check.Equal("OK", reader.ReadLine(), "it is answered");
                    }
                    Check.Equal(json, before, "before");
                    Check.Equal(new PipeLine(json, PipeLineEnd.Complete), now, "now");
                }
            Check.True(JsonSerializer.Serialize(commands[1]).Length > 200_000, "one of them is long");

            // Without a line break the others were carried out all the same, and the text is still there for that.
            Check.Equal(new PipeLine("{\"Command\":\"XboxOffNow\"}", PipeLineEnd.Closed), Line("{\"Command\":\"XboxOffNow\"}", 1000), "not finished");
        });
    }

    // ── Pieces ────────────────────────────────────────────────────────────────

    private static string NewName() => $"StreamTweak.Tests.{Guid.NewGuid():N}";

    /// <summary>The service's half as it is, but for whose file it is: the test's.</summary>
    private static readonly AppsJsonPipe.Host Real = new(_ => AppsJsonOwner.Service, Quick, AppsJsonPipe.Now);

    /// <summary>A pipe with a name of its own and what to do with each client; closed when that is done, as PipeWorker does.</summary>
    private sealed class Service : IDisposable
    {
        public string Name { get; } = NewName();
        public bool MayThrow { get; init; }
        /// <summary>Set once a client is let in: one that came and went before that would not be noticed.</summary>
        public ManualResetEventSlim LetIn { get; } = new();
        private readonly Task _all;

        public Service(Func<NamedPipeServerStream, Task> serve, int clients = 1)
        {
            // All there before anybody connects.
            var pipes = Enumerable.Range(0, clients).Select(_ =>
                new NamedPipeServerStream(Name, PipeDirection.InOut, clients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096)).ToList();
            _all = Task.WhenAll(pipes.Select(pipe => Task.Run(async () =>
            {
                using (pipe)
                {
                    await pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    LetIn.Set();
                    await serve(pipe).WaitAsync(TimeSpan.FromSeconds(60));
                }
            })));
        }

        public void Dispose()
        {
            try { _all.GetAwaiter().GetResult(); }
            catch when (MayThrow) { }
        }
    }

    private static AppsJsonWriter.Link To(string pipe) => new(pipe, ConnectMs: 10_000, SendMs: 10_000, AnswerMs: 20_000, ExtraMs: 100)
        { OwnerOf = _ => AppsJsonOwner.Service, Timing = Quick, Log = _ => { } };

    private static AppsJsonWriter.Link To(Service service) => To(service.Name);

    private static AppsJsonWriteResult Ask(string path, byte[] content, string from, Func<NamedPipeServerStream, Task> serve, bool mayThrow = false, long? deadline = null)
    {
        using var service = new Service(serve) { MayThrow = mayThrow };
        return AppsJsonWriter.Replace(path, content, from, To(service) with { RequestDeadline = deadline });
    }

    /// <summary>C asked on B, of a service that reads the request, does nothing, and says this.</summary>
    private static AppsJsonWriteResult Told(string path, string line) =>
        Ask(path, C, HashB, async pipe => { await Request(pipe); await Send(pipe, line + "\n"); });

    private static async Task<PipeLine> Request(Stream pipe) =>
        await AppsJsonPipe.ReadLineAsync(pipe, AppsJsonPipe.MaxRequestChars, default);

    /// <summary>What a pipe of ours takes in that nobody has read.</summary>
    private const int PipeHolds = 4096;

    private const long FixedStart = 99_995_000, FixedDeadline = FixedStart + 8000;

    /// <summary>The bytes of a request for this content, without its line break.</summary>
    private static int Length(string path, byte[] doc) => AppsJsonPipe.Request(path, doc, HashB, FixedDeadline).Length;

    private static async Task<int> Take(Stream pipe, int count)
    {
        var buffer = new byte[4096];
        int taken = 0;
        while (taken < count)
        {
            int n = await pipe.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, count - taken)));
            if (n == 0) break;
            taken += n;
        }
        return taken;
    }

    /// <summary>All there is up to a line break, or until the other side has gone.</summary>
    private static async Task<(int Bytes, bool LineBreak)> Rest(Stream pipe)
    {
        var buffer = new byte[4096];
        for (int all = 0; ;)
        {
            int n = await pipe.ReadAsync(buffer);
            all += n;
            if (n == 0 || buffer.AsSpan(0, n).Contains((byte)'\n')) return (all, n > 0);
        }
    }

    // Around these a reader that fills a buffer before it looks inside goes wrong.
    private static readonly int[] Edges = { 1024, 2048, 3072, 4096, 5120, 8192, 102_400, 103_424 };
    private static readonly string[] Ways = { "WRITEFILE", "REPLACEAPPSJSON", "LF", "CRLF", "CRLF apart", "UTF-8", "UTF-8 apart", "UTF-8 in pieces", "BOM" };

    /// <summary>A request that takes exactly this many bytes with its line break: what is written, piece by piece,
    /// and the line it should be read as.</summary>
    private static (List<byte[]> Pieces, string Text) Pieces(int size, string way)
    {
        string end = way is "WRITEFILE" or "CRLF" or "CRLF apart" ? "\r\n" : "\n", bom = way == "BOM" ? "\uFEFF" : "";
        int room = size - end.Length - Encoding.UTF8.GetByteCount(bom);
        string text;
        if (way == "WRITEFILE")
        {
            string Json(int pad) => JsonSerializer.Serialize(new
                { Command = "WriteFile", Path = @"C:\Program Files\Sunshine\config\apps.json", Content = "{\n  \"env\": {},\n  \"apps\": [ { \"name\": \"Città\" } ]\n}" + new string(' ', pad) });
            text = Json(room - Json(0).Length);
        }
        else if (way == "REPLACEAPPSJSON")
        {
            byte[] doc = Sized(size > 6000 ? (size - 1200) / 4 * 3 : 60);
            string Json(int pad) => Encoding.UTF8.GetString(AppsJsonPipe.Request(@"C:\" + new string('p', pad) + @"\apps.json", doc, HashB, 1_000_000).Span);
            text = Json(room - Json(0).Length);
        }
        else
        {
            // Two bytes and one character each: 4096 bytes are then no more than half as many characters.
            int wide = way.StartsWith("UTF-8") ? (room - 8) / 2 : 0;
            text = $"{{\"k\":\"{new string('è', wide)}{new string('x', room - 8 - 2 * wide)}\"}}";
        }

        byte[] body = Bytes(bom + text), last = Bytes(end), all = [.. body, .. last];
        return (way switch
        {
            "REPLACEAPPSJSON" or "CRLF apart" or "UTF-8 apart" => [body, last],
            "UTF-8 in pieces" => all.Chunk(1023).ToList(),          // and so in the middle of characters
            _ => [all],
        }, text);
    }

    /// <summary>An apps.json = B in a folder of its own, and a document for it whose request takes exactly this many bytes.</summary>
    private static (string Path, byte[] Doc) Fitting(TestDir dir, string name, int size)
    {
        // The base64 grows by four; the rest is made up by the folder's name.
        for (int extra = 0; ; extra++)
        {
            string path = Path.Combine(dir.Path, name + new string('p', extra), "apps.json");
            int missing = size - 1 - Length(path, Sized(30));
            if (missing < 0) throw new CheckFailed($"no request is as short as {size}");
            if (missing % 4 != 0) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, B);
            return (path, Sized(30 + missing / 4 * 3));
        }
    }

    private static async Task Send(Stream pipe, string text) => await pipe.WriteAsync(Encoding.UTF8.GetBytes(text));

    private sealed record Fields(string? Command, string? Path, string? Content, string? ExpectedHash, long? Deadline);

    /// <summary>What PipeWorker does with a request, up to the answer, which is given back; "" when it was not finished.</summary>
    private static async Task<string> CarryOut(NamedPipeServerStream pipe, AppsJsonPipe.Host? host = null, Action<string>? log = null) =>
        await CarryOut(pipe, await Request(pipe), host, log);

    private static async Task<string> CarryOut(NamedPipeServerStream pipe, PipeLine line, AppsJsonPipe.Host? host = null, Action<string>? log = null)
    {
        if (line.End != PipeLineEnd.Complete) return "";
        var cmd = JsonSerializer.Deserialize<Fields>(line.Text)!;
        Check.Equal(AppsJsonPipe.Command, cmd.Command, "command");
        return await Task.Run(() => AppsJsonPipe.Answer(cmd.Path, cmd.Content, cmd.ExpectedHash, cmd.Deadline,
                                                        () => AppsJsonPipe.ClientIsThere(pipe), log ?? (_ => { }), host ?? Real));
    }

    private static string Answer(string path, byte[]? doc, string from, AppsJsonPipe.Host? host = null, string? content = null, long? deadline = null) =>
        AppsJsonPipe.Answer(path, content ?? Convert.ToBase64String(doc!), from, deadline ?? AppsJsonPipe.Now() + 30_000, () => true, _ => { }, host ?? Real);

    private static NamedPipeClientStream Connect(Service service)
    {
        var client = new NamedPipeClientStream(".", service.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        client.Connect(5000);
        Check.True(service.LetIn.Wait(10_000), "let in");
        return client;
    }

    /// <summary>A request from a client the test closes when it likes: at a pause of the replacement. Gives back the
    /// answer nobody waited for. The clock stands still, so that only the client's leaving counts.</summary>
    private static string Leaving(string path, byte[] content, string from, Func<NamedPipeClientStream, Pause> plan)
    {
        string answer = "";
        long start = AppsJsonPipe.Now();
        Pause? pause = null;
        var service = new Service(async pipe => answer = await CarryOut(pipe, Real with { Now = () => start, Timing = pause!.Timing }));
        using var client = new NamedPipeClientStream(".", service.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        pause = plan(client);
        client.Connect(5000);
        client.Write([.. AppsJsonPipe.Request(path, content, from, start + 30_000).Span, (byte)'\n']);
        service.Dispose();
        return answer;
    }

    private static PipeLine Line(string text, int max) => Read(Bytes(text), int.MaxValue, max, whole: false);

    private static PipeLine Read(byte[] bytes, int piece, int max = 1000, bool whole = true) =>
        AppsJsonPipe.ReadLineAsync(new InPieces(bytes, piece, whole), max, default).Result;

    /// <summary>Gives its bytes a few at a time. When they are a whole line, asking for more once the line break is out
    /// fails: on a pipe that would be waiting for whoever is waiting for the answer.</summary>
    private sealed class InPieces(byte[] bytes, int piece, bool whole) : ReadOnce
    {
        private int _at;

        protected override int Give(Span<byte> buffer)
        {
            if (whole && _at > 0 && bytes.AsSpan(0, _at).IndexOfAny((byte)'\n', (byte)'\r') >= 0) throw new CheckFailed("read on after the line break");
            int n = Math.Min(Math.Min(piece, buffer.Length), bytes.Length - _at);
            bytes.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
    }

    private sealed class Endless : ReadOnce
    {
        public long Given { get; private set; }
        protected override int Give(Span<byte> buffer) { buffer.Fill((byte)'x'); Given += buffer.Length; return buffer.Length; }
    }

    /// <summary>A stream that can only be read, forwards.</summary>
    private abstract class ReadOnce : Stream
    {
        protected abstract int Give(Span<byte> buffer);
        public override int Read(Span<byte> buffer) => Give(buffer);
        public override int Read(byte[] buffer, int offset, int count) => Give(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Give(buffer.Span));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The service's half in a process of its own, which ends itself at the n-th look at the clock, or
    /// with 0 when it is about to answer. It works on a run's own files and on nothing else.</summary>
    public static int Worker(string[] args)
    {
        string path = Path.GetFullPath(args[2]), name = args[3];
        int dieAt = int.Parse(args[4]), looks = 0;
        string allowed = Path.Combine(Path.GetTempPath(), "StreamTweak.Tests") + Path.DirectorySeparatorChar;
        if (!path.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || !name.StartsWith("StreamTweak.Tests.")) return 2;

        static void Die() { Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite); }
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Console.WriteLine("ready");
        if (!pipe.WaitForConnectionAsync().Wait(20_000)) return 3;
        var host = Real with { Now = () => { if (++looks == dieAt) Die(); return AppsJsonPipe.Now(); } };
        CarryOut(pipe, host, _ => { if (dieAt == 0) Die(); }).Wait(20_000);
        return 4;
    }
}
