using System.Text;

namespace StreamTweak.Tests;

/// <summary>The Epic games of both launchers, read from synthetic files: never this PC's own.</summary>
public static class EpicLibraryTests
{
    private const string Header = """{"version":1,"writtenAt":"2027-01-02T12:02:10Z","entries":0}""";

    private sealed class Pc(TestDir dir)
    {
        public readonly EpicLibrary.Sources From = new(dir.File("eglv2"), dir.File("legacy"),
            id => id == "app-win" ? "Name From Windows" : null);

        public string Game(string name)
        {
            string path = Path.Combine(dir.File("games"), name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Log(params string[] lines) => Write(From.Installations, string.Join("\n", lines) + "\n");

        public void Catalog(params string[] items) => Write(From.Catalog,
            "{\"items\":{" + string.Join(",", items) + "},\"schemaVersion\":1,\"locale\":\"en-US\"}");

        public void Manifest(string id, string name, string folder) => Write(Path.Combine(From.Manifests, id + ".item"),
            $$"""{"bIsApplication":true,"DisplayName":"{{name}}","LaunchExecutable":"g.exe","InstallLocation":{{Json(folder)}},"CatalogItemId":"{{id}}","AppName":"app-{{id}}","CatalogNamespace":"ns"}""");

        public GameLibraryScanner.ScanReport Scan()
        {
            var report = new GameLibraryScanner.ScanReport();
            report.Read("Epic Games", r => EpicLibrary.Scan(r, From));
            return report;
        }

        public static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    // The line as launcher 0.139.0 writes it.
    private static string Line(string id, string folder, bool complete = true, string? version = "1.0", string more = "") =>
        $$"""{"installationId":"I-{{id}}","complete":{{(complete ? "true" : "false")}},"dir":{{Json(folder)}},"platform":"Windows","namespace":"ns","itemId":"{{id}}","artifactId":"app-{{id}}",{{(version == null ? "" : $"\"version\":\"{version}\",")}}"tags":[""],{{more}}"sidecar":{"revision":0},"launchCommand":"","launchExecutable":"g.exe","writtenAt":"2027-01-02T12:02:45Z"}""";

    private static string Item(string id, string title, string categories = "games,applications", string images = "") =>
        $$"""
        "{{id}}":{"item":{"id":"{{id}}","title":"{{title}}","keyImages":[{{images}}],"categories":[{{string.Join(",", categories.Split(',').Select(c => $$"""{"path":"{{c}}"}"""))}}]},"expiresAt":1,"cachedAt":1}
        """;

    private static string Image(string type, string url) => $$"""{"type":"{{type}}","url":"{{url}}"}""";

    private static string Names(GameLibraryScanner.ScanReport scan) =>
        string.Join(", ", scan.Games.Select(g => g.Name).OrderBy(n => n, StringComparer.Ordinal));

    public static IEnumerable<TestCase> Cases()
    {
        yield return new("E01", "Rebuilt launcher: one game, with its name, folder, ids and launch link", dir =>
        {
            var pc = new Pc(dir);
            string folder = pc.Game("xRESISTU4MiW");
            pc.Log(Header, Line("a", folder, complete: false, version: null), Line("a", folder));
            pc.Catalog(Item("a", "1000xRESIST"));
            var scan = pc.Scan();
            var game = scan.Games.Single();
            Check.Equal("1000xRESIST", game.Name, "name from the catalog");
            Check.Equal("a", game.StoreId, "store id");
            Check.Equal(folder, game.InstallDir, "folder");
            Check.Equal(Path.Combine(folder, "g.exe"), game.ExePath, "exe");
            Check.Equal("com.epicgames.launcher://apps/ns:a:app-a?action=launch&silent=true",
                SunshineSync.StoreLaunchUri(game.Store, game.LaunchId), "launch link");
            Check.True(scan.Complete.Contains("Epic Games") && scan.Partial.Count == 0, "a complete answer");
        });
        yield return new("E02", "The last line of an installation holds; a removed game is not listed", dir =>
        {
            var pc = new Pc(dir);
            string moved = pc.Game("new"), left = pc.Game("left");
            pc.Log(Header, Line("a", pc.Game("old")), Line("b", left), Line("c", left), Line("a", moved),
                """{"installationId":"I-b","deleted":true,"writtenAt":"2027-01-02T13:00:00Z"}""",
                """{"installationId":"I-c","writtenAt":"2027-01-02T13:00:00Z"}""");
            pc.Catalog(Item("a", "Moved"), Item("b", "Removed"), Item("c", "Removed too"));
            var scan = pc.Scan();
            Check.Equal("Moved", Names(scan), "games");
            Check.Equal(moved, scan.Games.Single().InstallDir, "latest folder");
        });
        yield return new("E03", "Add-ons, Fab, engines and first downloads are no games; an update still is", dir =>
        {
            var pc = new Pc(dir);
            string f = pc.Game("g");
            pc.Log(Header, Line("dlc", f, more: "\"parentInstallationId\":\"I-a\","), Line("fab", f, more: "\"isFab\":true,"),
                Line("ue", f), Line("new", f, complete: false, version: null), Line("upd", f, complete: false));
            pc.Catalog(Item("dlc", "DLC"), Item("fab", "Fab"), Item("ue", "Unreal Engine", "engines,engines/ue5"),
                Item("new", "Downloading"), Item("upd", "Updating"));
            Check.Equal("Updating", Names(pc.Scan()), "games");
        });
        yield return new("E04", "Without the catalog the name comes from Windows; without either the game waits", dir =>
        {
            var pc = new Pc(dir);
            pc.Log(Header, Line("win", pc.Game("w")));
            Check.Equal("Name From Windows", Names(pc.Scan()), "Windows' installed apps");
            Pc.Write(pc.From.Catalog, "{\"items\":{\"win\"");
            Check.Equal("Name From Windows", Names(pc.Scan()), "damaged catalog");
            pc.Log(Header, Line("win", pc.Game("w")), Line("zzz", pc.Game("xRESISTU4MiW")));
            var scan = pc.Scan();
            Check.Equal("Name From Windows", Names(scan), "the folder is never the name");
            Check.True(scan.Partial.Contains("Epic Games") && !scan.Complete.Contains("Epic Games"), "said to be incomplete");
        });
        yield return new("E05", "A torn line or a newer format hides no other game and proves nothing missing", dir =>
        {
            var pc = new Pc(dir);
            string f = pc.Game("a");
            pc.Catalog(Item("a", "Here"));
            pc.Log(Header, Line("a", f), Line("b", f)[..40]);
            var scan = pc.Scan();
            Check.True(Names(scan) == "Here" && !scan.Complete.Contains("Epic Games"), "torn line");
            pc.Log(Header.Replace("\"version\":1", "\"version\":2"), Line("a", f));
            scan = pc.Scan();
            Check.True(Names(scan) == "Here" && !scan.Complete.Contains("Epic Games"), "newer format");
        });
        yield return new("E06", "The log is read while the launcher holds it open for writing", dir =>
        {
            var pc = new Pc(dir);
            pc.Log(Header, Line("a", pc.Game("a")));
            pc.Catalog(Item("a", "Here"));
            using var held = new FileStream(pc.From.Installations, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            Check.Equal("Here", Names(pc.Scan()), "games");
        });
        yield return new("E07", "Previous launcher alone: its manifests are read as before", dir =>
        {
            var pc = new Pc(dir);
            string folder = pc.Game("old");
            pc.Manifest("a", "Alan Wake 2", folder);
            var scan = pc.Scan();
            var game = scan.Games.Single();
            Check.Equal(("Alan Wake 2", "a", "ns:a:app-a", Path.Combine(folder, "g.exe")),
                (game.Name, game.StoreId!, game.LaunchId!, game.ExePath), "game");
            Check.True(scan.Complete.Contains("Epic Games"), "complete");
        });
        yield return new("E08", "Both launchers: no doubles, and a leftover manifest brings nothing back", dir =>
        {
            var pc = new Pc(dir);
            string both = pc.Game("both"), old = pc.Game("old");
            pc.Log(Header, Line("a", both));
            pc.Catalog(Item("a", "In both"));
            pc.Manifest("a", "In both (old)", both);
            pc.Manifest("b", "Only old", old);
            pc.Manifest("c", "Uninstalled", dir.File("games\\gone"));
            Check.Equal("In both, Only old", Names(pc.Scan()), "games");
        });
        yield return new("E09", "No Epic launcher at all: no games, and no claim that they are gone", dir =>
        {
            var scan = new Pc(dir).Scan();
            Check.True(scan.Games.Count == 0 && scan.Complete.Count == 0 && scan.Partial.Count == 0, "nothing said");
        });
        yield return new("E10", "Across the change of launcher a game keeps its entry and its exclusion", dir =>
        {
            var pc = new Pc(dir);
            string folder = pc.Game("g");
            pc.Manifest("a", "Game", folder);
            var state = new GameLibraryState();
            Sync(state, pc.Scan());
            var entry = state.Games.Single();
            entry.Enabled = false;

            Directory.Delete(pc.From.LegacyDir, recursive: true);
            pc.Log(Header, Line("a", folder));
            pc.Catalog(Item("a", "Game"));
            Sync(state, pc.Scan());
            Check.True(ReferenceEquals(entry, state.Games.Single()), "same entry");
            Check.True(!entry.Enabled && entry.LaunchId == "ns:a:app-a", "choice and launch id kept");
        });
        yield return new("E11", "Uninstalled leaves the Library; on a missing drive it stays", dir =>
        {
            var pc = new Pc(dir);
            string folder = pc.Game("g"), stays = pc.Game("stays");
            pc.Log(Header, Line("a", folder), Line("b", stays));
            pc.Catalog(Item("a", "Gone"), Item("b", "Stays"));
            var state = new GameLibraryState();
            Sync(state, pc.Scan());
            state.Games.Add(new GameLibraryEntry { Name = "Offline", Store = "Epic Games", StoreId = "off",
                InstallDir = dir.File("drive\\not\\here"), ExePath = dir.File("drive\\not\\here\\g.exe") });

            Directory.Delete(folder);
            pc.Log(Header, Line("a", folder), Line("b", stays),
                """{"installationId":"I-a","deleted":true,"writtenAt":"2027-01-02T13:00:00Z"}""");
            Sync(state, pc.Scan());
            Check.Equal("Offline, Stays", string.Join(", ", state.Games.Select(g => g.Name).Order()), "library");
        });
        yield return new("E12", "Covers: the portrait picture, from the rebuilt launcher before the previous one", dir =>
        {
            var pc = new Pc(dir);
            pc.Catalog(
                Item("a", "A", images: Image("DieselGameBox", "https://x/wide.jpg") + "," + Image("DieselGameBoxTall", "https://x/tall.jpg")),
                Item("b", "B", images: Image("Thumbnail", "https://x/thumb.jpg") + "," + Image("DieselGameBox", "https://x/wide-b.jpg")),
                Item("c", "C"));
            Pc.Write(pc.From.LegacyCatalog, Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "[" + $$"""{"id":"a","keyImages":[{{Image("DieselGameBoxTall", "https://x/old-a.jpg")}}]},{"id":"d","keyImages":[{{Image("DieselGameBoxTall", "https://x/old-d.jpg")}}]}""" + "]")));
            var urls = EpicLibrary.CoverUrls(pc.From);
            Check.Equal("https://x/tall.jpg", urls["a"], "portrait, up to date");
            Check.Equal("https://x/wide-b.jpg", urls["b"], "landscape box before a thumbnail");
            Check.True(!urls.ContainsKey("c"), "no picture, no address");
            Check.Equal("https://x/old-d.jpg", urls["d"], "previous launcher's catalog still read");
        });
        yield return new("E13", "Wallpaper: the landscape picture, and no address when there is none", dir =>
        {
            var pc = new Pc(dir);
            pc.Catalog(
                Item("a", "A", images: Image("DieselGameBoxTall", "https://x/tall.jpg") + "," + Image("DieselGameBoxWide", "https://x/w.jpg") + "," + Image("DieselGameBox", "https://x/box.jpg")),
                Item("b", "B", images: Image("DieselGameBoxTall", "https://x/tall.jpg") + "," + Image("DieselGameBoxLogo", "https://x/logo.png")));
            Check.Equal("https://x/box.jpg", EpicLibrary.WideUrl(pc.From, "a"), "landscape box");
            Check.Equal(null, EpicLibrary.WideUrl(pc.From, "b"), "a portrait or a logo is no wallpaper");
            Check.Equal(null, EpicLibrary.WideUrl(pc.From, "zzz"), "unknown game");
        });
        yield return new("E14", "Epic's wallpaper never goes out with a logo; Steam's still does", _ =>
        {
            string Logo(string source) => System.Text.Json.Nodes.JsonNode.Parse(
                GameArt.Reply(new("https://x/h.jpg", "https://x/l.png", source, DateTime.UtcNow)))!["logo"]!.GetValue<string>();
            Check.Equal("", Logo("epic"), "epic");
            Check.Equal("https://x/l.png", Logo("steam"), "steam");
        });
    }

    private static void Sync(GameLibraryState state, GameLibraryScanner.ScanReport scan) =>
        LibraryPlan.Prepare(state, scan, scan.Games).Apply(state);
}
