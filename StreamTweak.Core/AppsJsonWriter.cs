using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace StreamTweak
{
    /// <summary>What came of asking for a new apps.json. Only <see cref="InPlace"/> is a success.</summary>
    public enum AppsJsonOutcome
    {
        /// <summary>The file holds what was asked for, and the request is over.</summary>
        InPlace,
        /// <summary>The file is another version than the one the new content was built from.</summary>
        Conflict,
        /// <summary>This request will not be honoured, however often it is made.</summary>
        Refused,
        /// <summary>The file does not hold what was asked for, and this request will not put it there.</summary>
        Failed,
        /// <summary>StreamTweakService could not be asked. It has done nothing.</summary>
        ServiceUnavailable,
        /// <summary>StreamTweakService is older than this and does not know the command. It has done nothing.</summary>
        ServiceOutdated,
        /// <summary>The service was asked, and nothing says whether it is over. Whatever the file holds now,
        /// it is not to be built upon: no success, no second try by itself, no restart of the server.</summary>
        Uncertain,
    }

    /// <summary>What an outcome rests on.</summary>
    public enum AppsJsonEvidence
    {
        /// <summary>This process wrote the file itself.</summary>
        Direct,
        /// <summary>The service's own answer.</summary>
        Answer,
        /// <summary>The service closed the connection without a usable answer, which it does only when it is
        /// done: nothing more will happen. What did happen is unknown.</summary>
        Closed,
        /// <summary>Nothing came in time. The service may still be at it.</summary>
        Timeout,
        /// <summary>The connection failed in some other way, which proves nothing.</summary>
        Lost,
        /// <summary>The request never went out whole, so it was never one.</summary>
        NotSent,
    }

    /// <summary>What apps.json was seen to hold after a request without an answer.</summary>
    public enum AppsJsonObserved { NotRead, Requested, Original, Other, Missing, Unreadable }

    /// <param name="Status">What <see cref="AppsJsonFile"/> said, when it was heard; never worked out from
    /// the file, which cannot tell Written from Unchanged.</param>
    /// <param name="Hash">With InPlace, the version the file holds.</param>
    /// <param name="BackupPending">As in <see cref="AppsJsonReplaceResult"/>; null without an answer.</param>
    /// <param name="Detail">For the log.</param>
    public sealed record AppsJsonWriteResult(AppsJsonOutcome Outcome, AppsJsonEvidence Evidence,
        AppsJsonObserved Observed = AppsJsonObserved.NotRead, AppsJsonReplaceStatus? Status = null,
        string Hash = "", bool? BackupPending = null, string Detail = "");

    /// <summary>
    /// Replaces apps.json by the way that is right for it (10.7.0): a user's own file from this process, a
    /// server's in Program Files or ProgramData through StreamTweakService (<see cref="AppsJsonPipe"/>). The
    /// guarantees are the same, because the code that writes is (<see cref="AppsJsonFile"/>).
    ///
    /// <para>The way is chosen once, before anything is sent. There is no other to fall back on: what the
    /// service refuses, or cannot do, is not done.</para>
    ///
    /// <para>Everything SunshineSync changes goes through here (SunshineSync.Edit.cs).</para>
    /// </summary>
    public static class AppsJsonWriter
    {
        /// <summary>Where the service is, how long each step may take, and what the rest depends on. Only the
        /// tests change it.</summary>
        internal sealed record Link(string PipeName, int ConnectMs, int SendMs, int AnswerMs, int ExtraMs)
        {
            /// <summary>
            /// The service's own waits add up to some 8 s at worst, so 15 are plenty, though never a promise:
            /// a disk can take any time. The request is good for those 15 s; the 5 after them are there to
            /// hear how it ended, so by the time we stop listening it can no longer begin.
            /// </summary>
            public static readonly Link Default = new(SpeedChanger.PipeName, ConnectMs: 5000, SendMs: 5000, AnswerMs: 15_000, ExtraMs: 5000);

            public Func<string, AppsJsonOwner> OwnerOf { get; init; } = AppsJsonFile.OwnerOf;
            public AppsJsonTiming Timing { get; init; } = AppsJsonTiming.Default;
            public Action<string> Log { get; init; } = DebugLogger.Log;
            /// <summary>The clock the end of the sending is read on. A test moves it on by itself.</summary>
            public Func<long> Now { get; init; } = AppsJsonPipe.Now;
            internal long? RequestDeadline { get; init; } // fixed only by exact wire-size tests
        }

        /// <summary>
        /// Puts <paramref name="content"/> in place of apps.json if that is still the version with
        /// <paramref name="expectedHash"/>. It blocks, for up to some 30 s when the service does not answer:
        /// not for the UI thread. Never throws.
        /// </summary>
        public static AppsJsonWriteResult Replace(string path, ReadOnlySpan<byte> content, string expectedHash) =>
            Replace(path, content, expectedHash, Link.Default);

        internal static AppsJsonWriteResult Replace(string path, ReadOnlySpan<byte> content, string expectedHash, Link link)
        {
            // One copy, checked here, is what goes out: the caller may change its own meanwhile. Too large a
            // content stops here, before it is copied or encoded.
            var incoming = AppsJsonFile.Inspect(content);
            var owner = AppsJsonOwner.Refused;
            AppsJsonWriteResult result;
            try
            {
                if (!incoming.IsValid)
                    result = NotAsked(AppsJsonOutcome.Refused, $"the new content is not usable: {incoming.Problem}, {incoming.Detail}");
                else if (string.IsNullOrWhiteSpace(expectedHash))
                    result = NotAsked(AppsJsonOutcome.Refused, "the version it was built from is not known");
                else
                    result = (owner = link.OwnerOf(path)) switch
                    {
                        AppsJsonOwner.User    => From(AppsJsonFile.Replace(path, incoming.Bytes.Span, expectedHash, link.Timing), AppsJsonEvidence.Direct),
                        AppsJsonOwner.Service => Task.Run(() => AskServiceAsync(path, incoming, expectedHash, link)).GetAwaiter().GetResult(),
                        AppsJsonOwner.Unknown => NotAsked(AppsJsonOutcome.Failed, "whether a server is installed in this folder could not be found out"),
                        _                     => NotAsked(AppsJsonOutcome.Refused, "not an apps.json StreamTweak may write"),
                    };
            }
            // Neither way throws once it has begun; what is left is the choice between them.
            catch (Exception ex) { result = NotAsked(AppsJsonOutcome.Failed, $"unexpected: {ex.Message}"); }

            AppsJsonPipe.Say(link.Log, $"{result.Outcome} ({result.Evidence}{(result.Status is { } s ? $", {s}" : "")}" +
                $"{(result.Observed != AppsJsonObserved.NotRead ? $", file: {result.Observed}" : "")}) · {AppsJsonPipe.Place(path ?? "", owner)} · " +
                AppsJsonPipe.Tail(expectedHash ?? "", incoming.Hash, result.BackupPending, result.Detail, path ?? ""));
            return result;
        }

        private static AppsJsonWriteResult NotAsked(AppsJsonOutcome outcome, string why) =>
            new(outcome, AppsJsonEvidence.NotSent, Detail: why);

        private static AppsJsonWriteResult From(AppsJsonReplaceResult r, AppsJsonEvidence evidence) => new(
            r.Status switch
            {
                AppsJsonReplaceStatus.Written or AppsJsonReplaceStatus.Unchanged => AppsJsonOutcome.InPlace,
                AppsJsonReplaceStatus.Conflict                                   => AppsJsonOutcome.Conflict,
                AppsJsonReplaceStatus.Refused                                    => AppsJsonOutcome.Refused,
                _                                                                => AppsJsonOutcome.Failed,
            },
            evidence, Status: r.Status, Hash: r.Hash, BackupPending: r.BackupPending, Detail: r.Detail);

        // ── Asking the service ────────────────────────────────────────────────

        /// <summary>
        /// One connection, one request, one answer. There is a single read, begun before anything is sent, so
        /// that a refusal is heard even while the request is still going out; it is never given up to begin
        /// another. The sending has a limit of its own, for all of it, and is called off by itself: that does
        /// not touch the read. Whatever is still running at the end is stopped by closing our side, and waited
        /// for.
        /// </summary>
        private static async Task<AppsJsonWriteResult> AskServiceAsync(string path, AppsJsonSnapshot incoming, string expectedHash, Link link)
        {
            var pipe = new NamedPipeClientStream(".", link.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var ours = new CancellationTokenSource();     // our own closing, and nothing else
            using var enough = new CancellationTokenSource();   // the end of the sending
            Task reading = Task.CompletedTask, sending = Task.CompletedTask;
            bool asked = false;                                 // from here on the service may have the request
            AppsJsonWriteResult? result = null;
            AppsJsonEvidence evidence;
            string why;
            try
            {
                try { await pipe.ConnectAsync(link.ConnectMs).ConfigureAwait(false); }
                catch (Exception ex) { return NotAsked(AppsJsonOutcome.ServiceUnavailable, $"no connection: {ex.Message}"); }

                var answer = AppsJsonPipe.ReadLineAsync(pipe, AppsJsonPipe.MaxAnswerChars, ours.Token);
                reading = answer;

                // All but the line break. Until that is sent there is no request, however this ends.
                long sendUntil = link.Now() + link.SendMs;
                enough.CancelAfter(link.SendMs);
                var body = AppsJsonPipe.Request(path, incoming.Bytes.Span, expectedHash, link.RequestDeadline ?? AppsJsonPipe.Now() + link.AnswerMs);
                if (link.Now() >= sendUntil || enough.IsCancellationRequested)
                    return (Usable(answer, incoming.Hash) is { Status: null } early ? early : null)
                        ?? NotAsked(AppsJsonOutcome.ServiceUnavailable, "the request expired before sending");
                sending = pipe.WriteAsync(body, enough.Token).AsTask();
                await Within(Task.WhenAny(sending, answer), sendUntil).ConfigureAwait(false);
                // The clock too, and last: we may have been slow to get here ourselves.
                if (!sending.IsCompletedSuccessfully || answer.IsCompleted || enough.IsCancellationRequested || link.Now() >= sendUntil)
                {
                    // The pipe may have broken because the service said no and left: hear it out, briefly.
                    if (sending.IsFaulted) await Within(answer, AppsJsonPipe.Now() + Math.Min(1000, link.SendMs)).ConfigureAwait(false);
                    return (Usable(answer, incoming.Hash) is { Status: null } refusal ? refusal : null)
                           ?? NotAsked(AppsJsonOutcome.ServiceUnavailable, "the request did not go out");
                }

                asked = true;
                sending = pipe.WriteAsync(LineBreak, enough.Token).AsTask();
                await Within(Task.WhenAny(sending, answer), sendUntil).ConfigureAwait(false);
                // Stuck until now, it is called off now, not when we stop listening: it would reach the
                // service in the meantime. Sent, called off or broken, what we know is the same: written to
                // the pipe is not read by the service, and not known to be written is not known to be lost.
                if (!sending.IsCompleted && !answer.IsCompleted) enough.Cancel();

                long answerUntil = AppsJsonPipe.Now() + link.AnswerMs;
                if (!await Within(answer, answerUntil).ConfigureAwait(false))
                    AppsJsonPipe.Say(link.Log, $"no answer after {link.AnswerMs} ms, listening for {link.ExtraMs} more");
                answerUntil += link.ExtraMs;

                // An answer that comes together with the end of the time is an answer.
                if (!await Within(answer, answerUntil).ConfigureAwait(false))
                    (evidence, why) = (AppsJsonEvidence.Timeout, "no answer in time");
                else if (answer.IsFaulted || answer.IsCanceled)
                    (evidence, why) = (AppsJsonEvidence.Lost, $"the connection failed: {answer.Exception?.GetBaseException().Message}");
                else if (answer.Result.End == PipeLineEnd.Closed)
                    (evidence, why) = (AppsJsonEvidence.Closed, answer.Result.Text.Length > 0 ? "the answer was cut short" : "no answer");
                else if ((result = Usable(answer, incoming.Hash)) != null)
                    return result;
                else
                {
                    // Not an answer we know, so it says nothing. That the service closes afterwards does.
                    string what = answer.Result.End == PipeLineEnd.TooLong ? "the answer was too long" : "the answer was not understood";
                    var end = AppsJsonPipe.UntilClosedAsync(pipe, ours.Token);
                    reading = end;
                    bool closed = await Within(end, answerUntil).ConfigureAwait(false) && end.IsCompletedSuccessfully;
                    (evidence, why) = (closed ? AppsJsonEvidence.Closed : end.IsFaulted ? AppsJsonEvidence.Lost : AppsJsonEvidence.Timeout, what);
                }
            }
            catch (Exception ex)
            {
                if (!asked) return NotAsked(AppsJsonOutcome.ServiceUnavailable, $"the request did not go out: {ex.Message}");
                (evidence, why) = (AppsJsonEvidence.Lost, ex.Message);
            }
            finally
            {
                // What the reads end with from here on is our doing and says nothing about the service.
                enough.Cancel();
                ours.Cancel();
                try { pipe.Dispose(); } catch { }
                await Within(Task.WhenAll(Quiet(reading), Quiet(sending)), AppsJsonPipe.Now() + 1000).ConfigureAwait(false);
            }
            return Reconcile(path, incoming.Hash, expectedHash, evidence, why, link);
        }

        private static readonly byte[] LineBreak = { (byte)'\n' };

        /// <summary>Waits until then for a task to end, well or badly; true when it has. The task goes on either way.</summary>
        private static async Task<bool> Within(Task task, long until)
        {
            long left = Math.Clamp(until - AppsJsonPipe.Now(), 0, int.MaxValue);
            if (!task.IsCompleted) await Quiet(task.WaitAsync(TimeSpan.FromMilliseconds(left))).ConfigureAwait(false);
            return task.IsCompleted;
        }

        /// <summary>Waits for a task whose outcome no longer matters, so that its exception is not left unseen.</summary>
        private static async Task Quiet(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch { }
        }

        /// <summary>The outcome of a whole answer that is one of those we know; otherwise null. A refusal that
        /// comes before anything is done has no Status.</summary>
        private static AppsJsonWriteResult? Usable(Task<PipeLine> answer, string requestedHash)
        {
            if (!answer.IsCompletedSuccessfully || answer.Result.End != PipeLineEnd.Complete) return null;
            string line = answer.Result.Text;
            AppsJsonOutcome? before = line switch
            {
                AppsJsonPipe.UnknownCommand => AppsJsonOutcome.ServiceOutdated,
                AppsJsonPipe.Unauthorized   => AppsJsonOutcome.Refused,
                AppsJsonPipe.EmptyCommand or AppsJsonPipe.InvalidJson or AppsJsonPipe.MissingFields or AppsJsonPipe.TooLarge
                                            => AppsJsonOutcome.Failed,
                _                           => null,
            };
            if (before is { } outcome) return new(outcome, AppsJsonEvidence.Answer, Detail: line);
            return AppsJsonPipe.Parse(line, requestedHash) is { } r ? From(r, AppsJsonEvidence.Answer) : null;
        }

        // ── Without an answer ─────────────────────────────────────────────────

        /// <summary>
        /// What can be said from the file. Two different things: whether the request can still do something,
        /// which only the service's closing settles, and what the file holds. The original found there does
        /// not say that it was never replaced: another program may have put it back.
        /// </summary>
        private static AppsJsonWriteResult Reconcile(string path, string requestedHash, string expectedHash,
                                                     AppsJsonEvidence evidence, string why, Link link)
        {
            var now = AppsJsonFile.Read(path, link.Timing);
            var observed = now.Status switch
            {
                AppsJsonReadStatus.Missing                                                             => AppsJsonObserved.Missing,
                AppsJsonReadStatus.Busy or AppsJsonReadStatus.Inaccessible or AppsJsonReadStatus.Failed => AppsJsonObserved.Unreadable,
                _ when now.IsValid && Same(now.Hash, requestedHash)                                    => AppsJsonObserved.Requested,
                _ when Same(now.Hash, expectedHash)                                                    => AppsJsonObserved.Original,
                _                                                                                      => AppsJsonObserved.Other,
            };
            var outcome = evidence != AppsJsonEvidence.Closed ? AppsJsonOutcome.Uncertain : observed switch
            {
                AppsJsonObserved.Requested  => AppsJsonOutcome.InPlace,
                AppsJsonObserved.Original   => AppsJsonOutcome.Failed,
                AppsJsonObserved.Missing    => AppsJsonOutcome.Failed,
                AppsJsonObserved.Other      => AppsJsonOutcome.Conflict,
                _                           => AppsJsonOutcome.Uncertain,
            };
            string found = observed switch
            {
                AppsJsonObserved.Requested  => "apps.json holds what was asked for",
                AppsJsonObserved.Original   => "apps.json holds the version it had before; whether it was replaced in between is not known",
                AppsJsonObserved.Missing    => "there is no apps.json",
                AppsJsonObserved.Other      => "apps.json holds something else",
                _                           => $"apps.json cannot be read: {now.Detail}",
            };
            return new(outcome, evidence, observed, Hash: outcome == AppsJsonOutcome.InPlace ? now.Hash : "", Detail: $"{why}; {found}");

            static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
