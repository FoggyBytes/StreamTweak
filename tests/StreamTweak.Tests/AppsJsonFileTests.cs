using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace StreamTweak.Tests;

/// <summary>
/// AppsJsonFile (10.7.0, block A): what it reads, what it refuses, and that apps.json is always
/// either the old version or the new one. Synthetic files in the test's own folder only.
/// </summary>
public static class AppsJsonFileTests
{
    private const string Original = """
        {
            "env": { "PATH": "$(PATH);C:\\Tools" },
            "apps": [
                { "name": "Desktop", "image-path": "desktop.png" },
                { "name": "Città d'autunno", "cmd": "C:\\Giochi\\città.exe", "fork-field": { "keep": [1, null, "x"] } }
            ],
            "fork-root": true
        }
        """;

    // Quick, for cases whose outcome does not depend on how long we insist.
    internal static readonly AppsJsonTiming Quick = new(Attempts: 3, RetryMs: 20, LockWaitMs: 300);
    // Insists for long enough that the test decides when the obstacle goes.
    private static readonly AppsJsonTiming Patient = new(Attempts: 200, RetryMs: 20, LockWaitMs: 10_000);

    public static IEnumerable<TestCase> Cases()
    {
        // ── Reading ───────────────────────────────────────────────────────────

        foreach (var (id, name, text, status) in new[]
        {
            ("T04a", "zero bytes",       "",                                          AppsJsonReadStatus.Empty),
            ("T04b", "white space",      " \r\n\t ",                                  AppsJsonReadStatus.Empty),
            ("T04c", "a BOM alone",      "\uFEFF",                                    AppsJsonReadStatus.Empty),
            ("T04d", "cut short",        Original[..(Original.Length / 2)],           AppsJsonReadStatus.Malformed),
            ("T04e", "a comma too many", "{\"env\":{},\"apps\":[{\"name\":\"A\"},]}", AppsJsonReadStatus.Malformed),
            ("T04f", "NUL characters",   new string('\0', 512),                       AppsJsonReadStatus.Malformed),
            ("T05a", "an array at the root", "[{\"name\":\"A\"}]",                    AppsJsonReadStatus.WrongStructure),
            ("T05b", "no \"apps\"",      "{\"env\":{}}",                              AppsJsonReadStatus.WrongStructure),
            ("T05c", "\"apps\" is text", "{\"env\":{},\"apps\":\"\"}",                AppsJsonReadStatus.WrongStructure),
            ("T05d", "\"apps\" is null", "{\"env\":{},\"apps\":null}",                AppsJsonReadStatus.WrongStructure),
            ("T06a", "a name twice at the root", "{\"env\":{},\"apps\":[],\"apps\":[{\"name\":\"A\"}]}", AppsJsonReadStatus.Malformed),
            ("T06b", "a name twice in an app",   "{\"env\":{},\"apps\":[{\"name\":\"A\",\"name\":\"B\"}]}", AppsJsonReadStatus.Malformed),
        })
            yield return new(id, $"Not usable, never written: {name}", dir => NeverWritten(dir, Encoding.UTF8.GetBytes(text), status));

        yield return new("T06c", "Not usable, never written: Windows-1252 accents", dir =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes("{\"env\":{},\"apps\":[{\"name\":\"Citt#\"}]}");
            bytes[Array.IndexOf(bytes, (byte)'#')] = 0xE0;
            NeverWritten(dir, bytes, AppsJsonReadStatus.Malformed);
            Check.Equal(AppsJsonProblem.NotUtf8, AppsJsonFile.Inspect(bytes).Problem, "problem");
        });

        yield return new("T06d", "Not usable, never written: UTF-16", dir =>
            NeverWritten(dir, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Original)).ToArray(), AppsJsonReadStatus.Malformed));

        yield return new("T06e", "The two kinds of malformed are told apart", _ =>
        {
            Check.Equal(AppsJsonProblem.DuplicateProperty, Inspect("{\"apps\":[],\"apps\":[]}").Problem, "a name twice");
            Check.Equal(AppsJsonProblem.Syntax, Inspect("{\"apps\":[],}").Problem, "a comma too many");
        });

        yield return new("T07a", "Missing file: said so, and never created", dir =>
        {
            string path = dir.File("apps.json");
            Check.Equal(AppsJsonReadStatus.Missing, AppsJsonFile.Read(path, Quick).Status, "read");
            Check.Equal(AppsJsonReplaceStatus.Missing, AppsJsonFile.Replace(path, New(1), "00", Quick).Status, "replace");
            Check.Equal(AppsJsonReplaceStatus.Missing,
                        AppsJsonFile.Replace(Path.Combine(dir.Path, "nowhere", "apps.json"), New(1), "00", Quick).Status, "no folder");
            OnlyFiles(dir);
        });

        yield return new("T07b", "File gone between the reading and the writing: not created again", dir =>
        {
            string path = Make(dir);
            var read = AppsJsonFile.Read(path);
            File.Delete(path);
            Check.Equal(AppsJsonReplaceStatus.Missing, AppsJsonFile.Replace(path, New(1), read.Hash, Quick).Status, "replace");
            OnlyFiles(dir);
        });

        yield return new("T08", "Held by another program throughout: busy, and as it was", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check.Equal(AppsJsonReadStatus.Busy, AppsJsonFile.Read(path, Quick).Status, "read");
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "replace");
            }
            Untouched(dir, path);
        });

        yield return new("T09a", "Held, then let go in time: read", dir =>
        {
            string path = Make(dir);
            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var letGo = Task.Run(() => { Thread.Sleep(150); held.Dispose(); });
            var read = AppsJsonFile.Read(path, Patient);
            letGo.Wait();
            Check.Equal(AppsJsonReadStatus.Valid, read.Status, "read");
            Check.Same(Bytes(Original), Raw(read.Bytes), "content");
        });

        yield return new("T09b", "Caught half-written by a server that rewrites in place: read once whole", dir =>
        {
            string path = dir.File("apps.json");
            var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            byte[] all = Bytes(Original);
            writer.Write(all, 0, 40); writer.Flush();
            Check.Equal(AppsJsonReadStatus.Malformed, AppsJsonFile.Read(path, Quick).Status, "half of it");
            var finish = Task.Run(() => { Thread.Sleep(150); writer.Write(all, 40, all.Length - 40); writer.Dispose(); });
            var read = AppsJsonFile.Read(path, Patient);
            finish.Wait();
            Check.Equal(AppsJsonReadStatus.Valid, read.Status, "all of it");
            Check.Same(all, Raw(read.Bytes), "content");
        });

        yield return new("T10", "No right to read it: inaccessible, not missing, and as it was", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            var me = WindowsIdentity.GetCurrent().User!;
            var deny = new FileSystemAccessRule(me, FileSystemRights.ReadData, AccessControlType.Deny);
            var info = new FileInfo(path);
            var acl = info.GetAccessControl(); acl.AddAccessRule(deny); info.SetAccessControl(acl);
            try
            {
                Check.Equal(AppsJsonReadStatus.Inaccessible, AppsJsonFile.Read(path, Quick).Status, "read");
                Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "replace");
            }
            finally { acl = info.GetAccessControl(); acl.RemoveAccessRule(deny); info.SetAccessControl(acl); }
            Untouched(dir, path);
        });

        yield return new("T15", "UTF-8 with and without BOM: accents and BOM kept as they were", dir =>
        {
            foreach (bool bom in new[] { false, true })
            {
                string path = dir.File("apps.json");
                File.WriteAllBytes(path, AppsJsonFile.Encode(Original, bom));
                var read = AppsJsonFile.Read(path);
                Check.True(read.IsValid && read.HasEnv && read.HasBom == bom, $"read, BOM {bom}");
                Check.True(read.Text[0] == '{', "the text has no BOM in it");

                var doc = JsonNode.Parse(read.Text)!;
                doc["apps"]!.AsArray().Add(new JsonObject { ["name"] = "Nuovo è qui" });
                var result = AppsJsonFile.Replace(path, AppsJsonFile.Encode(doc.ToJsonString(), read.HasBom), read.Hash);
                Check.Equal(AppsJsonReplaceStatus.Written, result.Status, $"replace ({result.Detail})");

                var again = AppsJsonFile.Read(path);
                Check.Equal(result.Hash, again.Hash, "the hash reported");
                Check.Equal(bom, again.HasBom, "BOM");
                var apps = JsonNode.Parse(again.Text)!["apps"]!.AsArray();
                Check.Equal("Città d'autunno", apps[1]!["name"]!.GetValue<string>(), "old accent");
                Check.Equal("Nuovo è qui", apps[2]!["name"]!.GetValue<string>(), "new accent");
            }
        });

        // ── Replacing ─────────────────────────────────────────────────────────

        yield return new("T17", "Changed by someone else since it was read: conflict, twice over", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            for (int i = 1; i <= 2; i++)
            {
                File.WriteAllBytes(path, New(100 + i));                 // the server's own page saved
                Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, $"try {i}");
                Check.Same(New(100 + i), File.ReadAllBytes(path), "the other program's version");
            }
            OnlyFiles(dir, "apps.json");
        });

        yield return new("T18", "The backup is the version before the last change, each time", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            byte[] before = Bytes(Original);
            for (int i = 1; i <= 3; i++)
            {
                Write(path, New(i));
                Check.Same(New(i), File.ReadAllBytes(path), $"apps.json, change {i}");
                Check.Same(before, File.ReadAllBytes(backup), $"backup, change {i}");
                before = New(i);
            }
            OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
        });

        yield return new("T19", "No backup possible (a folder has its name): nothing is replaced", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            Directory.CreateDirectory(backup);
            Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(1), AppsJsonFile.Read(path).Hash, Quick).Status, "replace");
            Check.Same(Bytes(Original), File.ReadAllBytes(path), "apps.json");
            Check.True(Directory.Exists(backup), "the folder is still there");
            OnlyFiles(dir, "apps.json");
        });

        yield return new("T20", "Temporary files left by a run cut short are cleared", dir =>
        {
            string path = Make(dir);
            foreach (string left in new[] { ".streamtweak.tmp", ".streamtweak.bak.tmp", ".streamtweak.lock" })
                File.WriteAllText(path + left, "left over");
            Write(path, New(1));
            Check.Same(New(1), File.ReadAllBytes(path), "apps.json");
            Check.Same(Bytes(Original), File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "backup");
            OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
        });

        yield return new("T21", "Permissions kept: inherited, explicit, cut off from the folder, brought from another folder", dir =>
        {
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var guests   = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
            foreach (string kind in new[] { "inherited", "explicit", "protected", "moved" })
            {
                string folder = Path.Combine(dir.Path, kind);
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "apps.json");
                if (kind == "moved")
                {
                    // Inherits an entry from a folder it then leaves; Windows keeps that entry on the file.
                    string elsewhere = Path.Combine(dir.Path, "elsewhere");
                    var other = Directory.CreateDirectory(elsewhere);
                    var rule = new FileSystemAccessRule(guests, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
                    var dacl = other.GetAccessControl(); dacl.AddAccessRule(rule); other.SetAccessControl(dacl);
                    File.WriteAllBytes(Path.Combine(elsewhere, "apps.json"), Bytes(Original));
                    File.Move(Path.Combine(elsewhere, "apps.json"), path);
                    Check.True(Rights(path).Contains("BG"), "the moved file carries the other folder's entry");
                }
                else File.WriteAllBytes(path, Bytes(Original));

                var info = new FileInfo(path);
                if (kind is "explicit" or "protected")
                {
                    var acl = info.GetAccessControl();
                    acl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Allow));
                    if (kind == "protected") acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
                    info.SetAccessControl(acl);
                }

                string before = Rights(path);
                Write(path, New(1));
                Check.Equal(before, Rights(path), $"{kind}: apps.json");
                Check.Equal(before, Rights(AppsJsonFile.BackupPathOf(path)), $"{kind}: backup");
            }
        });

        yield return new("T25", "Whose file: the service's folders, everything else, and what nobody writes", dir =>
        {
            string pf = Path.Combine(dir.Path, "Program Files"), data = Path.Combine(dir.Path, "ProgramData");
            var asked = new List<string>();
            var installed = ServerInstallState.Installed;
            AppsJsonOwner Owner(string p) => AppsJsonFile.OwnerOf(p, new[] { pf }, data, q => { asked.Add(q); return installed; });

            foreach (string server in new[] { "Sunshine", "Apollo", "Vibeshine", "vibepollo" })
            {
                Check.Equal(AppsJsonOwner.Service, Owner($@"{pf}\{server}\config\apps.json"), $"{server}, Program Files");
                Check.Equal(0, asked.Count, "questions: in Program Files the folder is enough");
                // In ProgramData the name proves nothing: it takes an installed server, and "cannot tell" is no no.
                string inData = $@"{data}\{server}\config\apps.json";
                foreach (var (state, owner) in new[] { (ServerInstallState.Installed, AppsJsonOwner.Service),
                    (ServerInstallState.Absent, AppsJsonOwner.User), (ServerInstallState.Unknown, AppsJsonOwner.Unknown) })
                {
                    installed = state;
                    Check.Equal(owner, Owner(inData), $"{server}, ProgramData, {state}");
                }
                Check.Equal(3, asked.Count(q => q == inData), "asked about that very file");
                asked.Clear();
            }
            // A folder called otherwise is never the service's; but it is not the user's either while nobody knows.
            string custom = $@"{data}\SomethingElse\config\apps.json";
            foreach (var (state, owner) in new[] { (ServerInstallState.Installed, AppsJsonOwner.User),
                (ServerInstallState.Absent, AppsJsonOwner.User), (ServerInstallState.Unknown, AppsJsonOwner.Unknown) })
            {
                installed = state;
                asked.Clear();
                Check.Equal(owner, Owner(custom), $"ProgramData, not a known server's name, {state}");
                Check.Equal(custom, string.Join("|", asked), "asked once, about that very file");
            }
            installed = ServerInstallState.Installed;
            asked.Clear();
            Check.Equal(AppsJsonOwner.User, Owner(@"D:\Sunshine\config\apps.json"), "another drive");
            Check.Equal(AppsJsonOwner.User, Owner($@"{dir.Path}\AppData\Sunshine\config\apps.json"), "a user's folder");
            Check.Equal(AppsJsonOwner.User, Owner($@"{pf}X\Sunshine\config\apps.json"), "a look-alike of Program Files");
            Check.Equal(AppsJsonOwner.User, Owner($@"{pf}\SomethingElse\config\apps.json"), "not a known server");
            Check.Equal(AppsJsonOwner.User, Owner($@"{pf}\Sunshine\..\Other\apps.json"), "a server's folder left with ..");
            Check.Equal(AppsJsonOwner.Refused, Owner($@"{pf}\Sunshine\config\sunshine.conf"), "another file");
            Check.Equal(AppsJsonOwner.Refused, Owner($@"{pf}\Sunshine\config\notapps.json"), "a name that only ends the same");
            Check.Equal(AppsJsonOwner.Refused, Owner($@"{pf}\Sunshine\config\apps.json:stream"), "a stream of the file");
            Check.Equal(AppsJsonOwner.Refused, Owner(@"Sunshine\config\apps.json"), "a relative path");
            Check.Equal(AppsJsonOwner.Refused, Owner(""), "nothing");

            // A folder that is a link (a junction: no special right needed to make one).
            string real = Path.Combine(dir.Path, "elsewhere", "config");
            Directory.CreateDirectory(real);
            string[] links = { Path.Combine(pf, "Sunshine"), Path.Combine(data, "Sunshine") };
            try
            {
                foreach (string link in links)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(link)!);
                    Junction(link, Path.GetDirectoryName(real)!);
                }
                Check.Equal(AppsJsonOwner.Refused, Owner($@"{data}\Sunshine\config\apps.json"), "a link below ProgramData");
                Check.Equal(AppsJsonOwner.Service, Owner($@"{pf}\Sunshine\config\apps.json"), "a link below Program Files");
            }
            // The links themselves, not what they lead to: a recursive delete stops at a junction.
            finally { foreach (string link in links) if (Directory.Exists(link)) Directory.Delete(link); }
        });

        // ── Replacements at the same time ─────────────────────

        yield return new("T27a", "Two replacements at once from the same version: one written, one conflict", dir =>
        {
            for (int round = 0; round < 40; round++)
            {
                string folder = Path.Combine(dir.Path, round.ToString());
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "apps.json");
                File.WriteAllBytes(path, Bytes(Original));
                string hash = AppsJsonFile.Read(path).Hash;

                using var start = new Barrier(2);
                var results = new AppsJsonReplaceResult[2];
                Parallel.Invoke(Enumerable.Range(0, 2).Select(i => (Action)(() =>
                {
                    start.SignalAndWait();
                    results[i] = AppsJsonFile.Replace(path, New(i), hash, Patient);
                })).ToArray());

                int won = Array.FindIndex(results, r => r.Status == AppsJsonReplaceStatus.Written);
                Check.True(won >= 0, $"round {round}: one was written ({results[0]}, {results[1]})");
                Check.Equal(AppsJsonReplaceStatus.Conflict, results[1 - won].Status, $"round {round}: the other");
                Check.Same(New(won), File.ReadAllBytes(path), "apps.json is the winner's, whole");
                Check.Same(Bytes(Original), File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "backup");
                Check.Equal(2, Directory.GetFiles(folder).Length, "files left");
            }
        });

        yield return new("T27b", "Four processes adding entries at once: none is lost", dir =>
        {
            const int processes = 4, each = 15;
            string path = Make(dir);
            var workers = Enumerable.Range(0, processes).Select(i => StartWorker("add", path, $"p{i}", each)).ToList();
            foreach (var w in workers)
            {
                if (!w.WaitForExit(60_000)) { w.Kill(); throw new CheckFailed("a worker did not finish"); }
                Check.Equal(0, w.ExitCode, "worker's exit code");
            }
            var names = JsonNode.Parse(AppsJsonFile.Read(path).Text)!["apps"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList();
            Check.Equal(2 + processes * each, names.Count, "entries");
            for (int i = 0; i < processes; i++)
                for (int n = 0; n < each; n++) Check.True(names.Contains($"p{i}-{n}"), $"p{i}-{n} is there");
            Check.True(AppsJsonFile.Inspect(File.ReadAllBytes(AppsJsonFile.BackupPathOf(path))).IsValid, "the backup is valid");
            OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
        });

        yield return new("T27c", "A replacement still running: its temporary file is not touched", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash, temp = path + ".streamtweak.tmp";
            using (new FileStream(path + ".streamtweak.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                File.WriteAllText(temp, "another one's work");
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "while it runs");
                Check.Equal("another one's work", File.ReadAllText(temp), "its temporary file");
            }
            Check.Same(Bytes(Original), File.ReadAllBytes(path), "apps.json");
            Write(path, New(1));
            OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
        });

        yield return new("T28", "Changed while we waited for it to be let go: conflict, not overwritten", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            // Open as a server's writer has it: readable by us, but not to be renamed over.
            var server = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var pause = new Pause(() => { server.SetLength(0); server.Write(New(200)); server.Dispose(); });

            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, New(1), hash, pause.Timing).Status, "result");
            Check.Equal(1, pause.Count, "pauses: the rename was refused once, then the change was seen");
            Check.Same(New(200), File.ReadAllBytes(path), "the server's version");
            OnlyFiles(dir, "apps.json");
        });

        yield return new("T28b", "Held but not changed: written once it is let go", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var pause = new Pause(server.Dispose);
            Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(1), hash, pause.Timing).Status, "result");
            Check.Equal(1, pause.Count, "pauses");
            Check.Same(New(1), File.ReadAllBytes(path), "apps.json");
            Check.Same(Bytes(Original), File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "backup");
        });

        yield return new("T28c", "Held open for reading throughout: busy, and as it was", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "result");
            Untouched(dir, path);
        });

        yield return new("T29", "The backup cannot be renewed: apps.json and the previous backup both stay", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            Write(path, New(1));                                        // the backup is now Original
            string hash = AppsJsonFile.Read(path).Hash;

            using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(2), hash, Quick).Status, "backup held");
            File.SetAttributes(backup, FileAttributes.ReadOnly);
            try { Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(2), hash, Quick).Status, "backup read-only"); }
            finally { File.SetAttributes(backup, FileAttributes.Normal); }

            Check.Same(New(1), File.ReadAllBytes(path), "apps.json");
            Check.Same(Bytes(Original), File.ReadAllBytes(backup), "the previous backup");
            OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
        });

        yield return new("T30", "The same content again: nothing is written, the backup included", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            Write(path, New(1));
            var then = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, then); File.SetLastWriteTimeUtc(backup, then);
            var result = AppsJsonFile.Replace(path, New(1), AppsJsonFile.HashOf(New(1)));
            Check.Equal(AppsJsonReplaceStatus.Unchanged, result.Status, "result");
            Check.Equal(then, File.GetLastWriteTimeUtc(path), "apps.json's time");
            Check.Equal(then, File.GetLastWriteTimeUtc(backup), "the backup's time");
            Check.Same(Bytes(Original), File.ReadAllBytes(backup), "the backup");
        });

        // ── What the implementation adds ──────────────────────────────────────

        yield return new("T31", "New content that is not usable is refused before anything is touched", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            foreach (string bad in new[] { "", "{", "[]", "{\"env\":{}}" })
                Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, Bytes(bad), hash, Quick).Status, $"<{bad}>");
            Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, new byte[AppsJsonFile.MaxBytes + 1], hash, Quick).Status, "too large");
            Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(dir.File("other.json"), New(1), hash, Quick).Status, "another file");
            Untouched(dir, path);
        });

        yield return new("T32", "A read-only apps.json is left alone, attribute included", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try { Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "result"); }
            finally { Check.True(new FileInfo(path).IsReadOnly, "still read-only"); File.SetAttributes(path, FileAttributes.Normal); }
            Untouched(dir, path);
        });

        yield return new("T33", "An apps.json that is a link is refused, not turned into a file", dir =>
        {
            string target = dir.File("target.json"), path = dir.File("apps.json");
            File.WriteAllBytes(target, Bytes(Original));
            try { File.CreateSymbolicLink(path, target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new Skipped("making a file link needs administrator rights or Developer Mode here"); }
            Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, New(1), AppsJsonFile.Read(path).Hash, Quick).Status, "result");
            Check.True(new FileInfo(path).LinkTarget != null, "still a link");
            Check.Same(Bytes(Original), File.ReadAllBytes(target), "its target");
        });

        yield return new("T34", "The process killed while it works: exactly one of its versions, and the next run works", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            // Every version there can be, by its exact bytes: a valid mixture of two is in none of them.
            var known = Enumerable.Range(0, FlipVersions).Concat(Enumerable.Range(1000, 25)).ToDictionary(n => AppsJsonFile.HashOf(New(n)));
            known[AppsJsonFile.HashOf(Bytes(Original))] = -1;
            int Version(string file, string what)
            {
                string hash = AppsJsonFile.HashOf(File.ReadAllBytes(file));
                Check.True(known.ContainsKey(hash), $"{what} is, byte for byte, one of the versions written");
                return known[hash];
            }

            var random = new Random(20261223);
            int leftTemporary = 0, betweenRenames = 0;
            for (int round = 0; round < 25; round++)
            {
                int start = Version(path, "apps.json before"), startBackup = File.Exists(backup) ? Version(backup, "backup before") : -2;
                int Before(int v) => v == 0 ? start : v == start ? startBackup : v - 1;

                using (var w = StartWorker("flip", path, $"r{round}", int.MaxValue))
                {
                    // Said after its first replacement, so what is killed is a process at work.
                    Check.Equal("working", ReadLine(w), $"round {round}: the worker");
                    Thread.Sleep(random.Next(0, 60));
                    Check.True(!w.HasExited, $"round {round}: it was still at work");
                    w.Kill(); w.WaitForExit();
                }

                bool temp = File.Exists(path + ".streamtweak.tmp"), next = File.Exists(path + ".streamtweak.bak.tmp");
                if (temp || next) leftTemporary++;
                int now = Version(path, $"round {round}: apps.json");
                Check.True(now is >= 0 and < FlipVersions, $"round {round}: it is one the worker wrote");
                int saved = Version(backup, $"round {round}: the backup");
                if (saved != Before(now))
                {
                    // Killed after apps.json was replaced and before the backup followed: the version in
                    // between is not lost, it is whole in the file about to become the backup.
                    betweenRenames++;
                    Check.True(!temp && next, $"round {round}: backup {saved} for version {now}, and nothing pending");
                    Check.Equal(Before(now), Version(path + ".streamtweak.bak.tmp", "the pending backup"), $"round {round}: pending");
                    Check.Equal(Before(Before(now)), saved, $"round {round}: the backup is one step behind, no more");
                }

                Write(path, New(1000 + round));
                Check.Equal(now, Version(backup, "backup after"), $"round {round}: the next run's backup");
                OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
            }
            Check.True(leftTemporary > 0, "at least one kill fell in the middle of a replacement");
            Console.WriteLine($"         of 25 kills, {leftTemporary} in the middle of a replacement, {betweenRenames} between the two renames");
        });

        yield return new("T35", "Reading never stops a server from saving", dir =>
        {
            const int saves = 300, wanted = 50;
            string path = Make(dir);
            using var stop = new CancellationTokenSource();
            using var started = new ManualResetEventSlim();
            int reading = 0, reads = 0;
            var odd = new System.Collections.Concurrent.ConcurrentBag<string>();
            var reader = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Volatile.Write(ref reading, 1);
                    var read = AppsJsonFile.Read(path, new(1, 0, 0));
                    Volatile.Write(ref reading, 0);
                    // Caught half-way through a save it may be empty or cut short, never anything else.
                    if (read.Status is not (AppsJsonReadStatus.Valid or AppsJsonReadStatus.Empty or AppsJsonReadStatus.Malformed))
                        odd.Add($"{read.Status}: {read.Detail}");
                    Interlocked.Increment(ref reads);
                    started.Set();
                }
            }, TaskCreationOptions.LongRunning);

            int met = 0, done = 0;
            try
            {
                Check.True(started.Wait(10_000), "the reader started");
                var limit = Stopwatch.StartNew();
                // As Sunshine and Apollo save: opened in place, for writing, sharing reads and writes.
                int first = Volatile.Read(ref reads);
                for (; done < saves || met < wanted || Volatile.Read(ref reads) - first < wanted; done++)
                {
                    Check.True(limit.ElapsedMilliseconds < 20_000,
                               $"reader and writer met: {met} saves and {Volatile.Read(ref reads) - first} reads, {wanted} of each wanted");
                    int before = Volatile.Read(ref reads);
                    bool under = Volatile.Read(ref reading) == 1;
                    using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) fs.Write(New(done));
                    // A read was under way when the file was opened, or came to its end during the save.
                    if (under || Volatile.Read(ref reads) != before) met++;
                }
            }
            finally { stop.Cancel(); Check.True(reader.Wait(10_000), "the reader stopped"); }
            Check.True(odd.IsEmpty, $"what the reader saw: {string.Join("; ", odd.Take(3))}");
            Check.Same(New(done - 1), File.ReadAllBytes(path), "the last save is there, whole");
            Console.WriteLine($"         {done} saves, {reads} reads, {met} saves with a read under way");
        });

        // ── R1: what becomes of the previous backup ───────────────────────────
        // Each starts with apps.json = B, backup = A, and asks for C.

        yield return new("T36a", "B with backup A, file in use throughout: still B with backup A", dir =>
        {
            string path = WithBackup(dir);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, C, HashB, Quick).Status, "result");
            Holding(dir, path, B, A);
        });

        yield return new("T36b", "B with backup A, changed by the server at the last moment: its version with backup A", dir =>
        {
            string path = WithBackup(dir);
            var server = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var pause = new Pause(() => { server.SetLength(0); server.Write(New(200)); server.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashB, pause.Timing).Status, "result");
            Holding(dir, path, New(200), A);
        });

        yield return new("T36c", "B with backup A, the rename refused for good: still B with backup A", dir =>
        {
            string path = WithBackup(dir);
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var pause = new Pause(() => { File.SetAttributes(path, FileAttributes.ReadOnly); server.Dispose(); });
            try { Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashB, pause.Timing).Status, "result"); }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
            Holding(dir, path, B, A);
        });

        yield return new("T36d", "B with backup A, all well: C with backup B", dir =>
        {
            string path = WithBackup(dir);
            var result = AppsJsonFile.Replace(path, C, HashB);
            Check.Equal(AppsJsonReplaceStatus.Written, result.Status, $"result ({result.Detail})");
            Holding(dir, path, C, B);
        });

        yield return new("T36e", "Cut short after apps.json was replaced: the next run finishes the backup", dir =>
        {
            string path = WithBackup(dir);
            File.WriteAllBytes(path, C);
            File.WriteAllBytes(path + ".streamtweak.bak.tmp", B);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, AppsJsonFile.HashOf(C), Quick).Status, "result");
            Holding(dir, path, C, B);
        });

        yield return new("T36f", "Cut short before apps.json was replaced: the next run keeps backup A", dir =>
        {
            string path = WithBackup(dir);
            File.WriteAllBytes(path + ".streamtweak.tmp", C);
            File.WriteAllBytes(path + ".streamtweak.bak.tmp", B);
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, "00", Quick).Status, "result");
            Holding(dir, path, B, A);
        });

        yield return new("T36g", "A pending backup that cannot be put in place stops the next run and is not lost", dir =>
        {
            string path = WithBackup(dir), pending = path + ".streamtweak.bak.tmp";
            File.WriteAllBytes(path, C);
            File.WriteAllBytes(pending, B);
            using (new FileStream(AppsJsonFile.BackupPathOf(path), FileMode.Open, FileAccess.Read, FileShare.Read))
                Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(3), AppsJsonFile.HashOf(C), Quick).Status, "while the backup is held");
            Check.Same(C, File.ReadAllBytes(path), "apps.json");
            Check.Same(B, File.ReadAllBytes(pending), "the pending backup");
            Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(3), AppsJsonFile.HashOf(C), Quick).Status, "once it is let go");
            Holding(dir, path, New(3), C);
        });

        yield return new("T36h", "The backup is held just after apps.json was replaced: written, and B is kept for the next run", dir =>
        {
            string path = WithBackup(dir), backup = AppsJsonFile.BackupPathOf(path);
            var server = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            FileStream? viewer = null;
            var pause = new Pause(() => { viewer = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read); server.Dispose(); });
            try
            {
                var result = AppsJsonFile.Replace(path, C, HashB, pause.Timing);
                Check.Equal(AppsJsonReplaceStatus.Written, result.Status, "result");
                Check.True(result.Detail.Contains("backup"), "it says the backup is behind");
                Check.Same(C, File.ReadAllBytes(path), "apps.json");
                Check.Same(B, File.ReadAllBytes(path + ".streamtweak.bak.tmp"), "the pending backup");
            }
            finally { viewer?.Dispose(); }
            Check.Same(A, File.ReadAllBytes(backup), "the backup");
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, AppsJsonFile.HashOf(C), Quick).Status, "the next run");
            Holding(dir, path, C, B);
        });

        yield return new("T36i", "A pending backup that is no good, or is what apps.json holds, never replaces backup A", dir =>
        {
            string path = WithBackup(dir);
            foreach (byte[] left in new[] { Bytes("{\"apps\":["), Array.Empty<byte>(), B })
            {
                File.WriteAllBytes(path + ".streamtweak.bak.tmp", left);
                Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, B, HashB, Quick).Status, "result");
                Holding(dir, path, B, A);
            }
        });

        // ── R2: one content from the check to the result ──────────────────────

        yield return new("T37a", "The caller changes its array while we wait: what was checked is what is written", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            byte[] mine = New(1), asked = New(1);
            var other = new FileStream(path + ".streamtweak.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            // Runs inside Replace, at its first pause: it has taken the content and waits for the lock.
            var pause = new Pause(() => { mine[Array.IndexOf(mine, (byte)'1')] = (byte)'9'; other.Dispose(); });

            var result = AppsJsonFile.Replace(path, mine, hash, pause.Timing);
            Check.True(pause.Count >= 1 && !mine.AsSpan().SequenceEqual(asked), "the array was changed meanwhile");
            Check.Equal(AppsJsonReplaceStatus.Written, result.Status, $"result ({result.Detail})");
            Check.Same(asked, File.ReadAllBytes(path), "apps.json");
            Check.Equal(AppsJsonFile.HashOf(File.ReadAllBytes(path)), result.Hash, "the hash returned");
        });

        yield return new("T37b", "A snapshot does not follow the array it was made from", _ =>
        {
            byte[] mine = New(1);
            var snapshot = AppsJsonFile.Inspect(mine);
            Array.Clear(mine);
            Check.Same(New(1), Raw(snapshot.Bytes), "bytes");
            Check.Equal(snapshot.Hash, AppsJsonFile.HashOf(Raw(snapshot.Bytes)), "hash");
        });

        // ── R3: the backup's permissions ──────────────────────────────────────

        yield return new("T38", "A backup with the same bytes and other permissions gets those of apps.json", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            File.WriteAllBytes(backup, Bytes(Original));
            var info = new FileInfo(path);
            var acl = info.GetAccessControl();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            info.SetAccessControl(acl);
            string wanted = Rights(path);
            Check.True(wanted != Rights(backup), "they differ to begin with");

            Write(path, New(1));
            Check.Equal(wanted, Rights(path), "apps.json");
            Check.Equal(wanted, Rights(backup), "backup");
            Check.Same(Bytes(Original), File.ReadAllBytes(backup), "the backup's content");
        });

        // ── R4: nothing is read without a limit ───────────────────────────────

        yield return new("T39a", "An enormous file where the backup goes is not read", dir =>
        {
            string path = Make(dir), backup = AppsJsonFile.BackupPathOf(path);
            using (var fs = File.Create(backup)) fs.SetLength(Huge);
            string hash = AppsJsonFile.Read(path).Hash;
            long used = Allocated(() => Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(1), hash, Quick).Status, "result"));
            Check.True(used < 2 * 1024 * 1024, $"memory used: {used / 1024} KB");
            Holding(dir, path, New(1), Bytes(Original));
        });

        yield return new("T39b", "An enormous pending backup is discarded without being read", dir =>
        {
            string path = WithBackup(dir);
            using (var fs = File.Create(path + ".streamtweak.bak.tmp")) fs.SetLength(Huge);
            long used = Allocated(() => Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, C, HashB, Quick).Status, "result"));
            Check.True(used < 2 * 1024 * 1024, $"memory used: {used / 1024} KB");
            Holding(dir, path, C, B);
        });

        yield return new("T39c", "Exactly at the limit is accepted, one byte more is not", dir =>
        {
            string path = dir.File("apps.json");
            byte[] most = Sized(AppsJsonFile.MaxBytes), over = Sized(AppsJsonFile.MaxBytes + 1);

            File.WriteAllBytes(path, over);
            var read = AppsJsonFile.Read(path, Quick);
            Check.Equal(AppsJsonReadStatus.WrongStructure, read.Status, "read, one byte over");
            Check.Equal(AppsJsonProblem.TooLarge, read.Problem, "problem");
            Check.Equal(AppsJsonProblem.TooLarge, AppsJsonFile.Inspect(over).Problem, "inspect, one byte over");

            File.WriteAllBytes(path, most);
            read = AppsJsonFile.Read(path, Quick);
            Check.Equal(AppsJsonReadStatus.Valid, read.Status, "read, at the limit");
            Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, over, read.Hash, Quick).Status, "replace, one byte over");
            Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(1), read.Hash, Quick).Status, "replace what is at the limit");
            Holding(dir, path, New(1), most);
            Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, most, AppsJsonFile.HashOf(New(1)), Quick).Status, "replace, at the limit");
            Holding(dir, path, most, New(1));
        });

        yield return new("T39d", "Content far over the limit is refused before it is copied", dir =>
        {
            string path = Make(dir);
            byte[] huge = new byte[Huge];
            long used = Allocated(() =>
            {
                Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, huge, "00", Quick).Status, "replace");
                Check.Equal(AppsJsonProblem.TooLarge, AppsJsonFile.Inspect(huge).Problem, "inspect");
            });
            Check.True(used < 1024 * 1024, $"memory used: {used / 1024} KB");
            Untouched(dir, path);
        });

        yield return new("T39e", "Reading back compares every byte, and no more than it must", dir =>
        {
            string file = dir.File("check");
            byte[] expected = New(1);
            void Is(bool same, byte[] found, string what)
            {
                File.WriteAllBytes(file, found);
                Check.Equal(same, AppsJsonFile.Holds(file, expected), what);
            }
            Is(true,  expected, "the same");
            Is(false, expected[..^1], "one byte short");
            Is(false, expected.Append((byte)' ').ToArray(), "one byte more");
            Is(false, Array.Empty<byte>(), "nothing");
            byte[] other = New(1); other[^1] ^= 1;
            Is(false, other, "another last byte");
            using (var fs = File.Create(file)) { fs.Write(expected); fs.SetLength(Huge); }
            long used = Allocated(() => Check.True(!AppsJsonFile.Holds(file, expected), "the same, then millions more"));
            Check.True(used < 1024 * 1024, $"memory used: {used / 1024} KB");
        });

        yield return new("T39f", "A file that grows or shrinks while it is read: within the limit, or not at all", _ =>
        {
            byte[] real = New(1);
            foreach (int claimed in new[] { 0, 10, real.Length, real.Length + 500 })
            {
                var read = AppsJsonFile.ReadUpTo(new Misleading(real, claimed), AppsJsonFile.MaxBytes);
                Check.Same(real, Raw(read!.Value), $"claimed {claimed}, holds {real.Length}");
            }
            var endless = new Misleading(null, 10);
            Check.True(AppsJsonFile.ReadUpTo(endless, 100_000) == null, "a file that never ends");
            Check.Equal(100_001L, endless.Given, "bytes taken from it");
            var large = new Misleading(null, 100_001);
            Check.True(AppsJsonFile.ReadUpTo(large, 100_000) == null, "one that says it is too large");
            Check.Equal(0L, large.Given, "bytes taken from it");
        });

        // ── A refusal that will not pass, and one that will ───────────────────

        yield return new("T40", "A folder where no file can be made: said at once, not after the whole wait", dir =>
        {
            string path = Make(dir);
            string hash = AppsJsonFile.Read(path).Hash;
            var folder = new DirectoryInfo(dir.Path);
            var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
            var acl = folder.GetAccessControl(); acl.AddAccessRule(deny); folder.SetAccessControl(acl);
            int pauses = 0;
            try
            {
                var timing = new AppsJsonTiming(3, 1, LockWaitMs: 1000) { Wait = _ => { pauses++; Thread.Sleep(1); } };
                Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(1), hash, timing).Status, "result");
            }
            finally { acl = folder.GetAccessControl(); acl.RemoveAccessRule(deny); folder.SetAccessControl(acl); }
            Check.True(pauses <= 5, $"pauses: {pauses}");
            Untouched(dir, path);
        });

        yield return new("T41", "A lock file that is still being deleted is waited for", dir =>
        {
            string path = Make(dir), file = path + ".streamtweak.lock";
            string hash = AppsJsonFile.Read(path).Hash;
            // Deleted on close, while something else (an antivirus, say) still has it open.
            var other = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose).Dispose();
            int pauses = 0;
            var timing = new AppsJsonTiming(3, 1, LockWaitMs: 5000) { Wait = _ => { if (++pauses == 10) other.Dispose(); } };
            try { Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(1), hash, timing).Status, "result"); }
            finally { other.Dispose(); }
            Console.WriteLine($"         {pauses} pauses before the lock was free");
            Holding(dir, path, New(1), Bytes(Original));
        });

        // ── R1-bis: what a cut-short run left, when apps.json cannot be judged ─
        // Only a document that was read and is valid says whether the pending backup is a version before it.

        yield return new("T42", "Pending backup = apps.json, held throughout: busy, and backup A is not given up", dir =>
        {
            string path = WithBackup(dir);
            File.WriteAllBytes(path + Pending, B);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, C, HashB, Quick).Status, "result");
            Kept(path, B, A, B);
            // Now it can be read, and the pending copy proves to be no earlier version.
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, B, HashB, Quick).Status, "the next run");
            Holding(dir, path, B, A);
        });

        yield return new("T43", "Pending backup = apps.json, let go while we insist: backup A stays", dir =>
        {
            string path = WithBackup(dir);
            File.WriteAllBytes(path + Pending, B);
            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(held.Dispose);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, B, HashB, pause.Timing).Status, "result");
            Check.Equal(1, pause.Count, "pauses");
            Holding(dir, path, B, A);
        });

        yield return new("T44", "Pending backup = the version before, held for a moment or throughout: finished once it can be read", dir =>
        {
            string path = WithBackup(dir);
            string hashC = AppsJsonFile.HashOf(C);
            File.WriteAllBytes(path, C);
            File.WriteAllBytes(path + Pending, B);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check.Equal(AppsJsonReplaceStatus.Busy, AppsJsonFile.Replace(path, New(3), hashC, Quick).Status, "throughout");
            Kept(path, C, A, B);

            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(held.Dispose);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, hashC, pause.Timing).Status, "for a moment");
            Check.Equal(1, pause.Count, "pauses");
            Holding(dir, path, C, B);
        });

        foreach (var (id, name, found, expected) in new (string, string, byte[]?, AppsJsonReplaceStatus)[]
        {
            ("T45a", "missing",               null,                              AppsJsonReplaceStatus.Missing),
            ("T45b", "empty",                 Array.Empty<byte>(),               AppsJsonReplaceStatus.Conflict),
            ("T45c", "malformed",             Bytes("{\"env\":{},\"apps\":["), AppsJsonReplaceStatus.Conflict),
            ("T45d", "of another structure",  Bytes("{\"env\":{}}"),           AppsJsonReplaceStatus.Conflict),
            ("T45e", "too large",             Sized(AppsJsonFile.MaxBytes + 1),  AppsJsonReplaceStatus.Conflict),
        })
            yield return new(id, $"apps.json is {name}: every copy stays until there is a valid one again", dir =>
            {
                string path = WithBackup(dir);
                File.WriteAllBytes(path + Pending, B);
                if (found == null) File.Delete(path); else File.WriteAllBytes(path, found);

                Check.Equal(expected, AppsJsonFile.Replace(path, New(3), AppsJsonFile.HashOf(C), Quick).Status, "result");
                if (found is { Length: <= AppsJsonFile.MaxBytes })
                    Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, New(3), AppsJsonFile.HashOf(found), Quick).Status, "asked for that very version");
                Kept(path, found, A, B);

                File.WriteAllBytes(path, C);                             // put right, by the server or the user
                Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, AppsJsonFile.HashOf(C), Quick).Status, "the next run");
                Holding(dir, path, C, B);
            });

        yield return new("T46", "apps.json may not be read: every copy stays, and the next run finishes", dir =>
        {
            string path = WithBackup(dir);
            File.WriteAllBytes(path, C);
            File.WriteAllBytes(path + Pending, B);
            var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
            var info = new FileInfo(path);
            var acl = info.GetAccessControl(); acl.AddAccessRule(deny); info.SetAccessControl(acl);
            try { Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, New(3), AppsJsonFile.HashOf(C), Quick).Status, "result"); }
            finally { acl = info.GetAccessControl(); acl.RemoveAccessRule(deny); info.SetAccessControl(acl); }
            Kept(path, C, A, B);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, AppsJsonFile.HashOf(C), Quick).Status, "the next run");
            Holding(dir, path, C, B);
        });

        yield return new("T47", "Cut short before the replacement, and apps.json damaged since: the copy of it is not thrown away", dir =>
        {
            string path = WithBackup(dir), temp = path + ".streamtweak.tmp";
            byte[] damaged = Bytes("{\"apps\":[");
            File.WriteAllBytes(temp, C);
            File.WriteAllBytes(path + Pending, B);                       // the only whole copy of B there is
            File.WriteAllBytes(path, damaged);
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashB, Quick).Status, "result");
            Kept(path, damaged, A, B);
            Check.Same(C, File.ReadAllBytes(temp), "the version that was not installed");

            File.WriteAllBytes(path, B);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, B, HashB, Quick).Status, "the next run");
            Holding(dir, path, B, A);
        });

        // ── R6: what was read before a wait is not what is there after it ─────
        // A program that does not know our lock changes apps.json while the recovery waits for a copy to be
        // let go. Unless said otherwise: apps.json = C, backup = A, pending = B, and C asked again on C.

        foreach (var (id, name, now, expected) in new (string, string, byte[]?, AppsJsonReplaceStatus)[]
        {
            ("T48a", "put back to the pending version", B,                       AppsJsonReplaceStatus.Conflict),
            ("T48b", "changed to another version",      New(20),                 AppsJsonReplaceStatus.Conflict),
            ("T48c", "damaged for good",                Bytes("{\"apps\":["), AppsJsonReplaceStatus.Conflict),
            ("T48d", "deleted",                         null,                    AppsJsonReplaceStatus.Missing),
        })
            yield return new(id, $"Pending backup held, apps.json {name} meanwhile: never \"unchanged\"", dir =>
            {
                string path = CutShort(dir);
                using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var pause = new Pause(() => { if (now == null) File.Delete(path); else File.WriteAllBytes(path, now); held.Dispose(); });
                Check.Equal(expected, AppsJsonFile.Replace(path, C, HashC, pause.Timing).Status, "result");
                if (id == "T48a") Holding(dir, path, B, A);          // B is no version before B
                else if (id == "T48b") Holding(dir, path, now!, B);  // B is one before this, as before C
                else Kept(path, now, A, B);                          // nothing to compare the copies with
            });

        yield return new("T49", "The backup held, apps.json put back to the pending version meanwhile: backup A stays", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(AppsJsonFile.BackupPathOf(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            var pause = new Pause(() => { File.WriteAllBytes(path, B); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashC, pause.Timing).Status, "result");
            Holding(dir, path, B, A);
        });

        yield return new("T50", "The pending backup readable but not to be renamed, apps.json put back meanwhile: backup A stays", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.Read, FileShare.Read);
            var pause = new Pause(() => { File.WriteAllBytes(path, B); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashC, pause.Timing).Status, "result");
            Holding(dir, path, B, A);
        });

        yield return new("T51a", "Pending backup = apps.json, which is damaged while we wait: the only whole copy stays", dir =>
        {
            string path = WithBackup(dir);
            byte[] damaged = Bytes("{\"apps\":[");
            File.WriteAllBytes(path + Pending, B);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(() => { File.WriteAllBytes(path, damaged); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, B, HashB, pause.Timing).Status, "result");
            Kept(path, damaged, A, B);
        });

        yield return new("T51b", "New content, and apps.json changed while the recovery waits: conflict, not overwritten", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(() => { File.WriteAllBytes(path, New(20)); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, New(3), HashC, pause.Timing).Status, "result");
            Holding(dir, path, New(20), B);
        });

        yield return new("T51c", "Pending backup held for a moment and nothing else happens: finished, and the next version goes in", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(held.Dispose);
            var result = AppsJsonFile.Replace(path, C, HashC, pause.Timing);
            Check.Equal(AppsJsonReplaceStatus.Unchanged, result.Status, "result");
            Check.Equal(HashC, result.Hash, "hash");
            Check.Equal(1, pause.Count, "pauses");
            Holding(dir, path, C, B);
            Check.Equal(AppsJsonReplaceStatus.Written, AppsJsonFile.Replace(path, New(3), HashC, Quick).Status, "the next version");
            Holding(dir, path, New(3), C);
        });

        yield return new("T51d", "apps.json put back during the second wait: seen as well", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(() => { }, () => { File.WriteAllBytes(path, B); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashC, pause.Timing).Status, "result");
            Check.Equal(2, pause.Count, "pauses");
            Holding(dir, path, B, A);
        });

        yield return new("T51e", "apps.json caught empty after a wait, whole again a moment later: insisted upon, then finished", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause(() => { File.WriteAllBytes(path, []); held.Dispose(); }, () => File.WriteAllBytes(path, C));
            Check.Equal(AppsJsonReplaceStatus.Unchanged, AppsJsonFile.Replace(path, C, HashC, pause.Timing).Status, "result");
            Check.Equal(2, pause.Count, "pauses: one for the backup, one for apps.json");
            Holding(dir, path, C, B);
        });

        yield return new("T51f", "Cut short before the replacement, a copy that cannot be deleted yet, apps.json damaged meanwhile: all stay", dir =>
        {
            string path = WithBackup(dir), temp = path + ".streamtweak.tmp";
            byte[] damaged = Bytes("{\"apps\":[");
            File.WriteAllBytes(temp, C);
            File.WriteAllBytes(path + Pending, B);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.Read, FileShare.Read);
            var pause = new Pause(() => { File.WriteAllBytes(path, damaged); held.Dispose(); });
            Check.Equal(AppsJsonReplaceStatus.Conflict, AppsJsonFile.Replace(path, C, HashB, pause.Timing).Status, "result");
            Kept(path, damaged, A, B);
            Check.Same(C, File.ReadAllBytes(temp), "the version that was not installed");
        });

        yield return new("T51g", "Pending backup held throughout: the waits are counted, at worst too, and nothing is lost", dir =>
        {
            string path = CutShort(dir);
            using var held = new FileStream(path + Pending, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var pause = new Pause();
            Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashC, pause.Timing with { Attempts = 3 }).Status, "result");
            Check.Equal(2, pause.Count, "pauses");

            // The worst there is: after each of them apps.json is caught empty twice.
            Action empty = () => File.WriteAllBytes(path, []), whole = () => File.WriteAllBytes(path, C), nothing = () => { };
            pause = new Pause(empty, nothing, whole, empty, nothing, whole);
            Check.Equal(AppsJsonReplaceStatus.Failed, AppsJsonFile.Replace(path, C, HashC, pause.Timing with { Attempts = 3 }).Status, "result, at worst");
            Check.Equal(6, pause.Count, "pauses, at worst");
            held.Dispose();
            Kept(path, C, A, B);
        });
    }

    // ── Pieces ────────────────────────────────────────────────────────────────

    internal static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A whole, valid document that is recognisably number <paramref name="n"/>.</summary>
    internal static byte[] New(int n) =>
        Bytes($"{{\"env\":{{}},\"apps\":[{{\"name\":\"Version {n}\"}},{{\"name\":\"{new string((char)('a' + n % 26), 4000)}\"}}]}}");

    private const long Huge = 64L * 1024 * 1024;
    private const int FlipVersions = 500;

    internal static readonly byte[] A = New(10), B = New(11), C = New(12);
    internal static readonly string HashB = AppsJsonFile.HashOf(B), HashC = AppsJsonFile.HashOf(C);

    /// <summary>apps.json = B and its backup = A, as a real replacement leaves them.</summary>
    internal static string WithBackup(TestDir dir)
    {
        string path = dir.File("apps.json");
        File.WriteAllBytes(path, A);
        Write(path, B);
        return path;
    }

    /// <summary>What a run leaves when it is cut short after it replaced B with C: the backup still A, B pending.</summary>
    internal static string CutShort(TestDir dir)
    {
        string path = WithBackup(dir);
        File.WriteAllBytes(path, C);
        File.WriteAllBytes(path + Pending, B);
        return path;
    }

    internal const string Pending = ".streamtweak.bak.tmp";

    /// <summary>A run that had to stop: apps.json (null = not there), the backup and the pending one as they were.</summary>
    internal static void Kept(string path, byte[]? content, byte[] backup, byte[] pending)
    {
        if (content == null) Check.True(!File.Exists(path), "apps.json was not made");
        else Check.Same(content, File.ReadAllBytes(path), "apps.json");
        Check.Same(backup, File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "the backup");
        Check.True(File.Exists(path + Pending), "the pending backup is still there");
        Check.Same(pending, File.ReadAllBytes(path + Pending), "the pending backup");
    }

    /// <summary>What both files hold, and that nothing else is left in the folder.</summary>
    internal static void Holding(TestDir dir, string path, byte[] content, byte[] backup)
    {
        Check.Same(content, File.ReadAllBytes(path), "apps.json");
        Check.Same(backup, File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "the backup");
        OnlyFiles(dir, "apps.json", "apps.json.streamtweak.bak");
    }

    /// <summary>Steps taken at the first pauses of a replacement, one each, in its own thread: no guessing with delays.</summary>
    internal sealed class Pause(params Action[] steps)
    {
        public int Count { get; private set; }

        public AppsJsonTiming Timing => new(Attempts: 5, RetryMs: 1, LockWaitMs: 5000)
            { Wait = ms => { if (++Count <= steps.Length) steps[Count - 1](); else Thread.Sleep(ms); } };
    }

    /// <summary>A stream whose length is not what it gives: a file being written while it is read. With no
    /// content it never ends.</summary>
    private sealed class Misleading(byte[]? content, long claimed) : Stream
    {
        public long Given { get; private set; }
        public override long Length => claimed;

        public override int Read(Span<byte> buffer)
        {
            int n = content == null ? buffer.Length : (int)Math.Min(Math.Min(buffer.Length, 1000), content.Length - Given);
            if (content == null) buffer.Fill((byte)' '); else content.AsSpan((int)Given, n).CopyTo(buffer);
            Given += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A valid document of exactly this many bytes.</summary>
    internal static byte[] Sized(int bytes)
    {
        byte[] doc = Bytes("{\"env\":{},\"apps\":[]}"), padded = new byte[bytes];
        Array.Fill(padded, (byte)' ');
        doc.CopyTo(padded, 0);
        return padded;
    }

    internal static long Allocated(Action run)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        run();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static byte[] Raw(ReadOnlyMemory<byte> bytes) => bytes.ToArray();

    private static AppsJsonSnapshot Inspect(string text) => AppsJsonFile.Inspect(Bytes(text));

    private static string Make(TestDir dir)
    {
        string path = dir.File("apps.json");
        File.WriteAllBytes(path, Bytes(Original));
        return path;
    }

    internal static void Write(string path, byte[] content)
    {
        var result = AppsJsonFile.Replace(path, content, AppsJsonFile.Read(path).Hash);
        Check.Equal(AppsJsonReplaceStatus.Written, result.Status, $"replace ({result.Detail})");
    }

    private static void Untouched(TestDir dir, string path)
    {
        Check.Same(Bytes(Original), File.ReadAllBytes(path), "apps.json");
        OnlyFiles(dir, "apps.json");
    }

    private static void NeverWritten(TestDir dir, byte[] bytes, AppsJsonReadStatus expected)
    {
        string path = dir.File("apps.json");
        File.WriteAllBytes(path, bytes);
        var read = AppsJsonFile.Read(path, Quick);
        Check.Equal(expected, read.Status, "status");
        Check.Same(bytes, Raw(read.Bytes), "what it says it read");
        // Even asked by name for this very version.
        Check.Equal(AppsJsonReplaceStatus.Refused, AppsJsonFile.Replace(path, New(1), read.Hash, Quick).Status, "replace");
        Check.Same(bytes, File.ReadAllBytes(path), "the file");
        OnlyFiles(dir, "apps.json");
    }

    internal static void OnlyFiles(TestDir dir, params string[] expected)
    {
        string found = string.Join(", ", Directory.GetFiles(dir.Path).Select(Path.GetFileName).Order());
        Check.Equal(string.Join(", ", expected.Order()), found, "files in the folder");
    }

    private static string Rights(string path) =>
        new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    private static void WaitFor(Func<bool> done, string what)
    {
        for (int i = 0; i < 500; i++) { if (done()) return; Thread.Sleep(10); }
        throw new CheckFailed($"waited in vain for {what}");
    }

    internal static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Check.Equal(0, p.ExitCode, "mklink");
    }

    // ── Another process of our own ────────────────────────────────────────────

    internal static Process StartWorker(string what, string path, string tag, int count) =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, new[] { "--worker", what, path, tag, count.ToString() })
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;

    internal static string? ReadLine(Process worker)
    {
        var line = worker.StandardOutput.ReadLineAsync();
        if (line.Wait(20_000)) return line.Result;
        worker.Kill();
        throw new CheckFailed("a worker said nothing for 20 s");
    }

    /// <summary>What a process started by <see cref="StartWorker"/> does. It works on a run's own files and on nothing else.</summary>
    public static int Worker(string[] args)
    {
        string what = args[1], path = Path.GetFullPath(args[2]), tag = args[3];
        int count = int.Parse(args[4]);
        string allowed = Path.Combine(Path.GetTempPath(), "StreamTweak.Tests") + Path.DirectorySeparatorChar;
        if (!path.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) return 2;

        // Ends by itself, whatever becomes of the run that started it.
        var limit = Stopwatch.StartNew();
        for (int n = 0; n < count && limit.ElapsedMilliseconds < 60_000; n++)
        {
            while (true)
            {
                var read = AppsJsonFile.Read(path);
                if (!read.IsValid) return 3;
                byte[] next;
                if (what == "add")
                {
                    var doc = JsonNode.Parse(read.Text)!;
                    doc["apps"]!.AsArray().Add(new JsonObject { ["name"] = $"{tag}-{n}" });
                    next = AppsJsonFile.Encode(doc.ToJsonString(), read.HasBom);
                }
                else next = New(n % FlipVersions);
                var status = AppsJsonFile.Replace(path, next, read.Hash).Status;
                if (status == AppsJsonReplaceStatus.Written || (what != "add" && status == AppsJsonReplaceStatus.Unchanged)) break;
                if (status != AppsJsonReplaceStatus.Conflict) return 4;
            }
            if (n == 0) Console.WriteLine("working");
        }
        return 0;
    }
}
