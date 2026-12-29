using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace StreamTweak
{
    /// <summary>What <see cref="AppsJsonFile.Read(string)"/> found. Only <see cref="Valid"/> may be built upon.</summary>
    public enum AppsJsonReadStatus
    {
        Valid,
        Missing,
        /// <summary>There, but this account may not read it. Not the same as missing.</summary>
        Inaccessible,
        /// <summary>Another program holds it, through every attempt.</summary>
        Busy,
        /// <summary>No text at all: zero bytes, a BOM alone, or white space.</summary>
        Empty,
        /// <summary>Not one well-formed JSON document in UTF-8.</summary>
        Malformed,
        /// <summary>Well-formed JSON, but not an object with an "apps" array.</summary>
        WrongStructure,
        /// <summary>Any other error of the file system.</summary>
        Failed,
    }

    /// <summary>Why a document is not usable, for a message that says what to look at.</summary>
    public enum AppsJsonProblem
    {
        None, NotUtf8, NoText, Syntax, DuplicateProperty, RootNotObject, AppsMissing, AppsNotArray, TooLarge,
    }

    /// <summary>
    /// One reading of apps.json. The bytes and their hash are kept for every status that got as
    /// far as reading them, so the caller can always say which version it looked at. The bytes are the
    /// snapshot's own: nothing done afterwards to the array it was made from reaches them.
    /// </summary>
    public sealed class AppsJsonSnapshot
    {
        public AppsJsonReadStatus Status  { get; init; }
        public AppsJsonProblem    Problem { get; init; }
        /// <summary>The file exactly as it was, BOM included; empty when it could not be read or is
        /// larger than <see cref="AppsJsonFile.MaxBytes"/>.</summary>
        public ReadOnlyMemory<byte> Bytes { get; init; }
        /// <summary>SHA-256 of <see cref="Bytes"/> in hex, or "" when there are none for the same reasons.</summary>
        public string Hash { get; init; } = "";
        /// <summary>The document without its BOM; "" unless <see cref="Status"/> is Valid.</summary>
        public string Text { get; init; } = "";
        public bool   HasBom { get; init; }
        /// <summary>Sunshine and Vibeshine refuse the whole file without "env"; Apollo and Vibepollo do not.</summary>
        public bool   HasEnv { get; init; }
        /// <summary>For the log.</summary>
        public string Detail { get; init; } = "";

        public bool IsValid => Status == AppsJsonReadStatus.Valid;
    }

    public enum AppsJsonReplaceStatus
    {
        /// <summary>This call put the new content in place. That stays true whatever another program does
        /// to the file afterwards.</summary>
        Written,
        /// <summary>The last time apps.json was read, with no wait since, it held exactly this content, and
        /// this request did not replace it. The backup an earlier run had left pending may have been put in
        /// its place on the way.</summary>
        Unchanged,
        /// <summary>The file is no longer the version the new content was built from. This request replaced
        /// nothing; an earlier run's backup may have been put in its place, as with Unchanged.</summary>
        Conflict,
        Missing,
        /// <summary>The file, or another replacement of it, stayed in the way through every attempt.</summary>
        Busy,
        /// <summary>The request itself cannot be honoured: the path, the new content, or an original
        /// that is not a valid document.</summary>
        Refused,
        /// <summary>The file system said no, or whoever asked no longer wants it. This request replaced nothing.</summary>
        Failed,
    }

    /// <param name="Status">What happened. Only <see cref="AppsJsonReplaceStatus.Written"/> changed the file.</param>
    /// <param name="Detail">For the log. With Written it is empty, or says that the backup still waits
    /// (see <see cref="AppsJsonFile.Replace(string, ReadOnlySpan{byte}, string)"/>).</param>
    /// <param name="Hash">Written: the version this call installed. Unchanged: the version it found. Not a
    /// promise about later: another program may have changed the file since.</param>
    /// <param name="BackupPending">True: a version of apps.json that should be the backup still waits in
    /// .streamtweak.bak.tmp. False: none does. Null: this call cannot say. It comes from what the call did
    /// and saw, never from the mere presence of that file, which can also be a remnant of no use.</param>
    public sealed record AppsJsonReplaceResult(AppsJsonReplaceStatus Status, string Detail, string Hash = "",
                                               bool? BackupPending = null);

    /// <summary>Who may write a given apps.json (SECURITY.md).</summary>
    public enum AppsJsonOwner
    {
        /// <summary>StreamTweakService only: in a folder with a known server's name, and in ProgramData only
        /// the config\apps.json of a server that is installed there (<see cref="ServerInstall"/>).</summary>
        Service,
        /// <summary>Anywhere else: the tray app, with the signed-in user's own rights.</summary>
        User,
        /// <summary>Nobody: not an absolute path to an apps.json, or a link below ProgramData.</summary>
        Refused,
        /// <summary>Nobody for now: below ProgramData, and whether a server is installed there could not be
        /// found out. That is not "no server is".</summary>
        Unknown,
    }

    /// <summary>How long to insist, and whether to go on. Only the tests change the times.</summary>
    internal sealed record AppsJsonTiming(int Attempts, int RetryMs, int LockWaitMs)
    {
        public static readonly AppsJsonTiming Default = new(Attempts: 3, RetryMs: 200, LockWaitMs: 5000);

        /// <summary>One attempt and no wait, for a caller that does the insisting itself.</summary>
        public static readonly AppsJsonTiming Once = new(Attempts: 1, RetryMs: 0, LockWaitMs: 0);

        /// <summary>How a pause is spent. A test puts its own step here, and so acts at the exact
        /// moment something is being waited for instead of guessing it with a delay.</summary>
        public Action<int> Wait { get; init; } = Thread.Sleep;

        /// <summary>Why the replacement must not happen any more, or null to go on. Whoever carries a request
        /// for somebody else answers here (<see cref="AppsJsonPipe"/>). Asked once the lock is taken and before
        /// every attempt at the rename over apps.json; never after it, when there is only the backup to finish.</summary>
        public Func<string?> Stop { get; init; } = () => null;

        /// <summary>The same, for the one thing that is worth asking between the last comparison and the
        /// rename: whether time has run out, as it may have while the file was read again. ⚠️ A look at a
        /// clock and nothing more: whatever takes time there gives other programs time to change the file.</summary>
        public Func<string?> TooLate { get; init; } = () => null;
    }

    /// <summary>
    /// Reads and replaces a streaming server's apps.json without ever losing it (10.7.0).
    ///
    /// <para>The rule everything here follows: a file that was not read and understood is not
    /// written. Up to 10.6.2 an apps.json that was locked or malformed counted as an empty one, and
    /// the next sync wrote that back over the user's own entries.</para>
    ///
    /// <para>No dependency on the rest of StreamTweak but <see cref="ServerInstall"/>, and no logging:
    /// StreamTweakService compiles these same files by link, as it does UdpSockets.cs, so that both sides
    /// give the same guarantees. What went wrong is in the result, for the caller to log. Nothing here
    /// throws.</para>
    ///
    /// <para>Beside apps.json: <c>.streamtweak.bak</c>, the version before the last change, and
    /// while a replacement runs <c>.streamtweak.tmp</c> (the new version), <c>.streamtweak.bak.tmp</c>
    /// (the next backup) and <c>.streamtweak.lock</c>. The names are fixed here and never come from a
    /// request.</para>
    /// </summary>
    public static class AppsJsonFile
    {
        public const string FileName = "apps.json";
        /// <summary>Real files are a few KB; past this it is not a list of apps.</summary>
        public const int MaxBytes = 4 * 1024 * 1024;

        private const string BackupSuffix     = ".streamtweak.bak";
        private const string TempSuffix       = ".streamtweak.tmp";
        private const string BackupTempSuffix = ".streamtweak.bak.tmp";
        private const string LockSuffix       = ".streamtweak.lock";

        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        public static string BackupPathOf(string appsJsonPath) => appsJsonPath + BackupSuffix;

        public static string HashOf(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

        /// <summary>The bytes of a document, with a BOM when the file it replaces has one.</summary>
        public static byte[] Encode(string json, bool withBom)
        {
            byte[] text = StrictUtf8.GetBytes(json);
            return withBom ? Bom.Concat(text).ToArray() : text;
        }

        // ── Reading ───────────────────────────────────────────────────────────

        /// <summary>
        /// Reads and checks the file. A file that is held, empty or malformed is read again a couple
        /// of times first: Sunshine and Apollo rewrite apps.json in place, so for an instant it can
        /// be any of the three.
        /// </summary>
        public static AppsJsonSnapshot Read(string path) => Read(path, AppsJsonTiming.Default);

        internal static AppsJsonSnapshot Read(string path, AppsJsonTiming timing)
        {
            for (int attempt = 1; ; attempt++)
            {
                var snapshot = ReadOnce(path);
                bool mayPass = snapshot.Status is AppsJsonReadStatus.Busy or AppsJsonReadStatus.Empty
                                               or AppsJsonReadStatus.Malformed;
                if (!mayPass || attempt >= timing.Attempts) return snapshot;
                timing.Wait(timing.RetryMs);
            }
        }

        private static AppsJsonSnapshot ReadOnce(string path)
        {
            ReadOnlyMemory<byte>? bytes;
            try
            {
                using var fs = OpenShared(path);
                bytes = ReadUpTo(fs, MaxBytes);
            }
            catch (Exception ex)
            {
                return new() { Status = StatusOf(ex), Detail = ex.Message };
            }
            return bytes is { } read ? InspectOwned(read) : TooLarge();
        }

        // Sharing everything: a reader that kept writers out would make a save from the server's own
        // page fail, and Sunshine does not notice when it does.
        private static FileStream OpenShared(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>
        /// All of a stream, or null when it holds more than <paramref name="max"/> bytes. Every file read
        /// here goes through this. The length is asked first, so that an enormous file is not read at
        /// all, but it is not believed: the file may grow meanwhile, and the reading stops by itself.
        /// </summary>
        internal static ReadOnlyMemory<byte>? ReadUpTo(Stream stream, int max)
        {
            long length = stream.Length;
            if (length > max) return null;

            // One byte more than expected: that is where a file that has grown shows.
            var bytes = new byte[(int)length + 1];
            for (int count = 0; ;)
            {
                int n = stream.Read(bytes.AsSpan(count));
                if (n == 0) return bytes.AsMemory(0, count);
                count += n;
                if (count > max) return null;
                if (count == bytes.Length) Array.Resize(ref bytes, (int)Math.Min(2L * bytes.Length, max + 1L));
            }
        }

        private static AppsJsonReadStatus StatusOf(Exception ex) => ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => AppsJsonReadStatus.Missing,
            UnauthorizedAccessException                         => AppsJsonReadStatus.Inaccessible,
            IOException io when IsHeld(io)                      => AppsJsonReadStatus.Busy,
            _                                                   => AppsJsonReadStatus.Failed,
        };

        // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        private static bool IsHeld(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

        /// <summary>
        /// The checks alone, on bytes already read: UTF-8, one JSON document with no name twice in
        /// an object, an object at the root, an array called "apps". What the entries hold is not
        /// judged — the servers and the user put there what they like, and it is not ours to refuse.
        /// </summary>
        public static AppsJsonSnapshot Inspect(ReadOnlySpan<byte> bytes) =>
            bytes.Length > MaxBytes ? TooLarge() : InspectOwned(bytes.ToArray());

        private static AppsJsonSnapshot TooLarge() => new()
        {
            Status = AppsJsonReadStatus.WrongStructure, Problem = AppsJsonProblem.TooLarge,
            Detail = $"larger than {MaxBytes / 1024 / 1024} MB",
        };

        /// <summary>For bytes nobody else has: they become the snapshot's, without another copy.</summary>
        private static AppsJsonSnapshot InspectOwned(ReadOnlyMemory<byte> bytes)
        {
            string hash = HashOf(bytes.Span);
            bool bom = bytes.Span.StartsWith(Bom);

            AppsJsonSnapshot Bad(AppsJsonReadStatus status, AppsJsonProblem problem, string detail) => new()
                { Status = status, Problem = problem, Bytes = bytes, Hash = hash, HasBom = bom, Detail = detail };

            string text;
            // Strictly: decoding a file in another encoding "as well as possible" would put a
            // replacement character in place of every accent, and write that back.
            try { text = StrictUtf8.GetString(bytes.Span[(bom ? Bom.Length : 0)..]); }
            catch (ArgumentException) { return Bad(AppsJsonReadStatus.Malformed, AppsJsonProblem.NotUtf8, "not UTF-8 text"); }

            if (string.IsNullOrWhiteSpace(text))
                return Bad(AppsJsonReadStatus.Empty, AppsJsonProblem.NoText, $"{bytes.Length} bytes, no text");

            try
            {
                // A name twice in one object is valid to some parsers and means something different to
                // each; rewriting the document would silently drop one of the two.
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Bad(AppsJsonReadStatus.WrongStructure, AppsJsonProblem.RootNotObject, $"the document is {root.ValueKind}");
                if (!root.TryGetProperty("apps", out var apps))
                    return Bad(AppsJsonReadStatus.WrongStructure, AppsJsonProblem.AppsMissing, "no \"apps\"");
                if (apps.ValueKind != JsonValueKind.Array)
                    return Bad(AppsJsonReadStatus.WrongStructure, AppsJsonProblem.AppsNotArray, $"\"apps\" is {apps.ValueKind}");
                return new()
                {
                    Status = AppsJsonReadStatus.Valid, Bytes = bytes, Hash = hash, HasBom = bom, Text = text,
                    HasEnv = root.TryGetProperty("env", out _),
                };
            }
            catch (JsonException ex)
            {
                return Bad(AppsJsonReadStatus.Malformed,
                           OnlyDuplicates(text) ? AppsJsonProblem.DuplicateProperty : AppsJsonProblem.Syntax, ex.Message);
            }
        }

        private static bool OnlyDuplicates(string text)
        {
            try { using var _ = JsonDocument.Parse(text); return true; }
            catch (JsonException) { return false; }
        }

        // ── Replacing ─────────────────────────────────────────────────────────

        /// <summary>
        /// Puts <paramref name="content"/> in place of apps.json, provided the file is still the
        /// version with <paramref name="expectedHash"/> — the one the new content was built from.
        ///
        /// <para>The content is copied before anything else: what is checked, hashed, written, read back
        /// and reported is that one copy, whatever the caller does with its own meanwhile.</para>
        ///
        /// <para>One replacement at a time per file, from any thread or process: the whole sequence
        /// runs while holding the lock file. The original is read, compared and checked; the new version
        /// and the next backup are written to temporary files with the original's permissions, flushed
        /// and read back; then the new version is renamed over apps.json, and only then the next backup
        /// over the previous one. The original is compared again right before every attempt at the first
        /// rename, so a temporary file made from a version since replaced is never used. The same goes for
        /// what an earlier run left: apps.json is read again after every wait, and each decision, Unchanged
        /// included, rests on a reading with no wait after it.</para>
        ///
        /// <para>So a replacement that does not happen, for whatever reason, leaves the previous backup
        /// alone. The price is an instant, between the two renames, in which apps.json is new and the backup
        /// one version behind. If the process dies there, or somebody holds the backup just then, the
        /// version in between is whole in <c>.streamtweak.bak.tmp</c>, and the next call that finds a valid
        /// apps.json puts it in its place before doing anything else. A call that finds none leaves every
        /// copy where it is.</para>
        ///
        /// <para>A rename and not File.Replace: that one moves the original away first, and if it is
        /// interrupted there is no apps.json at all (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2) — the server
        /// would then start with its default list.</para>
        ///
        /// <para>⚠️ The lock binds StreamTweak only. A server or an editor that writes between the last
        /// comparison and the rename is not seen; without its cooperation that instant cannot be closed.</para>
        /// </summary>
        public static AppsJsonReplaceResult Replace(string path, ReadOnlySpan<byte> content, string expectedHash) =>
            Replace(path, content, expectedHash, AppsJsonTiming.Default);

        internal static AppsJsonReplaceResult Replace(string path, ReadOnlySpan<byte> content, string expectedHash, AppsJsonTiming timing)
        {
            // Kept outside: letting go of the lock comes after the outcome, and must not change it.
            AppsJsonReplaceResult? done = null;
            try
            {
                if (!IsAppsJsonPath(path)) return Refused("not an absolute path to an apps.json");
                path = Path.GetFullPath(path);

                var incoming = Inspect(content);
                if (!incoming.IsValid) return Refused($"the new content is not usable: {incoming.Problem}, {incoming.Detail}");

                using var guard = TakeLock(path, timing, out var lockError);
                if (guard == null) return lockError!;
                if (timing.Stop() is { } why) return new(AppsJsonReplaceStatus.Failed, why);
                return done = ReplaceLocked(path, incoming, expectedHash, timing);
            }
            catch (Exception ex) { return done ?? Failed("unexpected", ex); }
        }

        private static AppsJsonReplaceResult ReplaceLocked(string path, AppsJsonSnapshot incoming, string expectedHash,
                                                           AppsJsonTiming timing)
        {
            var original = Read(path, timing);
            if (original.IsValid && FinishLastRun(path, ref original, timing) is { } blocked) return blocked;
            // Not usable, at once or after a wait. Nothing is replaced then, whatever hash the request names,
            // because the backup must always be a good copy. And nothing an earlier run left is touched:
            // without a document to compare them with, there is no telling which of those copies is needed,
            // and one may be the last good one.
            if (!original.IsValid)
                return Compare(original, expectedHash) ?? Refused($"the file itself is not usable: {original.Problem}, {original.Detail}");

            // Nothing of an earlier run waits any more, so only this one can leave a backup behind.
            var result = ReplaceSettled(path, original, incoming, expectedHash, timing);
            return result with { BackupPending = result.BackupPending ?? false };
        }

        /// <summary>The replacement itself, on a valid original and with no leftovers around.</summary>
        private static AppsJsonReplaceResult ReplaceSettled(string path, AppsJsonSnapshot original, AppsJsonSnapshot incoming,
                                                            string expectedHash, AppsJsonTiming timing)
        {
            string temp = path + TempSuffix, nextBackup = path + BackupTempSuffix;

            if (Compare(original, expectedHash) is { } early) return early;
            if (original.Hash == incoming.Hash) return new(AppsJsonReplaceStatus.Unchanged, "same content", original.Hash);

            var info = new FileInfo(path);
            if (info.LinkTarget != null) return Refused("apps.json is a link");     // the rename would replace the link
            if (info.IsReadOnly) return Failed("apps.json is read-only", null);
            // Without a backup nothing is replaced, so what would stop it is looked for first.
            if (BackupObstacle(path, timing) is { } obstacle) return Failed("the backup could not be made", obstacle);

            byte[] rights;
            try { rights = RightsOf(path); }
            catch (Exception ex) { return Failed("the file's permissions could not be read", ex); }

            bool installed = false;
            try
            {
                // In this order, and removed in the opposite one: see FinishLastRun.
                try { WriteWhole(temp, incoming.Bytes.Span, rights); }
                catch (Exception ex) { return Failed("the new content could not be written", ex); }
                try { WriteWhole(nextBackup, original.Bytes.Span, rights); }
                catch (Exception ex) { return Failed("the backup could not be made", ex); }

                if (Install(path, temp, expectedHash, timing) is { } stopped) return stopped;
                installed = true;
            }
            finally
            {
                if (!installed && TryRemove(nextBackup, out _)) TryRemove(temp, out _);
            }

            // apps.json is the new version: from here on nothing undoes that, and nothing may say otherwise.
            Exception? late;
            try { late = PromoteBackup(path, timing); }
            catch (Exception ex) { late = ex; }
            return new(AppsJsonReplaceStatus.Written,
                       late == null ? "" : $"the new backup waits in {Path.GetFileName(nextBackup)} until the next run: {late.Message}",
                       incoming.Hash, BackupPending: late != null);
        }

        /// <summary>The rename over apps.json. Null when it is done; otherwise why not, and nothing has changed.</summary>
        private static AppsJsonReplaceResult? Install(string path, string temp, string expectedHash, AppsJsonTiming timing)
        {
            for (int attempt = 1; ; attempt++)
            {
                // Before the comparison: nothing that takes time should come between that and the rename.
                if (timing.Stop() is { } why) return new(AppsJsonReplaceStatus.Failed, why);

                // Every time, not once: while we waited for the file to be let go, whoever held it
                // may have written it, and our temporary file is then built on an old version.
                var changed = Compare(ReadOnce(path), expectedHash);
                if (changed != null)
                {
                    if (changed.Status != AppsJsonReplaceStatus.Busy || attempt >= timing.Attempts) return changed;
                }
                else
                {
                    if (timing.TooLate() is { } late) return new(AppsJsonReplaceStatus.Failed, late);
                    try
                    {
                        File.Move(temp, path, overwrite: true);
                        return null;
                    }
                    // Windows answers "access denied", not "in use", for a rename over a file
                    // somebody has open: worth waiting for either way.
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        if (attempt >= timing.Attempts)
                            return IsOpenElsewhere(path)
                                ? new(AppsJsonReplaceStatus.Busy, $"apps.json is in use: {ex.Message}")
                                : Failed("apps.json could not be replaced", ex);
                    }
                }
                timing.Wait(timing.RetryMs);
            }
        }

        // ── The backup ────────────────────────────────────────────────────────

        /// <summary>
        /// What a run that was cut short left behind; with the lock held, nobody is still using it. Which
        /// files there are says how far it got, because .tmp is made first and removed last:
        ///
        /// <para>• .tmp is there: apps.json was not replaced. Both temporary files go, the backup stays.</para>
        /// <para>• only .bak.tmp: apps.json was replaced and the backup did not follow. It does now —
        /// unless the file is no good, or holds what apps.json holds, and so is not a version before it.</para>
        ///
        /// <para>All the waiting is done here, and after each wait apps.json is read again before anything
        /// is decided: the lock does not bind the server, which may have saved it meanwhile, and a copy
        /// replaced or deleted on an older reading may be the one that is needed.</para>
        ///
        /// Null when all is in order, or why this run cannot go on. Null as well when apps.json has stopped
        /// being usable: what is left stays as it is, and the caller sees it in <paramref name="current"/>.
        /// </summary>
        /// <param name="current">apps.json as last read, renewed after every wait. Valid when this is called:
        /// only a document that was read and understood can be compared, and "could not be read" is not
        /// "is different".</param>
        private static AppsJsonReplaceResult? FinishLastRun(string path, ref AppsJsonSnapshot current, AppsJsonTiming timing)
        {
            for (int attempt = 1; ; attempt++)
            {
                var stuck = SettleLeftovers(path, current);
                if (stuck == null || attempt >= timing.Attempts) return stuck;
                timing.Wait(timing.RetryMs);
                // With its own insistence: a server that saves in place leaves it empty or cut for an instant.
                current = Read(path, timing);
                if (!current.IsValid) return null;
            }
        }

        /// <summary>One attempt of <see cref="FinishLastRun"/>. Nothing in it waits, or <paramref name="current"/>
        /// would no longer be what is there.</summary>
        private static AppsJsonReplaceResult? SettleLeftovers(string path, AppsJsonSnapshot current)
        {
            string temp = path + TempSuffix, nextBackup = path + BackupTempSuffix;

            // What goes below is known to be of no use, and not just something by that name.
            bool useless = File.Exists(temp) && !IsLink(temp);
            if (!Exists(temp) && File.Exists(nextBackup) && !IsLink(nextBackup))
            {
                var pending = ReadOnce(nextBackup);
                if (pending.Status is AppsJsonReadStatus.Busy or AppsJsonReadStatus.Inaccessible or AppsJsonReadStatus.Failed)
                    return Failed("the last run's backup could not be read", new IOException(pending.Detail));
                if (pending.IsValid && pending.Hash != current.Hash)
                    return (BackupObstacle(path, AppsJsonTiming.Once) ?? PromoteBackup(path, AppsJsonTiming.Once)) is { } stuck
                        ? Failed("the last run's backup could not be put in place", stuck) with { BackupPending = true } : null;
                useless = true;
            }
            return TryRemove(nextBackup, out var error) && TryRemove(temp, out error)
                ? null : Failed("a temporary file is in the way", error) with { BackupPending = useless ? false : null };
        }

        /// <summary>What would keep a new backup from taking the place of the one there is, or null.</summary>
        private static Exception? BackupObstacle(string path, AppsJsonTiming timing)
        {
            string backup = path + BackupSuffix;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (!Exists(backup)) return null;
                    if (Directory.Exists(backup) || IsLink(backup)) return new IOException($"{Path.GetFileName(backup)} is not a file of ours");
                    if (new FileInfo(backup).IsReadOnly) return new IOException($"{Path.GetFileName(backup)} is read-only");
                    // Opened for nobody else, and not read: this says whether somebody has it open.
                    using var _ = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None);
                    return null;
                }
                catch (FileNotFoundException) { return null; }
                catch (Exception ex) { if (attempt >= timing.Attempts) return ex; }
                timing.Wait(timing.RetryMs);
            }
        }

        /// <summary>The next backup over the previous one. Null when done; otherwise why not, and both are still there.</summary>
        private static Exception? PromoteBackup(string path, AppsJsonTiming timing)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { File.Move(path + BackupTempSuffix, path + BackupSuffix, overwrite: true); return null; }
                catch (Exception ex) { if (attempt >= timing.Attempts) return ex; }
                timing.Wait(timing.RetryMs);
            }
        }

        /// <summary>Null when the file is the expected version; otherwise the result to stop with.</summary>
        private static AppsJsonReplaceResult? Compare(AppsJsonSnapshot now, string expectedHash) => now.Status switch
        {
            AppsJsonReadStatus.Missing      => new(AppsJsonReplaceStatus.Missing, now.Detail),
            AppsJsonReadStatus.Busy         => new(AppsJsonReplaceStatus.Busy, now.Detail),
            AppsJsonReadStatus.Inaccessible => new(AppsJsonReplaceStatus.Failed, now.Detail),
            AppsJsonReadStatus.Failed       => new(AppsJsonReplaceStatus.Failed, now.Detail),
            _ => string.Equals(now.Hash, expectedHash, StringComparison.OrdinalIgnoreCase)
                    ? null : new(AppsJsonReplaceStatus.Conflict, "apps.json is no longer the version that was read"),
        };

        // ── Pieces of a replacement ───────────────────────────────────────────

        /// <summary>
        /// The lock: a file beside apps.json opened for nobody else. It works between threads and
        /// between processes, and Windows lets go of it when a process dies — so a file left there by
        /// a power cut means nothing: what counts is whether it is open, not whether it exists.
        /// </summary>
        private static FileStream? TakeLock(string path, AppsJsonTiming timing, out AppsJsonReplaceResult? error)
        {
            string file = path + LockSuffix;
            long until = Environment.TickCount64 + timing.LockWaitMs;
            int refusals = 0;
            while (true)
            {
                try
                {
                    if (IsLink(file)) { error = Refused("the lock file is a link"); return null; }
                    error = null;
                    return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                                          bufferSize: 1, FileOptions.DeleteOnClose);
                }
                catch (DirectoryNotFoundException ex) { error = new(AppsJsonReplaceStatus.Missing, ex.Message); return null; }
                catch (IOException ex) when (IsHeld(ex))
                {
                    error = new(AppsJsonReplaceStatus.Busy, "another replacement is still running");
                    refusals = 0;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Also what the last holder's file answers in the instant it is being deleted, so
                    // that alone says nothing. Refused three times running with no such file there, it is
                    // most likely the folder that takes no files: a rule of thumb, not a proof, and enough
                    // to stop — nothing has been touched, and the caller can ask again.
                    error = Failed("no file can be made in this folder", ex);
                    refusals = IsAbsent(file) ? refusals + 1 : 0;
                    if (refusals >= 3) return null;
                }

                if (Environment.TickCount64 >= until) return null;
                timing.Wait(Math.Min(25, Math.Max(1, timing.LockWaitMs)));
            }
        }

        /// <summary>A new file with these bytes and these permissions, on the disk and read back.</summary>
        private static void WriteWhole(string file, ReadOnlySpan<byte> bytes, byte[] rights)
        {
            using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // Before the content: a restricted apps.json is never readable by more people, not
                // even for an instant under another name.
                SetRights(file, rights);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            if (!Holds(file, bytes)) throw new IOException("the file does not hold what was written");
        }

        /// <summary>True when the file is these bytes and nothing more. Never reads past them.</summary>
        internal static bool Holds(string file, ReadOnlySpan<byte> bytes)
        {
            try
            {
                if (IsLink(file)) return false;
                using var fs = OpenShared(file);
                var found = ReadUpTo(fs, bytes.Length);
                return found is { } read && read.Span.SequenceEqual(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>Only when Windows says there is nothing by that name; a file being deleted answers otherwise.</summary>
        private static bool IsAbsent(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (Exception ex) { return ex is FileNotFoundException or DirectoryNotFoundException; }
        }

        private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

        /// <summary>True when the file is gone, or never was. A folder or a link by that name is not ours to delete.</summary>
        private static bool TryRemove(string file, out Exception? error)
        {
            error = null;
            try
            {
                if (IsLink(file) || Directory.Exists(file)) { error = new IOException($"{Path.GetFileName(file)} is not a file of ours"); return false; }
                File.Delete(file);
                return true;
            }
            catch (Exception ex) { error = ex; return false; }
        }

        private static bool IsLink(string path)
        {
            try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        private static bool IsOpenElsewhere(string path)
        {
            try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
            catch (IOException ex) { return IsHeld(ex); }
            catch { return false; }
        }

        private static byte[] RightsOf(string path) =>
            new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();

        /// <summary>
        /// The access list as it is, entry by entry. Not FileInfo.SetAccessControl, which works out the
        /// inherited entries again from the folder: a file moved in from elsewhere keeps the ones it
        /// came with, and would lose them. The owner is not carried over: it becomes the account that
        /// writes.
        /// </summary>
        private static void SetRights(string file, byte[] rights)
        {
            // "This list follows its folder" is kept only when asked for: without the REQ bit Windows
            // sets the same entries and drops the mark, and later changes to the folder pass the file by.
            var sd = (byte[])rights.Clone();
            var control = BitConverter.ToUInt16(sd, 2);
            if ((control & SE_DACL_AUTO_INHERITED) != 0)
                BitConverter.TryWriteBytes(sd.AsSpan(2), (ushort)(control | SE_DACL_AUTO_INHERIT_REQ));

            if (!SetFileSecurityW(file, DACL_SECURITY_INFORMATION, sd))
                throw new IOException($"permissions not set (error {Marshal.GetLastWin32Error()})");
        }

        private const uint   DACL_SECURITY_INFORMATION = 4;
        private const ushort SE_DACL_AUTO_INHERIT_REQ  = 0x0100;
        private const ushort SE_DACL_AUTO_INHERITED    = 0x0400;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileSecurityW(string fileName, uint securityInformation, byte[] securityDescriptor);

        private static AppsJsonReplaceResult Refused(string why) => new(AppsJsonReplaceStatus.Refused, why);

        private static AppsJsonReplaceResult Failed(string what, Exception? ex) =>
            new(AppsJsonReplaceStatus.Failed, ex == null ? what : $"{what}: {ex.Message}");

        // ── Whose file it is ──────────────────────────────────────────────────

        private static readonly string[] ServerFolders = { "Sunshine", "Apollo", "Vibeshine", "Vibepollo" };

        /// <summary>
        /// Who writes this apps.json. The tray app asks to choose the way; the service asks again for
        /// itself and writes only what is <see cref="AppsJsonOwner.Service"/>.
        ///
        /// <para>Only an administrator can make a folder in Program Files, so there a known server's name is
        /// enough. Any user can make one in ProgramData, so there the name proves nothing: it takes a server
        /// that Windows has installed as a service, in that very folder. The name is still needed for the
        /// service to write: in a folder called otherwise an installed server's file is the user's to write,
        /// if they may. But the question is asked all the same, because not knowing is no reason to write.</para>
        /// </summary>
        public static AppsJsonOwner OwnerOf(string path) => OwnerOf(path,
            new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            },
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ServerInstall.Of);

        internal static AppsJsonOwner OwnerOf(string path, string[] programFiles, string programData,
                                              Func<string, ServerInstallState> installed)
        {
            if (!IsAppsJsonPath(path)) return AppsJsonOwner.Refused;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { return AppsJsonOwner.Refused; }

            bool inData = IsBelow(full, programData);
            if (!inData && !programFiles.Any(b => IsBelow(full, b))) return AppsJsonOwner.User;

            // Any user may also point a folder below ProgramData somewhere else. Below Program Files only an
            // administrator can, so a link there is somebody's own arrangement.
            if (inData)
            {
                if (HasLink(full, programData) is not { } link) return AppsJsonOwner.Unknown;
                if (link) return AppsJsonOwner.Refused;
            }

            string folder = Path.GetDirectoryName(full) ?? "";
            bool named = folder.Split(Path.DirectorySeparatorChar).Any(part => ServerFolders.Contains(part, StringComparer.OrdinalIgnoreCase));
            var ifThere = named ? AppsJsonOwner.Service : AppsJsonOwner.User;

            if (!inData) return ifThere;
            return installed(full) switch
            {
                ServerInstallState.Installed => ifThere,
                ServerInstallState.Absent    => AppsJsonOwner.User,
                _                            => AppsJsonOwner.Unknown,
            };
        }

        private static bool IsAppsJsonPath(string? path) =>
            !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            string.Equals(Path.GetFileName(path), FileName, StringComparison.OrdinalIgnoreCase);

        // With the separator: "C:\Program FilesX" is not below "C:\Program Files".
        private static bool IsBelow(string full, string baseDir) =>
            !string.IsNullOrEmpty(baseDir) &&
            full.StartsWith(baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        /// <summary>Null when it cannot be told.</summary>
        private static bool? HasLink(string full, string baseDir)
        {
            string stop = baseDir.TrimEnd(Path.DirectorySeparatorChar);
            bool? found = false;
            for (string? p = full; p != null && p.Length > stop.Length; p = Path.GetDirectoryName(p))
            {
                try { if (IsLink(p)) return true; }
                catch { found = null; }
            }
            return found;
        }
    }
}
