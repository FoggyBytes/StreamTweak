using System.Text.Json.Nodes;
using static StreamTweak.Tests.AppsJsonFileTests;

namespace StreamTweak.Tests;

/// <summary>
/// The changes to the streaming server's list (10.7.0, block A, commit 4): the production code from SunshineSync to
/// the file, on made-up lists in the test's own folder. What a server, another program or the service does is played.
/// </summary>
public static class SunshineSyncTests
{
    private const string Mark = "_streamtweak_managed";

    // Everything that must come through as it is: the root, foreign fields, what is no app at all, the order.
    private const string List = """
        {
          "env": { "PATH": "$(PATH);C:\\Tools" },
          "fork-root": [1, 2.50, "è", null, { "deep": true }],
          "apps": [
            { "name": "Desktop", "image-path": "desktop.png", "uuid": "D" },
            null,
            { "_streamtweak_managed": true, "id": "7", "uuid": "H", "_steam_appid": "100", "name": "Hades", "cmd": "", "image-path": "h.png",
              "working-dir": "", "prep-cmd": [{ "do": "a.bat", "undo": "b.bat" }], "detached": ["steam://rungameid/100"], "exclude-global-prep-cmd": "true" },
            42,
            { "_streamtweak_managed": "true", "id": "8", "uuid": "T", "name": "Tool", "cmd": "\"C:\\t\\tool.exe\"", "image-path": "",
              "working-dir": "C:\\t", "prep-cmd": "", "detached": "", "elevated": "false" },
            "text",
            { "_streamtweak_managed": "maybe", "name": "Odd", "cmd": "odd.exe" },
            [1, [2]],
            { "_streamtweak_managed": false, "output": "streamtweak-managed", "name": "Both", "cmd": "both.exe" },
            { "output": "streamtweak-managed", "id": "9", "uuid": "O", "name": "Old", "_steam_appid": "300", "cmd": "", "detached": ["steam://rungameid/300"], "working-dir": "" },
            { "name": "Mine", "cmd": "mine.exe", "output": "\\\\.\\DISPLAY1" }
          ],
          "tail": "end"
        }
        """;

    private static readonly DiscoveredGame Hades = new("Hades", "Steam", "100", ""), Old = new("Old", "Steam", "300", ""),
        Tool = new("Tool", "Manual", null, @"C:\t\tool.exe"), Fresh = new("Celeste", "GOG", null, @"C:\g\celeste.exe", "77");

    private static LibraryItem On(DiscoveredGame g, string? former = null) => new(g, true, former);
    private static LibraryItem Off(DiscoveredGame g) => new(g, false);

    private sealed record Op(string Name, Func<string, AppsJsonAccess, AppsJsonEdit> Run);

    /// <summary>One change of each kind, each with something to do in <see cref="List"/>.</summary>
    private static Op[] Six(string covers) =>
    [
        new("Sync",          (p, a) => SunshineSync.Sync(p, [On(Hades), On(Tool), Off(Old), On(Fresh)], covers, a)),
        new("AddApp",        (p, a) => SunshineSync.AddApp(p, Fresh, covers, a)),
        new("RemoveApp",     (p, a) => SunshineSync.RemoveApp(p, Tool, null, a)),
        new("ClearAll",      (p, a) => SunshineSync.ClearAll(p, a)),
        new("UpdateLaunch",  (p, a) => SunshineSync.UpdateLaunch(p, Custom(Tool, "other.exe -x"), null, a)),
        new("UpdateAppLook", (p, a) => SunshineSync.UpdateAppLook(p, Tool, "Tool 2", @"C:\new.png", null, a)),
    ];

    private static DiscoveredGame Custom(DiscoveredGame g, string command) => g with { LaunchChoice = GameLibraryEntry.ChoiceCustom, CustomCommand = command };

    public static IEnumerable<TestCase> Cases()
    {
        // ── All six alike ─────────────────────────────────────────────────────

        yield return new("L01", "A list that is missing, held, not allowed, empty or damaged: every change says so and touches nothing", dir =>
        {
            foreach (var (what, bytes, status) in new (string, byte[]?, AppsJsonReadStatus)[]
            {
                ("missing", null, AppsJsonReadStatus.Missing), ("empty", [], AppsJsonReadStatus.Empty), ("cut short", Bytes(List[..300]), AppsJsonReadStatus.Malformed),
                ("a name twice", Bytes("{\"env\":{},\"apps\":[],\"apps\":[]}"), AppsJsonReadStatus.Malformed), ("no apps", Bytes("{\"env\":{}}"), AppsJsonReadStatus.WrongStructure),
                ("apps is text", Bytes("{\"env\":{},\"apps\":\"\"}"), AppsJsonReadStatus.WrongStructure), ("a list alone", Bytes("[]"), AppsJsonReadStatus.WrongStructure),
                ("held", Bytes(List), AppsJsonReadStatus.Busy), ("not allowed", Bytes(List), AppsJsonReadStatus.Inaccessible),
            })
                foreach (var op in Six(dir.Path))
                {
                    var (path, sub) = New(dir, bytes);
                    var player = new Player { MayNotRead = what == "not allowed" };
                    AppsJsonEdit edit;
                    using (what == "held" ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null) edit = op.Run(path, player.Access);
                    Check.Equal(AppsJsonIntent.NotRead, edit.Intent, $"{op.Name}, {what}");
                    Check.Equal(status, edit.Read, $"{op.Name}, {what}: reading");
                    Check.True(edit.Error is { Length: > 0 } && !edit.Confirmed && edit.Added + edit.Removed == 0, $"{op.Name}, {what}: no success ({edit.Error})");
                    Check.Equal(0, player.Writes, $"{op.Name}, {what}: the writer was not asked");
                    if (bytes == null) Check.Equal(0, Directory.GetFileSystemEntries(sub.Path).Length, "nothing is made up");
                    else { Check.Same(bytes, File.ReadAllBytes(path), $"{op.Name}, {what}: the file"); OnlyFiles(sub, "apps.json"); }
                }
        });

        yield return new("L02", "What a change is not about comes through: root, order, foreign apps and fields, and what is no app", dir =>
        {
            foreach (bool bom in new[] { false, true })
                foreach (var op in Six(dir.Path))
                {
                    var (path, sub) = New(dir, AppsJsonFile.Encode(List, bom));
                    var edit = op.Run(path, new Player().Access);
                    Check.Equal(AppsJsonIntent.Applied, edit.Intent, $"{op.Name} ({edit.Error})");
                    Check.True(edit.Confirmed && edit.Error == null && edit.Attempts == 1, $"{op.Name}: confirmed at once");
                    Check.Equal(AppsJsonReplaceStatus.Written, edit.Write!.Status, $"{op.Name}: the writer's own word is kept");
                    var read = AppsJsonFile.Read(path);
                    Check.Equal(bom, read.HasBom, $"{op.Name}: BOM");
                    JsonObject was = Parse(List), now = Parse(read.Text);
                    Check.Equal(string.Join(",", was.Select(p => p.Key)), string.Join(",", now.Select(p => p.Key)), $"{op.Name}: root fields and their order");
                    foreach (string key in new[] { "env", "fork-root", "tail" }) Same(was[key], now[key], $"{op.Name}: {key}");
                    // The nine that no change here is about, in their order.
                    var foreign = was["apps"]!.AsArray().Where((_, i) => i is 0 or 1 or 3 or 5 or 6 or 7 or 8 or 10).ToList();
                    var left = now["apps"]!.AsArray().Where(n => n is not JsonObject o || Str(o["uuid"]) == "D" || Str(o["name"]) is "Odd" or "Both" or "Mine").ToList();
                    Check.Equal(foreign.Count, left.Count, $"{op.Name}: foreign apps");
                    for (int i = 0; i < foreign.Count; i++) Same(foreign[i], left[i], $"{op.Name}: foreign app {i}");
                    if (op.Name != "ClearAll") Same(App(was, "Hades")!["prep-cmd"], App(now, "Hades")!["prep-cmd"], $"{op.Name}: prep-cmd");
                    Check.Same(AppsJsonFile.Encode(List, bom), File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), $"{op.Name}: the backup");
                    OnlyFiles(sub, "apps.json", "apps.json.streamtweak.bak");
                }
        });

        yield return new("L05", "The same change again changes nothing: unchanged, byte for byte, however the file is laid out", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, _) = New(dir, Bytes(List));
                op.Run(path, new Player().Access);
                // Laid out by somebody else, meaning the same.
                byte[] compact = Bytes(Parse(File.ReadAllText(path)).ToJsonString());
                File.WriteAllBytes(path, compact);
                byte[] backup = File.ReadAllBytes(AppsJsonFile.BackupPathOf(path));
                var edit = op.Run(path, new Player().Access);
                var expected = op.Name switch { "AddApp" => AppsJsonIntent.Duplicate, "RemoveApp" or "UpdateAppLook" => AppsJsonIntent.TargetAbsent, _ => AppsJsonIntent.AlreadyThere };
                Check.Equal(expected, edit.Intent, $"{op.Name} ({edit.Error})");
                if (expected == AppsJsonIntent.AlreadyThere) Check.Equal(AppsJsonReplaceStatus.Unchanged, edit.Write!.Status, $"{op.Name}: the writer confirms it");
                Check.Equal(0, edit.Added + edit.Removed, $"{op.Name}: counts");
                Check.Same(compact, File.ReadAllBytes(path), $"{op.Name}: the file");
                Check.Same(backup, File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), $"{op.Name}: the backup");
            }
        });

        yield return new("L06", "Nothing to change, but a backup is pending: it is finished on the way", dir =>
        {
            var (path, _) = New(dir, Bytes("""{"env":{},"apps":[]}"""));
            byte[] before = Bytes("""{"env":{},"apps":[{"name":"A"}]}""");
            File.WriteAllBytes(path + ".streamtweak.bak.tmp", before);
            var edit = SunshineSync.ClearAll(path, new Player().Access);
            Check.Equal(AppsJsonIntent.AlreadyThere, edit.Intent, "intent");
            Check.Equal((bool?)false, edit.Write!.BackupPending, "none pending any more");
            Check.Same(before, File.ReadAllBytes(AppsJsonFile.BackupPathOf(path)), "the backup");
        });

        yield return new("L07", "No \"env\": only for a server known to take it; an odd one is kept as it is", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var doc = Parse(List);
                doc.Remove("env");
                byte[] bytes = Bytes(doc.ToJsonString());
                var (path, _) = New(dir, bytes);
                var player = new Player();
                var edit = op.Run(path, player.Access);
                Check.Equal(AppsJsonIntent.NotUsable, edit.Intent, $"{op.Name}, unknown server or Sunshine");
                Check.True(player.Writes == 0 && edit.Error!.Contains("env"), $"{op.Name}: {edit.Error}");
                Check.Same(bytes, File.ReadAllBytes(path), $"{op.Name}: the file");

                edit = op.Run(path, new Player { MayLackEnv = true }.Access);
                Check.Equal(AppsJsonIntent.Applied, edit.Intent, $"{op.Name}, Apollo");
                Check.True(!Parse(File.ReadAllText(path)).ContainsKey("env"), $"{op.Name}: none is added");

                foreach (string odd in new[] { "null", "\"\"", "[]", "5" })
                {
                    doc = Parse(List);
                    doc["env"] = JsonNode.Parse(odd);
                    (path, _) = New(dir, Bytes(doc.ToJsonString()));
                    Check.Equal(AppsJsonIntent.Applied, op.Run(path, new Player().Access).Intent, $"{op.Name}, env {odd}");
                    Same(doc["env"], Parse(File.ReadAllText(path))["env"], $"{op.Name}: env {odd}");
                }
            }
        });

        yield return new("L30", "Changed by another program meanwhile, elsewhere: worked out again on that version, both changes there", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, _) = New(dir, Bytes(List));
                var player = new Player { Before = n => { if (n == 1) Alter(path, d =>
                {
                    d["env"]!["NEW"] = "1";
                    d["later"] = 5;
                    var apps = d["apps"]!.AsArray();
                    apps.Insert(0, new JsonObject { ["name"] = "Theirs", ["cmd"] = "theirs.exe" });
                    App(d, "Mine")!["cmd"] = "changed.exe";
                }); } };
                var edit = op.Run(path, player.Access);
                Check.Equal(AppsJsonIntent.Applied, edit.Intent, $"{op.Name} ({edit.Error}, {edit.Detail})");
                Check.Equal(2, edit.Attempts, $"{op.Name}: attempts");
                var now = Parse(File.ReadAllText(path));
                Check.True(Str(now["env"]!["NEW"]) == "1" && (int)now["later"]! == 5 && Str(App(now, "Mine")!["cmd"]) == "changed.exe" && Str(now["apps"]![0]!["name"]) == "Theirs", $"{op.Name}: their change");
                bool ours = op.Name switch
                {
                    "Sync" => App(now, "Celeste") != null && App(now, "Old") == null, "AddApp" => App(now, "Celeste") != null, "RemoveApp" => App(now, "Tool") == null,
                    "ClearAll" => App(now, "Hades") == null, "UpdateLaunch" => Str(App(now, "Tool")!["cmd"]) == "other.exe -x", _ => App(now, "Tool 2") != null,
                };
                Check.True(ours, $"{op.Name}: our change");
            }
        });

        yield return new("L31", "Changed by another program meanwhile, in what the change is about: theirs stays", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, _) = New(dir, Bytes(List));
                byte[] theirs = [];
                var player = new Player { Before = n =>
                {
                    if (n != 1) return;
                    Alter(path, d =>
                    {
                        if (op.Name == "AddApp") d["apps"]!.AsArray().Add(new JsonObject { ["name"] = "celeste" });
                        else App(d, op.Name is "Sync" or "ClearAll" ? "Hades" : "Tool")!["elevated"] = "true";
                    });
                    theirs = File.ReadAllBytes(path);
                } };
                var edit = op.Run(path, player.Access);
                Check.Equal(op.Name == "AddApp" ? AppsJsonIntent.Duplicate : AppsJsonIntent.Changed, edit.Intent, $"{op.Name} ({edit.Error})");
                Check.True(edit.Error != null && !edit.Confirmed && edit.Added + edit.Removed == 0, $"{op.Name}: no success");
                Check.Equal(1, player.Writes, $"{op.Name}: written once at most");
                Check.Same(theirs, File.ReadAllBytes(path), $"{op.Name}: the file is theirs");
            }

            // The new name taken meanwhile, and one more of ours that Clear has not been asked about.
            var (p, _) = New(dir, Bytes(List));
            Check.Equal(AppsJsonIntent.Duplicate, SunshineSync.UpdateAppLook(p, Tool, "Tool 2", null, null, new Player { Before = n => { if (n == 1) Alter(p, d => d["apps"]!.AsArray().Add(new JsonObject { ["name"] = "TOOL 2" })); } }.Access).Intent, "the new name");
            (p, _) = New(dir, Bytes(List));
            Check.Equal(AppsJsonIntent.Changed, SunshineSync.ClearAll(p, new Player { Before = n => { if (n == 1) Alter(p, d => d["apps"]!.AsArray().Add(new JsonObject { [Mark] = true, ["name"] = "More" })); } }.Access).Intent, "one more to clear");
            (p, _) = New(dir, Bytes(List));
            Check.Equal(AppsJsonIntent.Changed, SunshineSync.Sync(p, [On(Fresh)], dir.Path, new Player { Before = n => { if (n == 1) Alter(p, d => d["apps"]!.AsArray().Add(new JsonObject { ["name"] = "Celeste" })); } }.Access).Intent, "a game to add, added by others");
        });

        yield return new("L32", "A second conflict ends it; and only a conflict somebody declared is a reason to try again", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, _) = New(dir, Bytes(List));
                var player = new Player { Before = n => Alter(path, d => d["turn"] = n) };
                var edit = op.Run(path, player.Access);
                Check.Equal(AppsJsonIntent.Changed, edit.Intent, $"{op.Name}: again and again");
                Check.Equal(2, player.Writes, $"{op.Name}: attempts");
                Check.Equal(2, edit.Attempts, $"{op.Name}: attempts said");

                foreach (var told in new AppsJsonWriteResult[]
                {
                    new(AppsJsonOutcome.Conflict, AppsJsonEvidence.Closed, AppsJsonObserved.Other), new(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Timeout, AppsJsonObserved.Requested),
                    new(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Lost), new(AppsJsonOutcome.Failed, AppsJsonEvidence.Answer, Status: AppsJsonReplaceStatus.Busy),
                    new(AppsJsonOutcome.ServiceUnavailable, AppsJsonEvidence.NotSent), new(AppsJsonOutcome.ServiceOutdated, AppsJsonEvidence.Answer), new(AppsJsonOutcome.Refused, AppsJsonEvidence.Answer),
                })
                {
                    (path, _) = New(dir, Bytes(List));
                    player = new Player { Told = told };
                    edit = op.Run(path, player.Access);
                    Check.Equal(told.Outcome == AppsJsonOutcome.Conflict ? AppsJsonIntent.Changed : AppsJsonIntent.NotConfirmed, edit.Intent, $"{op.Name}, {told.Outcome}, {told.Evidence}");
                    Check.Equal(told, edit.Write, $"{op.Name}: the writer's result as it is");
                    Check.True(player.Writes == 1 && edit.Error is { Length: > 0 } && edit.Added + edit.Removed == 0, $"{op.Name}, {told.Outcome}: once, and no success");
                    Check.Same(Bytes(List), File.ReadAllBytes(path), $"{op.Name}: nobody writes instead");
                }

                // Worked out from the file after the service closed: done, though nobody said so.
                (path, _) = New(dir, Bytes(List));
                edit = op.Run(path, new Player { Told = new(AppsJsonOutcome.InPlace, AppsJsonEvidence.Closed, AppsJsonObserved.Requested) }.Access);
                Check.True(edit.Confirmed && edit.Error == null && edit.Write!.Status == null, $"{op.Name}: confirmed by the file, and no status made up");
            }
        });

        yield return new("L34", "Changed and changed back before it is written: the same version, so it is applied", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, _) = New(dir, Bytes(List));
                var edit = op.Run(path, new Player { Before = _ => { File.WriteAllBytes(path, Bytes("{\"env\":{},\"apps\":[]}")); File.WriteAllBytes(path, Bytes(List)); } }.Access);
                Check.True(edit is { Intent: AppsJsonIntent.Applied, Attempts: 1 }, $"{op.Name}: {edit.Intent}");
            }
        });

        yield return new("L40", "The service is not there, or this user may not write: a failure, and nobody writes instead", dir =>
        {
            foreach (var op in Six(dir.Path))
            {
                var (path, sub) = New(dir, Bytes(List));
                var edit = op.Run(path, new Player { Owner = AppsJsonOwner.Service }.Access);
                Check.Equal(AppsJsonOutcome.ServiceUnavailable, edit.Write!.Outcome, $"{op.Name}: no service");
                Check.True(edit.Error!.Contains("StreamTweakService"), $"{op.Name}: {edit.Error}");
                foreach (var owner in new[] { AppsJsonOwner.Refused, AppsJsonOwner.Unknown })
                    Check.Equal(AppsJsonIntent.NotConfirmed, op.Run(path, new Player { Owner = owner }.Access).Intent, $"{op.Name}: {owner}");
                Check.Same(Bytes(List), File.ReadAllBytes(path), $"{op.Name}: the file");
                OnlyFiles(sub, "apps.json");
            }
        });

        yield return new("L41", "A list that would become too large, or holds text that is no text: left as it is", dir =>
        {
            var doc = Parse("""{"env":{},"apps":[]}""");
            doc["pad"] = new string('x', AppsJsonFile.MaxBytes - 200);
            var (path, _) = New(dir, Bytes(doc.ToJsonString()));
            byte[] before = File.ReadAllBytes(path);
            var player = new Player();
            Check.Equal(AppsJsonIntent.NotUsable, SunshineSync.AddApp(path, Fresh, dir.Path, player.Access).Intent, "too large");
            Check.True(player.Writes == 0 && File.ReadAllBytes(path).SequenceEqual(before), "untouched");

            before = Bytes("{\"env\":{},\"apps\":[{\"name\":\"half \\uD83C\"}]}");
            (path, _) = New(dir, before);
            var edit = SunshineSync.AddApp(path, Fresh, dir.Path, new Player().Access);
            Check.Equal(AppsJsonIntent.NotUsable, edit.Intent, $"half a character ({edit.Detail})");
            Check.Same(before, File.ReadAllBytes(path), "the file");
        });

        // ── Whose an entry is ─────────────────────────────────────────────────

        yield return new("L03", "The mark: yes, yes as text, the old one; no; and what says both or neither is never touched", dir =>
        {
            foreach (var (mark, output, ours) in new (string?, string?, bool?)[]
            {
                ("true", null, true), ("\"true\"", null, true), ("\"True\"", null, true), ("true", "\"\\\\\\\\.\\\\DISPLAY1\"", true), ("true", "\"streamtweak-managed\"", true),
                (null, "\"streamtweak-managed\"", true), ("null", "\"streamtweak-managed\"", true),
                (null, null, false), ("null", null, false), ("false", null, false), ("\"false\"", null, false), (null, "\"other\"", false), (null, "5", false),
                ("false", "\"streamtweak-managed\"", null), ("\"false\"", "\"streamtweak-managed\"", null), ("1", null, null), ("\"yes\"", null, null), ("[true]", null, null), ("{}", null, null),
            })
            {
                string app = $$"""{"name":"Game","cmd":"\"C:\\g\\a.exe\"","working-dir":"C:\\g"{{(mark == null ? "" : $",\"{Mark}\":{mark}")}}{{(output == null ? "" : $",\"output\":{output}")}}}""";
                string list = $$"""{"env":{},"apps":[{{app}}]}""", what = $"mark {mark ?? "-"}, output {output ?? "-"}";
                var game = new DiscoveredGame("Game", "Manual", null, @"C:\g\a.exe");

                var (path, _) = New(dir, Bytes(list));
                SunshineSync.ClearAll(path, new Player().Access);
                Check.Equal(ours == true ? 0 : 1, Parse(File.ReadAllText(path))["apps"]!.AsArray().Count, $"{what}: Clear");

                (path, _) = New(dir, Bytes(list));
                var edit = SunshineSync.RemoveApp(path, game, null, new Player().Access);
                Check.Equal(ours switch { true => AppsJsonIntent.Applied, false => AppsJsonIntent.TargetAbsent, null => AppsJsonIntent.Ambiguous }, edit.Intent, $"{what}: Remove");

                (path, _) = New(dir, Bytes(list));
                edit = SunshineSync.Sync(path, [On(Custom(game, "new.exe"))], dir.Path, new Player().Access);
                var after = Parse(File.ReadAllText(path))["apps"]!.AsArray();
                Check.Equal(1, after.Count, $"{what}: Sync adds no second one");
                if (ours == true) Check.Equal("new.exe", Str(after[0]!["cmd"]), $"{what}: Sync");
                else { Check.Same(Bytes(list), File.ReadAllBytes(path), $"{what}: Sync leaves it"); Check.Equal(1, edit.Notes!.Count, $"{what}: and says so"); }
                if (ours == true && output == "\"streamtweak-managed\"") Check.True(!((JsonObject)after[0]!).ContainsKey("output") && (bool)after[0]![Mark]!, $"{what}: the old mark is replaced");
                if (mark == "\"true\"") Check.Equal("true", Str(after[0]![Mark]), $"{what}: a mark as text is left as text");
            }
        });

        // ── Sync ──────────────────────────────────────────────────────────────

        yield return new("L10", "Sync: entries updated where they stand, new ones at the end, removed only what is known to go", dir =>
        {
            var (path, _) = New(dir, Bytes(List));
            File.WriteAllBytes(dir.File("steam_100.png"), [1]);
            var edit = SunshineSync.Sync(path, [On(Fresh), On(Custom(Hades, "hades.exe")), Off(Old)], dir.Path, new Player().Access);
            Check.Equal((1, 1), (edit.Added, edit.Removed), "counts");
            JsonObject was = Parse(List), now = Parse(File.ReadAllText(path));
            Check.Equal("Desktop|-|Hades|-|Tool|-|Odd|-|Both|Mine|Celeste", string.Join("|", now["apps"]!.AsArray().Select(n => n is JsonObject o ? Str(o["name"]) : "-")), "order");
            var hades = App(now, "Hades")!;
            Check.Equal("hades.exe", Str(hades["cmd"]), "command");
            Check.Equal(0, hades["detached"]!.AsArray().Count, "the store's way is gone");
            Check.Equal(dir.File("steam_100.png"), Str(hades["image-path"]), "picture");
            foreach (string field in new[] { "id", "uuid", "prep-cmd", "exclude-global-prep-cmd", Mark }) Same(App(was, "Hades")![field], hades[field], field);
            Same(App(was, "Tool"), App(now, "Tool"), "a game nobody mentioned");
            var added = App(now, "Celeste")!;
            Check.True((bool)added[Mark]! && Str(added["cmd"]) == "\"C:\\g\\celeste.exe\"" && Str(added["working-dir"]) == @"C:\g" && Str(added["uuid"])!.Length == 36 && !added.ContainsKey("_steam_appid"), added.ToJsonString());
        });

        yield return new("L11", "A game that was not seen stays, whatever else a sync does, and so does one to be preserved", dir =>
        {
            foreach (var items in new LibraryItem[][] { [], [On(Fresh)], [Off(Fresh)] })
            {
                var (path, _) = New(dir, Bytes(List));
                var edit = SunshineSync.Sync(path, items, dir.Path, new Player().Access);
                Check.Equal(0, edit.Removed, "removed");
                foreach (string name in new[] { "Hades", "Tool", "Old" }) Same(App(Parse(List), name), App(Parse(File.ReadAllText(path)), name), name);
            }
            foreach (bool listed in new[] { true, false })
            {
                var (path, _) = New(dir, Bytes(List));
                var edit = SunshineSync.Sync(path, [new(Custom(Hades, "x.exe"), listed, Preserve: true), new(Fresh, listed, Preserve: true)], dir.Path, new Player().Access);
                Check.Equal(AppsJsonIntent.AlreadyThere, edit.Intent, $"preserved, listed {listed}: nothing changes and none is made");
                Check.Same(Bytes(List), File.ReadAllBytes(path), "the file");
            }
            // And while it is kept, no other game of that name takes its entry.
            string one = $$"""{"env":{},"apps":[{"{{Mark}}":true,"name":"Control","cmd":"\"D:\\epic\\c.exe\"","working-dir":""}]}""";
            var (p, _) = New(dir, Bytes(one));
            var r = SunshineSync.Sync(p, [new(new("Control", "Epic Games", null, @"D:\epic\c.exe", "e"), true, Preserve: true), On(new("Control", "GOG", null, @"C:\gog\c.exe", "g"))], dir.Path, new Player().Access);
            Check.Same(Bytes(one), File.ReadAllBytes(p), "the entry of the one kept");
            Check.True(r.Notes!.Count > 0, "and it is said");
        });

        yield return new("L13", "Games of one name: the app id decides, a name only when it is the only one and nothing speaks against it", dir =>
        {
            DiscoveredGame steam = new("Control", "Steam", "500", ""), epic = new("Control", "Epic Games", null, @"C:\e\c.exe", "x", LaunchId: "n:x:a"), gog = new("Control", "GOG", null, @"C:\g\c.exe", "g");
            string S(string extra = "") => $$"""{"{{Mark}}":true,"id":"1","uuid":"S","_steam_appid":"500","name":"Control","cmd":"","working-dir":"","detached":["steam://rungameid/500"]{{extra}}}""";
            string E(string uuid = "E") => $$"""{"{{Mark}}":true,"id":"2","uuid":"{{uuid}}","name":"Control","cmd":"","working-dir":"C:\\e","detached":["com.epicgames.launcher://apps/n:x:a?action=launch&silent=true"]}""";

            // Both there: each finds its own, in any order.
            foreach (bool turned in new[] { false, true })
            {
                var edit = Run([S(), E()], turned ? [On(epic), On(steam)] : [On(steam), On(epic)], out var apps);
                Check.True(edit.Intent == AppsJsonIntent.Applied && apps.Count == 2 && edit.Notes!.Count == 0
                    && apps.All(a => a!["_streamtweak_key"] != null), $"both there ({string.Join("; ", edit.Notes!)})");
                Run([S(), E()], turned ? [Off(epic), On(steam)] : [On(steam), Off(epic)], out apps);
                Check.Equal("S", string.Join(",", apps.Select(a => Str(a!["uuid"]))), "Epic's excluded: only its own entry goes");
            }
            // Only Steam's there: Epic's never takes it, and until B2 is not added beside it.
            var r = Run([S()], [On(epic), On(steam)], out var left);
            Check.True(left.Count == 1 && Str(left[0]!["_steam_appid"]) == "500" && r.Added == 0 && r.Notes!.Count == 1, $"one name, one entry ({string.Join("; ", r.Notes!)})");
            r = Run([S()], [Off(epic)], out left);
            Check.True(left.Count == 1 && r.Removed == 0, "excluding Epic's does not remove Steam's");
            r = Run([E()], [On(gog)], out left);
            Check.True(Str(left[0]!["uuid"]) == "E" && left[0]!["detached"]!.AsArray().Count == 1 && left.Count == 1, "GOG's does not take Epic's either");
            // Two that could be it: neither.
            r = Run([E("1"), E("2")], [Off(epic)], out left);
            Check.True(left.Count == 2 && r.Notes!.Count == 1, "two entries alike");
            r = Run([S(), S()], [Off(steam)], out left);
            Check.True(left.Count == 2 && r.Notes!.Count == 1, "one app id twice");
            // Both new: the first is added, the other said.
            r = Run([], [On(steam), On(epic)], out left);
            Check.True(left.Count == 1 && r.Added == 1 && r.Notes!.Count == 1, "both new");
            // An excluded one makes room for the other.
            r = Run([S()], [Off(steam), On(gog)], out left);
            Check.True(left.Count == 1 && (r.Added, r.Removed) == (1, 1) && Str(left[0]!["cmd"]) == "\"C:\\g\\c.exe\"", "one goes, one comes");

            AppsJsonEdit Run(string[] entries, LibraryItem[] items, out JsonArray apps)
            {
                var (path, _) = New(dir, Bytes($$"""{"env":{},"apps":[{{string.Join(",", entries)}}]}"""));
                var edit = SunshineSync.Sync(path, items, dir.Path, new Player().Access);
                apps = Parse(File.ReadAllText(path))["apps"]!.AsArray();
                return edit;
            }
        });

        yield return new("L14", "A game the store has renamed keeps its entry; a name that is taken is not taken twice", dir =>
        {
            var (path, _) = New(dir, Bytes(List));
            SunshineSync.Sync(path, [On(Tool with { Name = "Tool Deluxe" }, former: "Tool"), On(Hades with { Name = "Hades II" })], dir.Path, new Player().Access);
            var now = Parse(File.ReadAllText(path));
            Check.True(Str(App(now, "Tool Deluxe")!["uuid"]) == "T" && Str(App(now, "Tool Deluxe")!["id"]) == "8" && App(now, "Tool") == null, "by its former name");
            Check.Equal("H", Str(App(now, "Hades II")!["uuid"]), "by its app id");

            (path, _) = New(dir, Bytes(List));
            var edit = SunshineSync.Sync(path, [On(Hades with { Name = "Mine" })], dir.Path, new Player().Access);
            now = Parse(File.ReadAllText(path));
            Check.True(App(now, "Hades") != null && edit.Notes!.Count == 1, "not renamed to a name of the user's");
        });

        yield return new("L15", "Ids: filled in only where there is none, and never one another entry has", dir =>
        {
            var (path, _) = New(dir, Bytes($$"""{"env":{},"apps":[{"{{Mark}}":true,"name":"Hades","_steam_appid":"100","id":null,"cmd":"","detached":["steam://rungameid/100"],"working-dir":""}]}"""));
            SunshineSync.Sync(path, [On(Hades)], dir.Path, new Player().Access);
            var hades = App(Parse(File.ReadAllText(path)), "Hades")!;
            string id = Str(hades["id"])!;
            Check.True(uint.Parse(id) > 0 && Str(hades["uuid"])!.Length == 36, "filled in");

            (path, _) = New(dir, Bytes($$"""{"env":{},"apps":[{"name":"Other","id":{{id}}}]}"""));
            SunshineSync.Sync(path, [On(Hades)], dir.Path, new Player().Access);
            Check.Equal((uint.Parse(id) + 1).ToString(), Str(App(Parse(File.ReadAllText(path)), "Hades")!["id"]), "taken, also as a number: the next one");
        });

        // ── The others ────────────────────────────────────────────────────────

        yield return new("L20", "AddApp: at the end; a name or a program already listed is no addition", dir =>
        {
            var (path, _) = New(dir, Bytes(List));
            var edit = SunshineSync.AddApp(path, Fresh, dir.Path, new Player().Access);
            Check.True(edit is { Intent: AppsJsonIntent.Applied, Added: 1, Removed: 0 }, $"{edit.Intent}");
            Check.Equal("Celeste", Str(Parse(File.ReadAllText(path))["apps"]!.AsArray()[^1]!["name"]), "at the end");
            foreach (string name in new[] { "tool", "MINE", "Odd", "Desktop" })
            {
                (path, _) = New(dir, Bytes(List));
                edit = SunshineSync.AddApp(path, Fresh with { Name = name }, dir.Path, new Player().Access);
                Check.True(edit.Intent == AppsJsonIntent.Duplicate && edit.Error!.Contains(name), $"{name}: {edit.Error}");
                Check.Same(Bytes(List), File.ReadAllBytes(path), $"{name}: the file");
            }
            edit = SunshineSync.AddApp(path, Tool with { Name = "Another name" }, dir.Path, new Player().Access);
            Check.True(edit.Intent == AppsJsonIntent.Duplicate && edit.Error!.Contains("Tool"), $"the same program: {edit.Error}");
        });

        yield return new("L21", "RemoveApp: one entry of ours; not the user's of that name, not one of two", dir =>
        {
            string mine = """{"name":"Tool","cmd":"mine.exe"}""", ours = $$"""{"{{Mark}}":true,"name":"Tool","cmd":"\"C:\\t\\tool.exe\"","uuid":"1"}""", steam = $$"""{"{{Mark}}":true,"name":"Tool","_steam_appid":"9"}""";
            foreach (var (entries, intent, left) in new[]
            {
                (new[] { mine, ours }, AppsJsonIntent.Applied, new[] { mine }), ([mine], AppsJsonIntent.TargetAbsent, [mine]),
                ([ours, ours], AppsJsonIntent.Ambiguous, [ours, ours]), ([steam], AppsJsonIntent.TargetAbsent, [steam]), ([steam, ours], AppsJsonIntent.Applied, [steam]),
            })
            {
                var (path, _) = New(dir, Bytes($$"""{"env":{},"apps":[{{string.Join(",", entries)}}]}"""));
                var edit = SunshineSync.RemoveApp(path, Tool, null, new Player().Access);
                Check.Equal(intent, edit.Intent, string.Join(",", entries));
                Same(JsonNode.Parse($"[{string.Join(",", left)}]"), Parse(File.ReadAllText(path))["apps"], "what is left");
                Check.Equal(intent == AppsJsonIntent.Applied ? 1 : 0, edit.Removed, "removed");
            }
        });

        yield return new("L22", "ClearAll: what is certainly ours, named or not; none to clear is no failure, no list is one", dir =>
        {
            var (path, _) = New(dir, Bytes(List.Replace("\"name\": \"Hades\"", "\"name\": 5")));
            var edit = SunshineSync.ClearAll(path, new Player().Access);
            Check.Equal((3, 0), (edit.Removed, edit.Added), "removed");
            Check.Equal(2, edit.Notes!.Count, "left because it is not clear whose they are");
            Check.Equal(AppsJsonIntent.AlreadyThere, SunshineSync.ClearAll(path, new Player().Access).Intent, "none left");
            Check.Equal(AppsJsonIntent.NotRead, SunshineSync.ClearAll(dir.File("none.json"), new Player().Access).Intent, "no list");
        });

        yield return new("L23", "UpdateLaunch: our command in either field; what the user has put beside it stays", dir =>
        {
            const string url = "steam://rungameid/100", mine = "overlay.exe";
            foreach (var (cmd, detached, game, newCmd, newDetached) in new (string, string, DiscoveredGame, string, string)[]
            {
                ("\"\"", $"[\"{url}\"]", Custom(Hades, "h.exe"), "h.exe", "[]"),
                ("\"\"", $"[\"{url}\",\"{mine}\"]", Custom(Hades, "h.exe"), "h.exe", $"[\"{mine}\"]"),
                ("\"\"", $"[\"{mine}\",\"{url}\"]", Hades, "", $"[\"{mine}\",\"{url}\"]"),
                ("\"h.exe\"", $"[\"{mine}\"]", Hades, "", $"[\"{url}\",\"{mine}\"]"),
                ("\"h.exe\"", "[]", Hades, "", $"[\"{url}\"]"),
                ("\"h.exe\"", "\"\"", Custom(Hades, "h2.exe"), "h2.exe", "\"\""),
                ("null", "null", Hades, "", $"[\"{url}\"]"),
                ("\"\"", "[\"what.exe\"]", Hades, "", $"[\"{url}\"]"),
            })
            {
                var (path, _) = New(dir, Bytes($$"""{"env":{},"apps":[{"{{Mark}}":true,"_steam_appid":"100","name":"Hades","cmd":{{cmd}},"detached":{{detached}},"working-dir":"","prep-cmd":[{"do":"x"}],"auto-detach":true}]}"""));
                var edit = SunshineSync.UpdateLaunch(path, game, null, new Player().Access);
                Check.True(edit.Error == null, $"{cmd} {detached}: {edit.Error}");
                var app = App(Parse(File.ReadAllText(path)), "Hades")!;
                Check.Equal(newCmd, Str(app["cmd"]) ?? "", $"{cmd} {detached}: cmd");
                Same(JsonNode.Parse(newDetached), app["detached"], $"{cmd} {detached}: detached");
                Check.Equal("[{\"do\":\"x\"}]", app["prep-cmd"]!.ToJsonString(), "prep-cmd");
            }
            foreach (string odd in new[] { "[\"a.exe\",\"b.exe\"]", "[1]", "{}", "[null]" })
            {
                byte[] list = Bytes($$"""{"env":{},"apps":[{"{{Mark}}":true,"_steam_appid":"100","name":"Hades","cmd":"","detached":{{odd}},"working-dir":""}]}""");
                var (path, _) = New(dir, list);
                Check.Equal(AppsJsonIntent.Ambiguous, SunshineSync.UpdateLaunch(path, Hades, null, new Player().Access).Intent, $"detached {odd}");
                Check.Equal(1, SunshineSync.Sync(path, [On(Hades)], dir.Path, new Player().Access).Notes!.Count, $"detached {odd}: Sync leaves it too, and says so");
                Check.Same(list, File.ReadAllBytes(path), $"detached {odd}: the file");
            }
        });

        yield return new("L24", "UpdateAppLook: name, picture or both, never the ids; the name is checked on the version that is written", dir =>
        {
            foreach (var (name, picture) in new (string?, string?)[] { ("Tool 2", null), (null, @"C:\p.png"), ("TOOL", @"C:\p.png") })
            {
                var (path, _) = New(dir, Bytes(List));
                Check.Equal(AppsJsonIntent.Applied, SunshineSync.UpdateAppLook(path, Tool, name, picture, null, new Player().Access).Intent, $"{name}, {picture}");
                var expected = App(Parse(List), "Tool")!;
                if (name != null) expected["name"] = name;
                if (picture != null) expected["image-path"] = picture;
                Same(expected, App(Parse(File.ReadAllText(path)), name ?? "Tool"), $"{name}, {picture}: all the rest");
            }
            foreach (string taken in new[] { "hades", "Mine", "Odd" })
            {
                var (path, _) = New(dir, Bytes(List));
                Check.Equal(AppsJsonIntent.Duplicate, SunshineSync.UpdateAppLook(path, Tool, taken, null, null, new Player().Access).Intent, taken);
                Check.Same(Bytes(List), File.ReadAllBytes(path), $"{taken}: the file");
            }
        });

        // ── Around them ───────────────────────────────────────────────────────

        yield return new("L25", "A game the server should list and does not: a failure for a change, none for a removed or excluded one", dir =>
        {
            var (path, _) = New(dir, Bytes(List));
            var on = new GameLibraryEntry { Name = "Ghost", Store = "Manual", IsManual = true, ExePath = @"C:\x.exe" };
            var off = new GameLibraryEntry { Name = "Ghost", Store = "Manual", IsManual = true, ExePath = @"C:\x.exe", Enabled = false };
            foreach (var edit in new[] { SunshineSync.UpdateLaunch(path, on.ToLaunchGame(), null, new Player().Access), SunshineSync.UpdateAppLook(path, on.ToLaunchGame(), "G", null, null, new Player().Access) })
            {
                Check.Equal(AppsJsonIntent.TargetAbsent, edit.Intent, "intent");
                Check.True(edit.Error != null && GameLibraryService.ErrorOf(edit, on) != null, "due, so it is a failure");
                Check.Equal(null, GameLibraryService.ErrorOf(edit, off), "excluded, so there is nothing to change");
            }
            Check.Equal(null, GameLibraryService.ErrorOf(new(AppsJsonIntent.Applied), on), "done");
        });

        yield return new("L27", "A change to one of several games of a name: only on an entry that can be nobody else's", dir =>
        {
            DiscoveredGame steam = new("Control", "Steam", "500", ""), epic = new("Control", "Epic Games", null, @"C:\e\c.exe", "x", LaunchId: "n:x:a"), gog = new("Control", "GOG", null, @"C:\g\c.exe", "g");
            string gogs = $$"""{"env":{},"apps":[{"{{Mark}}":true,"name":"Control","cmd":"\"C:\\g\\c.exe\"","working-dir":"C:\\g","detached":[]}]}""";
            string steams = $$"""{"env":{},"apps":[{"{{Mark}}":true,"_steam_appid":"500","name":"Control","cmd":"","working-dir":"","detached":["steam://rungameid/500"]}]}""";
            foreach (var (list, game, other, intent) in new[]
            {
                (gogs, epic, gog, AppsJsonIntent.TargetAbsent), (gogs, gog, epic, AppsJsonIntent.Applied), (gogs, gog, steam, AppsJsonIntent.Applied),
                (steams, epic, steam, AppsJsonIntent.TargetAbsent), (steams, steam, epic, AppsJsonIntent.Applied),
            })
                foreach (var run in new Func<string, AppsJsonEdit>[]
                {
                    p => SunshineSync.UpdateLaunch(p, Custom(game, "new.exe"), [other], new Player().Access),
                    p => SunshineSync.UpdateAppLook(p, game, null, @"C:\n.png", [other], new Player().Access),
                    p => SunshineSync.RemoveApp(p, game, [other], new Player().Access),
                })
                {
                    var (path, _) = New(dir, Bytes(list));
                    var edit = run(path);
                    Check.Equal(intent, edit.Intent, $"{game.Store}'s, beside {other.Store}'s, on {(list == gogs ? "GOG" : "Steam")}'s entry");
                    if (intent != AppsJsonIntent.Applied) Check.Same(Bytes(list), File.ReadAllBytes(path), "the file");
                }
        });

        yield return new("L26", "What a sync is told: seen and wanted, by hand, excluded; a game not seen is preserved", _ =>
        {
            GameLibraryEntry seen = new() { Name = "Seen", Store = "GOG", StoreId = "1", LaunchChoice = "custom", CustomCommand = "c.exe" }, excluded = new() { Name = "Excluded", Store = "GOG", StoreId = "2", Enabled = false },
                gone = new() { Name = "Gone", Store = "GOG", StoreId = "3" }, goneOff = new() { Name = "Gone and excluded", Store = "GOG", StoreId = "4", Enabled = false },
                hand = new() { Name = "Hand", Store = "Manual", IsManual = true, ExePath = @"C:\h.exe" }, handOff = new() { Name = "Hand off", Store = "Manual", IsManual = true, ExePath = @"C:\o.exe", Enabled = false };
            DiscoveredGame a = new("Seen", "GOG", null, @"C:\s.exe", "1"), b = new("Excluded", "GOG", null, @"C:\e.exe", "2"), tool = new("Wallpaper Engine", "Steam", "431960", "");
            var state = new GameLibraryState { Games = [seen, excluded, gone, goneOff, hand, handOff] };
            var scan = new GameLibraryScanner.ScanReport();
            scan.Games.AddRange([a, b, tool]);
            var items = LibraryPlan.Prepare(state, scan, [a, b], _ => true).Items();
            Check.Equal("Excluded-|Gone?|Gone and excluded-|Hand+|Hand off-|Seen+|Wallpaper Engine-",
                string.Join("|", items.OrderBy(i => i.Game.Name, StringComparer.Ordinal).Select(i => i.Game.Name +
                    (i.Preserve ? "?" : i.Listed ? "+" : "-"))), "items");
            Check.True(items.Single(i => i.Game.Name == "Seen") is { FormerName: "Seen", Preserve: false,
                Game: { LaunchChoice: "custom", CustomCommand: "c.exe" } }, "with the user's choice and former name");
        });

        yield return new("L42", "Looking for the list: the first place that cannot be looked into ends it, and another server's is not taken", _ =>
        {
            const string pf = @"X:\Program Files", data = @"X:\ProgramData";
            var there = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            var asked = new List<string>();
            string? registered = null;
            bool broken = false, drive = true;
            (AppsJsonPlace, string?) Look()
            {
                asked.Clear();
                var (place, path, why) = SunshineSync.Locate(new(
                    f => f switch { Environment.SpecialFolder.ProgramFiles => pf, Environment.SpecialFolder.CommonApplicationData => data, _ => "" },
                    p => { asked.Add(p); return there.TryGetValue(p, out var t) ? t : false; },
                    app => broken ? throw new UnauthorizedAccessException("no") : app == "Apollo" ? registered : null, _ => drive));
                Check.True(place == AppsJsonPlace.Unsure == why.Length > 0, "it says why");
                Check.True(asked.All(Path.IsPathFullyQualified), "a folder this PC has not is not looked for below the current one");
                return (place, path);
            }
            string sunshine = pf + @"\Sunshine\config\apps.json", apollo = pf + @"\Apollo\config\apps.json", games = @"X:\Games\A\config\apps.json";
            Check.Equal((AppsJsonPlace.None, null), Look(), "nowhere");
            there[apollo] = true;
            Check.Equal((AppsJsonPlace.Found, apollo), Look(), "the only one");
            there[sunshine] = null;
            Check.Equal((AppsJsonPlace.Unsure, sunshine), Look(), "Sunshine's cannot be looked for: not Apollo's");
            there[sunshine] = true;
            Check.Equal((AppsJsonPlace.Found, sunshine), Look(), "the first");

            there.Clear();
            registered = @"X:\Games\A";
            Check.Equal((AppsJsonPlace.None, null), Look(), "registered, and removed since");
            drive = false;
            Check.Equal((AppsJsonPlace.Unsure, games), Look(), "registered on a drive that is not there");
            there[games] = true; drive = true;
            Check.Equal((AppsJsonPlace.Found, games), Look(), "registered");
            registered = @"relative\dir";
            Check.Equal((AppsJsonPlace.None, null), Look(), "registered nonsense");
            broken = true;
            Check.Equal((AppsJsonPlace.Unsure, null), Look(), "the registry cannot be read");
        });

        yield return new("L43", "Every reading and writing of a change is of the one file it was given", dir =>
        {
            var (path, _) = New(dir, Bytes(List));
            var paths = new HashSet<string>();
            var player = new Player { Before = n => { if (n == 1) Alter(path, d => d["turn"] = 1); }, Saw = p => paths.Add(p) };
            Check.Equal(2, SunshineSync.AddApp(path, Fresh, dir.Path, player.Access).Attempts, "attempts");
            Check.Equal(path, string.Join("|", paths), "files");
        });
    }

    // ── Pieces ────────────────────────────────────────────────────────────────

    /// <summary>The real reading and writing, with somebody else's part played: a program that changes the file before
    /// the n-th writing, a service that answers something, another owner of the file.</summary>
    private sealed class Player
    {
        public int Writes { get; private set; }
        public Action<int>? Before { get; init; }
        public Action<string>? Saw { get; init; }
        public AppsJsonWriteResult? Told { get; init; }
        public bool MayLackEnv { get; init; }
        public bool MayNotRead { get; init; }
        public AppsJsonOwner Owner { get; init; } = AppsJsonOwner.User;

        public AppsJsonAccess Access => new(
            path => { Saw?.Invoke(path); return MayNotRead ? new() { Status = AppsJsonReadStatus.Inaccessible } : AppsJsonFile.Read(path, Quick); },
            (path, bytes, hash) =>
            {
                Saw?.Invoke(path);
                Writes++;
                Before?.Invoke(Writes);
                return Told ?? AppsJsonWriter.Replace(path, bytes.Span, hash,
                    new($"StreamTweak.Tests.{Guid.NewGuid():N}", ConnectMs: 1, SendMs: 100, AnswerMs: 100, ExtraMs: 100) { OwnerOf = _ => Owner, Timing = Quick, Log = _ => { } });
            },
            _ => MayLackEnv);
    }

    private static int _folder;

    /// <summary>A folder of its own with this apps.json, or without one.</summary>
    private static (string Path, TestDir Dir) New(TestDir dir, byte[]? bytes)
    {
        var sub = new TestDir(dir.File($"{++_folder}"));
        Directory.CreateDirectory(sub.Path);
        string path = sub.File("apps.json");
        if (bytes != null) File.WriteAllBytes(path, bytes);
        return (path, sub);
    }

    private static void Alter(string path, Action<JsonObject> change)
    {
        var doc = Parse(File.ReadAllText(path));
        change(doc);
        File.WriteAllBytes(path, Bytes(doc.ToJsonString()));
    }

    private static JsonObject Parse(string text) => (JsonObject)JsonNode.Parse(text.TrimStart('\uFEFF'))!;
    private static JsonObject? App(JsonObject doc, string name) => doc["apps"]!.AsArray().OfType<JsonObject>().FirstOrDefault(a => Str(a["name"]) == name);
    private static string? Str(JsonNode? node) => (node as JsonValue)?.ToString();
    private static void Same(JsonNode? expected, JsonNode? actual, string what) =>
        Check.True(JsonNode.DeepEquals(expected, actual), $"{what}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
}
