using System;
using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StreamTweak
{
    /// <summary>How a line on the pipe ended.</summary>
    internal enum PipeLineEnd
    {
        /// <summary>With its line break: all of it is here.</summary>
        Complete,
        /// <summary>The other side closed first. What came before, if anything, is not a whole message.</summary>
        Closed,
        /// <summary>Longer than allowed; not read to the end.</summary>
        TooLong,
    }

    internal readonly record struct PipeLine(string Text, PipeLineEnd End);

    /// <summary>
    /// The pipe command that carries a replacement of apps.json from the tray app to StreamTweakService
    /// (10.7.0): its messages, their limits, and the service's half of the work. The tray app's half is
    /// <see cref="AppsJsonWriter"/>; what happens to the file is <see cref="AppsJsonFile"/>'s. The service
    /// compiles this file by link.
    ///
    /// <para>A new command and not new fields on WRITEFILE: an older service would ignore the fields and
    /// write the file the old way. It answers this one "unknown command".</para>
    ///
    /// <para>Request, one line: <c>{"Command","Path","Content":base64,"ExpectedHash","Deadline"}</c>. The line
    /// break is what makes it a request; without it nothing is done, even if the JSON is whole.<br/>
    /// Answer, one line: <c>{"status","hash","backupPending":true|false|null,"detail"}</c>, or one of
    /// <see cref="KnownErrors"/>, all of which are given before anything is done. No answer says nothing
    /// about the file.</para>
    ///
    /// <para>One request per connection, so the connection is its identity. While the service works it looks
    /// at two things before it replaces the file (<see cref="AppsJsonTiming.Stop"/>): whether the deadline has
    /// passed and whether the client is still there; and at the deadline alone once more, right before the
    /// rename (<see cref="AppsJsonTiming.TooLate"/>). They keep a request nobody waits for any more from being
    /// carried out late, on a file that has come back to the version it names. ⚠️ They are no proof that it
    /// was not: between the last look and the rename there is an instant that cannot be closed.</para>
    /// </summary>
    internal static class AppsJsonPipe
    {
        public const string Command = "REPLACEAPPSJSON";

        /// <summary>The document in base64 plus room for a fully escaped Windows path and the envelope.</summary>
        public const int MaxRequestChars = MaxContentChars + 256 * 1024;
        public const int MaxAnswerChars  = 16 * 1024;
        public const int MaxDetailChars  = 300;
        /// <summary>The base64 of the largest document. One or two bytes more take no more characters:
        /// only the decoded length tells.</summary>
        public const int MaxContentChars = (AppsJsonFile.MaxBytes + 2) / 3 * 4;

        /// <summary>No request is good for longer than this; a deadline further away is not one of ours.</summary>
        public const int MaxValidityMs = 60_000;

        public const string Unauthorized   = "ERROR:unauthorized";
        public const string EmptyCommand   = "ERROR:empty command";
        public const string InvalidJson    = "ERROR:invalid json";
        public const string MissingFields  = "ERROR:missing fields";
        public const string UnknownCommand = "ERROR:unknown command";
        public const string TooLarge       = "ERROR:request too large";

        /// <summary>The service gives these before it touches anything, and only then. Any other "ERROR:" is
        /// not known to mean that.</summary>
        public static readonly string[] KnownErrors =
            { Unauthorized, EmptyCommand, InvalidJson, MissingFields, UnknownCommand, TooLarge };

        /// <summary>
        /// Milliseconds since Windows started: the same count for every process, not touched by changes to
        /// the clock, and running on while the PC sleeps — a request made before a sleep is old after it.
        /// Asked of Windows and not of Environment.TickCount64, which from .NET 11 leaves sleep out.
        /// </summary>
        public static long Now() => (long)GetTickCount64();

        // ── Lines ─────────────────────────────────────────────────────────────

        /// <summary>
        /// One line of UTF-8, or as much of it as <paramref name="max"/> characters allow:
        /// StreamReader.ReadLineAsync has no limit, and does not say whether the line break was there. "\n",
        /// "\r\n" and "\r" all end it, as there, and "\r" at once. A BOM before it is dropped; bytes that are
        /// not UTF-8 become U+FFFD. There is one line per connection each way: what follows it is not kept.
        ///
        /// <para>⚠️ From the pipe itself, and never by way of a StreamReader's ReadAsync: when a read fills its
        /// buffer exactly, that one reads again before it hands anything over. The line break is there
        /// already, whoever sent it is waiting for the answer, and both wait for ever. Here every read that
        /// brings something is looked at before the next.</para>
        /// </summary>
        public static async Task<PipeLine> ReadLineAsync(Stream pipe, int max, CancellationToken ct)
        {
            var text = new StringBuilder();
            var decoder = Encoding.UTF8.GetDecoder();       // keeps a character cut in two until the rest comes
            var bytes = new byte[4096];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            bool atStart = true;
            while (true)
            {
                int n = await pipe.ReadAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
                // Neither byte is ever part of another character in UTF-8.
                int end = bytes.AsSpan(0, n).IndexOfAny((byte)'\n', (byte)'\r');
                int got = decoder.GetChars(bytes, 0, end < 0 ? n : end, chars, 0, flush: n == 0 || end >= 0);
                int from = atStart && got > 0 && chars[0] == '\uFEFF' ? 1 : 0;
                if (got > 0) atStart = false;
                if (text.Length + got - from > max) return new("", PipeLineEnd.TooLong);
                text.Append(chars, from, got - from);
                if (n == 0) return new(text.ToString(), PipeLineEnd.Closed);
                if (end >= 0) return new(text.ToString(), PipeLineEnd.Complete);
            }
        }

        /// <summary>Reads on, keeping nothing, until the other side closes.</summary>
        public static async Task UntilClosedAsync(Stream pipe, CancellationToken ct)
        {
            var bytes = new byte[4096];
            while (await pipe.ReadAsync(bytes.AsMemory(), ct).ConfigureAwait(false) > 0) { }
        }

        // ── The request ───────────────────────────────────────────────────────

        /// <summary>The request without its line break, which the client sends by itself, last.</summary>
        public static ReadOnlyMemory<byte> Request(string path, ReadOnlySpan<byte> content, string expectedHash, long deadline)
        {
            var buffer = new ArrayBufferWriter<byte>(Base64.GetMaxEncodedToUtf8Length(content.Length) + 1024);
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("Command", Command);
                json.WriteString("Path", path);
                // Not as a string: the default encoder writes every '+' of one as \u002B, six characters.
                json.WriteBase64String("Content", content);
                json.WriteString("ExpectedHash", expectedHash);
                json.WriteNumber("Deadline", deadline);
                json.WriteEndObject();
            }
            return buffer.WrittenMemory;
        }

        // ── The service's half ────────────────────────────────────────────────

        /// <summary>What the service's half depends on. Only the tests change it.</summary>
        internal sealed record Host(Func<string, AppsJsonOwner> OwnerOf, AppsJsonTiming Timing, Func<long> Now)
        {
            public static readonly Host Default = new(AppsJsonFile.OwnerOf, AppsJsonTiming.Default, AppsJsonPipe.Now);
        }

        /// <summary>
        /// Carries out a request, from its fields to the answer's line. Everything is over when it returns:
        /// the service must wait for it before it lets go of the connection, because to the client a closed
        /// connection means that nothing more can happen. Never throws.
        /// </summary>
        /// <param name="clientIsThere">Whether whoever asked is still connected.</param>
        /// <param name="log">The service's log. What goes wrong in it changes nothing.</param>
        public static string Answer(string? path, string? content, string? expectedHash, long? deadline,
                                    Func<bool> clientIsThere, Action<string> log) =>
            Answer(path, content, expectedHash, deadline, clientIsThere, log, Host.Default);

        internal static string Answer(string? path, string? content, string? expectedHash, long? deadline,
                                      Func<bool> clientIsThere, Action<string> log, Host host)
        {
            if (string.IsNullOrWhiteSpace(path) || content == null || string.IsNullOrWhiteSpace(expectedHash) || deadline is not { } until)
                return MissingFields;

            var clock = Stopwatch.StartNew();
            int bytes = 0;
            var result = Carry();
            Say(log, $"{result.Status} in {clock.ElapsedMilliseconds} ms · {Place(path, AppsJsonOwner.Service)} · {bytes} bytes · " +
                     Tail(expectedHash, result.Hash, result.BackupPending, result.Detail, path));
            return Format(result with { Detail = Tidy(result.Detail, path) });

            AppsJsonReplaceResult Carry()
            {
                try
                {
                    string? Expired() => host.Now() >= until ? "the request had expired; nothing was replaced" : null;
                    string? Stop() => Expired() ?? (clientIsThere() ? null : "whoever asked has gone; nothing was replaced");

                    if (until - host.Now() > MaxValidityMs) return Refused("the request's deadline makes no sense");
                    if (Stop() is { } late) return new(AppsJsonReplaceStatus.Failed, late);

                    // By its length first, then by what it decodes to, and only then is there a buffer for it.
                    if (content.Length > MaxContentChars) return Refused("the new content is too large");
                    if (!Base64.IsValid(content, out int length)) return Refused("the new content is not base64");
                    if (length > AppsJsonFile.MaxBytes) return Refused("the new content is too large");
                    bytes = length;

                    // Asked again here, whatever the client made of it.
                    var owner = host.OwnerOf(path);
                    if (owner == AppsJsonOwner.Unknown)
                        return new(AppsJsonReplaceStatus.Failed, "whether a server is installed in this folder could not be found out");
                    if (owner != AppsJsonOwner.Service) return Refused("this file is not the service's to write");

                    var decoded = new byte[length];
                    if (!Convert.TryFromBase64String(content, decoded, out int n) || n != length)
                        return Refused("the new content is not base64");
                    return AppsJsonFile.Replace(path, decoded, expectedHash, host.Timing with { Stop = Stop, TooLate = Expired });
                }
                // Replace does not throw, so nothing has been replaced here.
                catch (Exception ex) { return new(AppsJsonReplaceStatus.Failed, $"unexpected: {ex.Message}"); }
            }

            static AppsJsonReplaceResult Refused(string why) => new(AppsJsonReplaceStatus.Refused, why);
        }

        /// <summary>
        /// Whether the client's end of a connected pipe is still open. Only a clear no counts as one: for
        /// anything else there is the deadline.
        /// </summary>
        public static bool ClientIsThere(PipeStream pipe)
        {
            try
            {
                // It takes nothing out of the pipe, and does not wait: the pipe is opened for asynchronous use.
                if (PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero)) return true;
                return Marshal.GetLastWin32Error() is not (ERROR_BROKEN_PIPE or ERROR_NO_DATA or ERROR_PIPE_NOT_CONNECTED);
            }
            catch { return true; }
        }

        // ── The answer ────────────────────────────────────────────────────────

        // By name, one by one: the numbers behind the enum are nobody's business but the compiler's.
        private static readonly (AppsJsonReplaceStatus Status, string Name)[] StatusNames =
        {
            (AppsJsonReplaceStatus.Written,   "Written"),
            (AppsJsonReplaceStatus.Unchanged, "Unchanged"),
            (AppsJsonReplaceStatus.Conflict,  "Conflict"),
            (AppsJsonReplaceStatus.Missing,   "Missing"),
            (AppsJsonReplaceStatus.Busy,      "Busy"),
            (AppsJsonReplaceStatus.Refused,   "Refused"),
            (AppsJsonReplaceStatus.Failed,    "Failed"),
        };

        internal static string Format(AppsJsonReplaceResult result)
        {
            var buffer = new ArrayBufferWriter<byte>(512);
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("status", Array.Find(StatusNames, s => s.Status == result.Status).Name);
                json.WriteString("hash", result.Hash);
                if (result.BackupPending is { } pending) json.WriteBoolean("backupPending", pending);
                else json.WriteNull("backupPending");
                json.WriteString("detail", Shortened(result.Detail));
                json.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.WrittenSpan);

            // Not between the two halves of a character.
            static string Shortened(string s) => s.Length <= MaxDetailChars ? s
                : s[..(char.IsHighSurrogate(s[MaxDetailChars - 1]) ? MaxDetailChars - 1 : MaxDetailChars)];
        }

        /// <summary>
        /// An answer read back, or null when it is not one that can be relied upon: something else than
        /// what <see cref="Format"/> writes, or a success about another content than the one asked for.
        /// </summary>
        internal static AppsJsonReplaceResult? Parse(string line, string requestedHash)
        {
            // Format writes nothing but ASCII, so this can only be what is left of bytes damaged on the way.
            if (line.Contains('\uFFFD')) return null;
            try
            {
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (Text("status") is not { } name || Text("hash") is not { } hash || Text("detail") is not { } detail) return null;
                int known = Array.FindIndex(StatusNames, s => s.Name == name);
                if (known < 0 || !root.TryGetProperty("backupPending", out var backup)) return null;

                bool? pending;
                switch (backup.ValueKind)
                {
                    case JsonValueKind.True:  pending = true;  break;
                    case JsonValueKind.False: pending = false; break;
                    case JsonValueKind.Null:  pending = null;  break;
                    default: return null;
                }

                var status = StatusNames[known].Status;
                bool success = status is AppsJsonReplaceStatus.Written or AppsJsonReplaceStatus.Unchanged;
                if (success && !string.Equals(hash, requestedHash, StringComparison.OrdinalIgnoreCase)) return null;
                return new(status, detail, hash, pending);

                string? Text(string property) =>
                    root.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
        }

        // ── Log lines, the same on both sides ─────────────────────────────────

        /// <summary>
        /// The two versions, the backup and the reason. Eight digits of each hash are enough to find the same
        /// request in the other side's log; they do not identify it.
        /// </summary>
        internal static string Tail(string expectedHash, string hash, bool? backupPending, string detail, string path) =>
            $"from {Short(expectedHash)}{(hash.Length > 0 ? $" to {Short(hash)}" : "")} · backup " +
            (backupPending switch { true => "waiting", false => "in order", null => "unknown" }) +
            (detail.Length > 0 ? $" · {Tidy(detail, path)}" : "");

        /// <summary>Where a file is, for a log: the server's folder, but nothing of a user's own path.</summary>
        internal static string Place(string path, AppsJsonOwner owner)
        {
            if (owner != AppsJsonOwner.Service) return owner == AppsJsonOwner.User ? "the user's own folder" : "a folder of nobody's";
            try { return Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))) is { Length: > 0 } server ? server : "?"; }
            catch { return "?"; }
        }

        /// <summary>System messages quote whole paths; the file's name says enough.</summary>
        internal static string Tidy(string detail, string path)
        {
            try
            {
                string? folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder))
                    detail = detail.Replace(folder + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            return detail.ReplaceLineEndings(" ");
        }

        internal static void Say(Action<string> log, string line)
        {
            try { log("[apps.json] " + line); }
            catch { }       // a log line never changes an outcome
        }

        private static string Short(string hash) => hash.Length > 8 ? hash[..8] : hash;

        // ── Windows ───────────────────────────────────────────────────────────

        private const int ERROR_BROKEN_PIPE = 109, ERROR_NO_DATA = 232, ERROR_PIPE_NOT_CONNECTED = 233;

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, IntPtr buffer, int size,
                                                 IntPtr read, IntPtr available, IntPtr leftInMessage);
    }
}
