namespace StreamTweak.Tests;

public static partial class LibraryTests
{
    private static LibraryPlan Prepare(GameLibraryState state, params DiscoveredGame[] games)
    {
        var scan = new GameLibraryScanner.ScanReport();
        scan.Games.AddRange(games);
        return LibraryPlan.Prepare(state, scan, scan.Games, _ => true);
    }

    private static IEnumerable<TestCase> Reliability()
    {
        var written = new AppsJsonEdit(AppsJsonIntent.Applied, new(AppsJsonOutcome.InPlace, AppsJsonEvidence.Direct,
            Status: AppsJsonReplaceStatus.Written, BackupPending: true));
        var unchanged = new AppsJsonEdit(AppsJsonIntent.AlreadyThere, new(AppsJsonOutcome.InPlace, AppsJsonEvidence.Direct,
            Status: AppsJsonReplaceStatus.Unchanged));
        var steam = new DiscoveredGame("One", "Steam", "42", @"X:\games\one", InstallDir: @"X:\games\one");
        var epic = new DiscoveredGame("One", "Epic Games", null, @"X:\games\two\game.exe", "id2", InstallDir: @"X:\games\two");
        yield return new("T22", "A rejected document cannot publish staged changes or restart", _ =>
        {
            var state = new GameLibraryState();
            var plan = Prepare(state, steam);
            var result = GameLibraryService.Finish(state, new(AppsJsonIntent.NotConfirmed,
                new(AppsJsonOutcome.Uncertain, AppsJsonEvidence.Timeout)), () => plan.Apply(state), "", save: () => throw new CheckFailed("saved"));
            Check.True(!result.Success && !result.CanRestart && !result.Pending, "failed");
            Check.Equal(0, state.Games.Count, "no insertion");
            Check.True(state.LastSyncUtc == null, "no timestamp");
        });
        yield return new("T23", "Stage, exclude during sync, commit to original row and report local failures", _ =>
        {
            var state = new GameLibraryState();
            Prepare(state, steam).Apply(state);
            var original = state.Games.Single();
            var plan = Prepare(state, steam with { Name = "Updated" });
            Check.Equal("One", original.Name, "unchanged until confirmation");
            original.Enabled = false;
            var result = GameLibraryService.Finish(state, written, () => plan.Apply(state), "", save: () => false);
            Check.True(ReferenceEquals(original, state.Games.Single()) && !original.Enabled, "live choice survived");
            Check.Equal("Updated", original.Name, "applied");
            Check.True(!result.Success && result.Pending && !result.CanRestart && result.Warning.Contains("backup"), "two separate problems");
            result = GameLibraryService.Finish(state, unchanged, () => { }, "", save: () => true);
            Check.True(result.CanRestart && !result.Pending && result.Warning == "", "manual add may already be present");
        });
        yield return new("B04", "A legacy title with another executable is neither removed nor launched", dir =>
        {
            string path = dir.File("apps.json");
            string original = """{"env":{},"apps":[{"_streamtweak_managed":true,"name":"One","cmd":"\"X:\\other.exe\""}]}""";
            File.WriteAllText(path, original);
            var entry = new GameLibraryEntry { Name = "One", Store = "Manual", IsManual = true, ExePath = @"X:\mine.exe" };
            var access = new AppsJsonAccess(AppsJsonFile.Read, (_, _, _) => throw new CheckFailed("write"), _ => false);
            var result = SunshineSync.RemoveApp(path, entry.ToLaunchGame(), null, access);
            Check.Equal(AppsJsonIntent.Ambiguous, result.Intent, "ownership");
            Check.Equal(0, SunshineSync.ReadCommands(path, new() { Games = [entry] }).Count, "command not offered");
            Check.Equal(original, File.ReadAllText(path), "unchanged");
        });
        yield return new("B05", "A persisted identity outranks a matching title from another store", dir =>
        {
            string path = dir.File("apps.json");
            File.WriteAllText(path, """{"env":{},"apps":[]}""");
            var access = new AppsJsonAccess(AppsJsonFile.Read, (file, bytes, hash) =>
            {
                Check.Equal(hash, AppsJsonFile.Read(file).Hash, "correct source");
                File.WriteAllBytes(file, bytes.Span);
                return written.Write!;
            }, _ => false);
            Check.True(SunshineSync.AddApp(path, epic, dir.Path, access).Confirmed, "added");
            var other = epic with { StoreId = "id3" };
            Check.True(!SunshineSync.RemoveApp(path, other, null, access).Confirmed, "not the same game");
            Check.True(SunshineSync.RemoveApp(path, epic with { Name = "New" }, null, access).Confirmed, "found by ID");
        });
        yield return new("A07", "The final verification detects lost metadata before calling the writer", dir =>
        {
            string path = dir.File("apps.json");
            string original = """{"env":{},"apps":[],"metadata":17}""";
            File.WriteAllText(path, original);
            var access = new AppsJsonAccess(AppsJsonFile.Read, (_, _, _) => throw new CheckFailed("unverified write"), _ => false)
            {
                Encode = (text, bom) => AppsJsonFile.Encode(text.Replace("metadata", "changed"), bom)
            };
            var result = SunshineSync.AddApp(path, epic, dir.Path, access);
            Check.Equal(AppsJsonIntent.NotUsable, result.Intent, "second check");
            Check.Equal(original, File.ReadAllText(path), "no side effects");
        });
        yield return new("B06", "10.6.2 null Steam ID still identifies the actual manual program", dir =>
        {
            string path = dir.File("apps.json");
            var state = new GameLibraryState { Games = [new() { Name = "Tool", Store = "Manual", IsManual = true, ExePath = @"X:\app.exe" }] };
            File.WriteAllText(path, """{"env":{},"apps":[{"_steam_appid":null,"_streamtweak_managed":true,"name":"Tool","cmd":"\"X:\\app.exe\"","uuid":"original","prep-cmd":[{"do":"keep"}]}]}""");
            var access = new AppsJsonAccess(AppsJsonFile.Read, (file, bytes, hash) =>
            {
                Check.Equal(hash, AppsJsonFile.Read(file).Hash, "correct source");
                File.WriteAllBytes(file, bytes.Span);
                return written.Write!;
            }, _ => false);
            var app = state.Games.Single().ToLaunchGame();
            Check.Equal(1, SunshineSync.ReadCommands(path, state).Count, "legacy command");
            var edit = SunshineSync.UpdateAppLook(path, app, "Now", null, null, access);
            Check.True(edit.Confirmed && edit.Added == 0, "rename confirmed");
            var row = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["apps"]!.AsArray().Single()!;
            Check.Equal("original", row["uuid"]!.GetValue<string>(), "same uuid");
            Check.Equal("keep", row["prep-cmd"]![0]!["do"]!.GetValue<string>(), "prep-cmd");
            Check.True(SunshineSync.RemoveApp(path, app with { Name = "Now" }, null, access).Confirmed, "remove");
        });
        yield return new("B07", "10.6.2 store homonyms migrate through plan, writer and local state twice without an orphan", dir =>
        {
            string path = dir.File("apps.json");
            File.WriteAllText(path, """{"env":{},"apps":[{"_steam_appid":null,"_streamtweak_managed":true,"name":"One","cmd":"\"X:\\games\\two\\game.exe\"","uuid":"original","prep-cmd":[{"do":"keep"}]}]}""");
            var state = new GameLibraryState();
            var gog = epic with { Store = "GOG", StoreId = "88", ExePath = @"X:\gog\game.exe", InstallDir = @"X:\gog" };
            foreach (var game in new[] { gog, epic })
            {
                var old = new GameLibraryEntry { Name = game.Name };
                old.Refresh(game);
                state.Games.Add(old);
            }
            var access = new AppsJsonAccess(AppsJsonFile.Read, (file, bytes, hash) => AppsJsonWriter.Replace(file, bytes.Span, hash,
                AppsJsonWriter.Link.Default with { OwnerOf = _ => AppsJsonOwner.User, Log = _ => { } }), _ => false);
            var first = Prepare(state, gog, epic);
            var edit = SunshineSync.Sync(path, first.Items(), dir.Path, access);
            Check.True(edit.Confirmed && edit.Added == 1, "one migrated and one added");
            Check.True(GameLibraryService.Finish(state, edit, () => first.Apply(state), "", save: () => true).CanRestart, "committed");
            byte[] after = File.ReadAllBytes(path);
            var second = Prepare(state, epic, gog);
            edit = SunshineSync.Sync(path, second.Items(), dir.Path, access);
            Check.Equal(AppsJsonIntent.AlreadyThere, edit.Intent, "second sync");
            Check.Same(after, File.ReadAllBytes(path), "unchanged bytes");
            var apps = System.Text.Json.Nodes.JsonNode.Parse(after)!["apps"]!.AsArray();
            Check.Equal(2, apps.Count, "no orphan");
            Check.Equal("original", apps[0]!["uuid"]!.GetValue<string>(), "preserved");
            Check.Equal(state.Games.Single(e => e.Store == epic.Store).Name, apps[0]!["name"]!.GetValue<string>(), "matched by command");
            state.Games.Single(e => e.Store == epic.Store).Enabled = false;
            edit = SunshineSync.Sync(path, Prepare(state, gog).Items(), dir.Path, access);
            Check.True(edit.Confirmed && edit.Removed == 1, "exclude while source offline");
            Check.True(!File.ReadAllText(path).Contains("original"), "only the excluded entry left");
        });
        yield return new("B08", "An identical legacy manual duplicate and an absent server entry are recoverable", dir =>
        {
            var game = new GameLibraryEntry { Name = "Tool", IsManual = true, Store = "Manual", ExePath = @"X:\a.exe" };
            var state = new GameLibraryState { Games = [game, game.Copy()] };
            var plan = Prepare(state);
            Check.Equal(1, plan.Rows.Count, "identical duplicate");
            plan.Apply(state);
            var result = GameLibraryService.RemoveLocal(state, game, "missing", () => false);
            Check.True(!result.Success && state.Games.Count == 1, "local failure");
            result = GameLibraryService.RemoveLocal(state, game, "missing", () => true);
            Check.True(result.Success && !result.Pending && !result.CanRestart && state.Games.Count == 0, "local only");
            string path = dir.File("apps.json");
            File.WriteAllText(path, """{"env":{},"apps":[{"_steam_appid":null,"_streamtweak_managed":true,"name":"Tool","cmd":"\"X:\\a.exe\""}]}""");
            var access = new AppsJsonAccess(AppsJsonFile.Read, (_, bytes, _) =>
            {
                Check.Same(File.ReadAllBytes(path), bytes.ToArray(), "not re-added");
                return unchanged.Write!;
            }, _ => false);
            Check.Equal(AppsJsonIntent.AlreadyThere, SunshineSync.AddApp(path, game.ToLaunchGame(), dir.Path, access, true).Intent, "reconnected");
        });
        yield return new("C03", "A missing EA identifier never re-enables an installation with a different executable", _ =>
        {
            var state = new GameLibraryState();
            var ea = epic with { Store = "EA App" };
            Prepare(state, ea).Apply(state);
            state.Games.Single().Enabled = false;
            Prepare(state, ea with { ExePath = @"X:\games\two\other.exe", StoreId = null }).Apply(state);
            Check.True(!state.Games.Single().Enabled && state.Games.Single().StoreId == ea.StoreId, "one game, same preferences and ID");
        });
        yield return new("C04", "A readable Steam library with saves but without the game manifest", dir =>
        {
            var scan = new GameLibraryScanner.ScanReport();
            string common = dir.File("common"), game = Path.Combine(common, "One");
            Directory.CreateDirectory(game);
            scan.Library(common);
            scan.SteamLibraries.Add(common);
            scan.Complete.Add("Steam");
            var old = new GameLibraryEntry { InstallDir = game, SteamAppId = "42", Store = "Steam" };
            Check.True(LibraryPlan.Gone(old, scan), "only saves left");
            File.WriteAllText(dir.File("appmanifest_42.acf"), "unreadable");
            Check.True(!LibraryPlan.Gone(old, scan), "existing broken manifest counts as uncertain");
        });
        yield return new("D03", "One broken Xbox package does not hide the rest", _ =>
        {
            var scan = new GameLibraryScanner.ScanReport();
            var names = GameLibraryScanner.XboxPackages(scan, () => GameLibraryScanner.ReadablePackages(new[] { 1, 2, 3 },
                n => n == 2 ? throw new IOException() : ("game_" + n, "Title " + n), scan));
            Check.True(names.Count == 2 && names.ContainsKey("game_3") && scan.Partial.Contains("Xbox"), "continue enumeration");
            var plan = Prepare(new(), new DiscoveredGame("One", "Xbox", null, @"X:\Game", "Game!App"));
            Check.Equal(0, plan.Rows.Count, "not launchable without publisher");
        });
        yield return new("B09", "Two 10.6.2 emulator profiles share a path and keep distinct server identities", dir =>
        {
            string path = dir.File("apps.json");
            var one = new GameLibraryEntry { Name = "First", IsManual = true, Store = "Manual", ExePath = @"X:\emu.exe",
                LaunchChoice = GameLibraryEntry.ChoiceCustom, CustomCommand = "emu.exe first" };
            var two = one.Copy();
            two.Name = "Second";
            two.CustomCommand = "emu.exe second";
            var state = new GameLibraryState { Games = [one, two] };
            Check.True(!GameLibraryService.IsLocalDuplicate(state, one), "removal must reach the server");
            var access = new AppsJsonAccess(AppsJsonFile.Read, (file, bytes, hash) => AppsJsonWriter.Replace(file, bytes.Span, hash,
                AppsJsonWriter.Link.Default with { OwnerOf = _ => AppsJsonOwner.User, Log = _ => { } }), _ => false);
            const string original = """{"env":{},"apps":[{"_steam_appid":null,"_streamtweak_managed":true,"name":"First","cmd":"emu.exe first","uuid":"A"},{"_steam_appid":null,"_streamtweak_managed":true,"name":"Second","cmd":"emu.exe second","uuid":"B"}]}""";
            File.WriteAllText(path, original);
            Check.Equal(1, SunshineSync.RemoveApp(path, one.ToLaunchGame(), null, access).Removed, "before migration");
            Check.True(!File.ReadAllText(path).Contains("First") && File.ReadAllText(path).Contains("Second"), "only the right profile");
            File.WriteAllText(path, original);
            var plan = Prepare(state);
            var edit = SunshineSync.Sync(path, plan.Items(), dir.Path, access);
            Check.True(edit.Confirmed && edit.Added == 0 && edit.Removed == 0, "migrated");
            plan.Apply(state);
            string local = dir.File("library.json");
            Check.True(state.SaveTo(local), "saved");
            state = GameLibraryState.Load(local);
            Check.Equal(2, state.Games.Select(e => LibraryPlan.Key(e.ToLaunchGame())).Distinct().Count(), "stable identities");
            Check.Equal(AppsJsonIntent.AlreadyThere, SunshineSync.Sync(path, Prepare(state).Items(), dir.Path, access).Intent, "no churn");
            Check.Equal(1, SunshineSync.RemoveApp(path, state.Games[1].ToLaunchGame(), null, access).Removed, "after migration");
            var left = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["apps"]!.AsArray().Single()!;
            Check.Equal("A", left["uuid"]!.GetValue<string>(), "only first survived");
        });
        yield return new("B10", "Do not forget the original title of an ambiguous legacy entry", dir =>
        {
            string path = dir.File("apps.json");
            File.WriteAllText(path, """{"env":{},"apps":[{"_streamtweak_managed":true,"name":"Old","cmd":"something else"}]}""");
            var access = new AppsJsonAccess(AppsJsonFile.Read, (_, _, _) => throw new CheckFailed("write"), _ => false);
            var result = SunshineSync.Sync(path, [new(epic, true, "Old")], dir.Path, access);
            Check.Equal(AppsJsonIntent.Ambiguous, result.Intent, "rename blocked");
        });
        yield return new("B02", "Same program and same title are different refusals", _ =>
        {
            var state = new GameLibraryState { Games = [new() { Name = "One", IsManual = true, ExePath = @"X:\app.exe" }] };
            Check.True(GameLibraryService.Duplicate(state, @"x:\game\..\APP.exe", "Other") is { NeedsName: false }, "same program");
            Check.True(GameLibraryService.Duplicate(state, @"X:\other.exe", "one") is { NeedsName: true }, "distinct title needed");
            Check.True(GameLibraryService.Duplicate(state, @"X:\other.exe", "Two") == null, "distinct title and path");
        });
        yield return new("B03", "Store homonyms remain distinct and stable when discovery order changes", _ =>
        {
            var state = new GameLibraryState();
            Prepare(state, steam, epic).Apply(state);
            var names = state.Games.Select(e => e.Name).ToArray();
            Check.Equal(2, names.Distinct().Count(), "unique names");
            state.Games.Single(g => g.Store == "Steam").Enabled = false;
            Prepare(state, epic, steam).Apply(state);
            Check.True(names.SequenceEqual(state.Games.Select(e => e.Name)), "stable");
            Check.True(state.Games.Single(g => g.Store == "Epic Games").Enabled, "no transfer");
        });
        yield return new("C01", "Incomplete source, missing library, verified uninstall and reinstall", dir =>
        {
            var state = new GameLibraryState();
            string folder = dir.File("One");
            var game = steam with { InstallDir = folder, ExePath = folder };
            Prepare(state, game).Apply(state);
            var first = state.Games.Single();
            first.Enabled = false;
            first.LaunchChoice = GameLibraryEntry.ChoiceCustom;
            first.CustomCommand = "local choice";
            var scan = new GameLibraryScanner.ScanReport();
            scan.Read("Steam", s => { s.Complete.Add("Steam"); throw new IOException(); });
            scan.Library(dir.Path);
            var plan = LibraryPlan.Prepare(state, scan, []);
            Check.True(!plan.Rows.Single().Item.Listed && !plan.Rows.Single().Retire, "excluded, not retired after an error");
            scan.Partial.Clear();
            scan.Complete.Add("Steam");
            scan.Libraries.Clear();
            Check.True(!LibraryPlan.Gone(first, scan), "unlisted library");
            scan.Library(dir.Path);
            LibraryPlan.Prepare(state, scan, []).Apply(state);
            Check.Equal(0, state.Games.Count, "last removed");
            Check.Equal(1, state.Retired.Count, "choices kept");
            string file = dir.File("state.json");
            Check.True(state.SaveTo(file), "isolated persistence");
            state = GameLibraryState.Load(file);
            Prepare(state, epic).Apply(state);
            Check.True(state.Games.Single().Enabled, "different game");
            Prepare(state, steam, epic).Apply(state);
            var restored = state.Games.Single(e => e.SteamAppId == "42");
            Check.True(!restored.Enabled && restored.CustomCommand == "local choice" && state.Retired.Count == 0, "restored by ID");
        });
        yield return new("C02", "Do not replace an unreadable local state with an empty library", dir =>
        {
            string file = dir.File("state.json");
            File.WriteAllText(file, "{broken");
            var state = GameLibraryState.Load(file);
            Check.True(state.LoadFailed && !state.SaveTo(file), "save refused");
            Check.Equal("{broken", File.ReadAllText(file), "unchanged");
        });
        yield return new("D01", "A failed Xbox lookup is retried and a complete ID never regresses", _ =>
        {
            var scan = new GameLibraryScanner.ScanReport();
            Check.Equal(0, GameLibraryScanner.XboxPackages(scan, () => throw new IOException()).Count, "failure");
            Check.Equal(1, GameLibraryScanner.XboxPackages(new(), () => [("Game_publisher", "One")]).Count, "retry");
            var state = new GameLibraryState();
            var game = new DiscoveredGame("One", "Xbox", null, @"X:\Game", "Game_publisher!App");
            Prepare(state, game).Apply(state);
            state.Games.Single().Enabled = false;
            var plan = Prepare(state, game with { StoreId = "Game!App" });
            Check.True(!plan.Rows.Single().Item.Listed, "exclude still applies to the complete ID");
            plan.Apply(state);
            Check.Equal(game.StoreId, state.Games.Single().StoreId, "locally unchanged");
            Check.True(!state.Games.Single().Enabled, "choice");
            Check.True(!LibraryPlan.XboxMatch(game.StoreId, "Game_other!App"), "different publisher");
            Check.True(!LibraryPlan.XboxMatch(game.StoreId, "Game!Other"), "different app");
        });
        yield return new("D02", "A manual-only library still has a sync plan", _ =>
        {
            var state = new GameLibraryState { Games = [new() { IsManual = true, Name = "Manual", Store = "Manual", ExePath = @"X:\app.exe" }] };
            var plan = Prepare(state);
            Check.True(plan.Rows.Single().Item.Listed && !plan.Rows.Single().Preserve, "manual only");
        });
    }
}
