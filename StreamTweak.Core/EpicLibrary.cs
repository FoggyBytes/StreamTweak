using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace StreamTweak
{
    /// <summary>
    /// What the Epic Games Launcher keeps on this PC: the installed games, their names and the
    /// addresses of their covers. Two launchers write it in two places.
    ///
    ///   • The rebuilt launcher (its data folder is <c>com.epicgames.eglv2</c>; read with 0.139.0 on
    ///     02/01/2027) keeps <c>installations.jsonl</c>, a log: a header line, then one line per
    ///     change, where the LAST line of an installation is the one that holds. It carries no game
    ///     name — that is in <c>cache\prod\catalog-cache.json</c>, with the pictures.
    ///   • The launcher before it kept one <c>.item</c> manifest per game and <c>catcache.bin</c>
    ///     under ProgramData. The rebuilt one never writes there, not even when it installs a game.
    ///
    /// Both are read, because a PC can have either, or the old manifests left behind by the move.
    /// The ids are the same in both (itemId = CatalogItemId, artifactId = AppName), so a game keeps
    /// its Library entry, its exclusion and its cover across the change of launcher.
    /// </summary>
    internal static class EpicLibrary
    {
        private const string Store = "Epic Games";

        /// <summary>Where to read from. Tests give their own folders.</summary>
        internal sealed record Sources(string DataDir, string LegacyDir, Func<string, string?> InstalledName)
        {
            internal string Installations => Path.Combine(DataDir, "installations.jsonl");
            internal string Catalog       => Path.Combine(DataDir, "cache", "prod", "catalog-cache.json");
            internal string Manifests     => Path.Combine(LegacyDir, "Manifests");
            internal string LegacyCatalog => Path.Combine(LegacyDir, "Catalog", "catcache.bin");
        }

        internal sealed record CatalogItem(string? Title, string? CoverUrl, string? WideUrl, bool IsGame);

        internal static Sources ThisPc()
        {
            // The launcher writes down its own data folder; the default is where it was found.
            string? dir = null;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Epic Games\EpicGamesLauncher");
                dir = key?.GetValue("AppDataPath") as string;
            }
            catch { }
            if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "com.epicgames.eglv2");
            return new(dir,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Epic", "EpicGamesLauncher", "Data"),
                WindowsName);
        }

        /// <summary>The name in Windows' installed apps: the rebuilt launcher registers each game
        /// for the current user as <c>EpicGames-&lt;artifactId&gt;</c>.</summary>
        private static string? WindowsName(string artifactId)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EpicGames-" + artifactId);
                return key?.GetValue("DisplayName") as string;
            }
            catch { return null; }
        }

        // ── Installed games ───────────────────────────────────────────────────

        internal static List<DiscoveredGame> Scan(GameLibraryScanner.ScanReport report, Sources from)
        {
            var games = new List<DiscoveredGame>();
            bool rebuilt = File.Exists(from.Installations);
            if (rebuilt)
            {
                report.Complete.Add(Store);
                try { games.AddRange(ReadInstallations(report, from)); }
                catch { report.Partial.Add(Store); }
            }

            if (Directory.Exists(from.Manifests))
            {
                report.Complete.Add(Store);
                var known = games.Select(g => g.StoreId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var game in ReadManifests(report, from.Manifests))
                    {
                        if (game.StoreId != null && known.Contains(game.StoreId)) continue;
                        // Beside the rebuilt launcher the old manifests can be leftovers that
                        // nobody updates: one whose folder is gone says nothing. LibraryPlan.Gone
                        // decides whether an entry is to go, as for any game that was not found.
                        if (rebuilt && !Directory.Exists(game.InstallDir)) continue;
                        games.Add(game);
                    }
                }
                catch { report.Partial.Add(Store); }
            }
            return games;
        }

        private static List<DiscoveredGame> ReadInstallations(GameLibraryScanner.ScanReport report, Sources from)
        {
            var last = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in ReadShared(from.Installations).Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (Str(doc.RootElement, "installationId") is { Length: > 0 } id)
                        last[id] = doc.RootElement.Clone();
                    // The header. A format newer than the one known here is still read, but what
                    // is not found in it proves nothing.
                    else if (Get(doc.RootElement, "version") is { ValueKind: JsonValueKind.Number } version
                             && version.GetRawText() != "1")
                        report.Partial.Add(Store);
                }
                // A line being written right now, or damaged: the others still count, and nothing
                // is concluded about the games that are missing.
                catch (JsonException) { report.Partial.Add(Store); }
            }

            var games = new List<DiscoveredGame>();
            if (last.Count == 0) return games;
            var catalog = ReadCatalog(from.Catalog);

            foreach (var entry in last.Values)
            {
                // A removal is one more line for the same id, marked deleted and without the folder.
                string dir = Str(entry, "dir") ?? "";
                if (dir.Length == 0 || True(entry, "deleted")) continue;
                // An add-on lives in its game's folder; Fab content is not a game.
                if (Str(entry, "parentInstallationId") is { Length: > 0 } || True(entry, "isFab")) continue;
                // A first install still downloading has no version yet. An update keeps the one
                // that is installed: the game is there.
                if (!True(entry, "complete") && string.IsNullOrEmpty(Str(entry, "version"))) continue;

                string? itemId = Str(entry, "itemId"), artifactId = Str(entry, "artifactId");
                CatalogItem? item = null;
                if (itemId != null) catalog.TryGetValue(itemId, out item);
                // Unreal Engine, tools, soundtracks.
                if (item is { IsGame: false }) continue;
                // Uninstalled, or on a drive that is not connected: LibraryPlan.Gone tells which.
                if (!Directory.Exists(dir)) continue;

                string? name = item?.Title;
                if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(artifactId))
                    name = from.InstalledName(artifactId);
                // The folder is no name ("xRESISTU4MiW" is 1000xRESIST): better none for now.
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(itemId))
                {
                    report.Partial.Add(Store);
                    continue;
                }

                games.Add(new DiscoveredGame(name.Trim(), Store, null,
                    Path.Combine(dir, Str(entry, "launchExecutable") ?? ""), itemId,
                    InstallDir: dir, LaunchId: LaunchId(Str(entry, "namespace"), itemId, artifactId)));
            }
            return games;
        }

        private static IEnumerable<DiscoveredGame> ReadManifests(GameLibraryScanner.ScanReport report, string manifestDir)
        {
            foreach (string item in Directory.GetFiles(manifestDir, "*.item"))
            {
                DiscoveredGame? game = null;
                try
                {
                    string json = File.ReadAllText(item);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("bIsApplication", out var isApp) && !isApp.GetBoolean())
                        continue;

                    if (!root.TryGetProperty("DisplayName", out var nameEl)) { report.Partial.Add(Store); continue; }
                    if (!root.TryGetProperty("LaunchExecutable", out var exeEl)) { report.Partial.Add(Store); continue; }
                    if (!root.TryGetProperty("InstallLocation", out var locEl)) { report.Partial.Add(Store); continue; }

                    string name = nameEl.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(name)) { report.Partial.Add(Store); continue; }

                    // CatalogItemId is the StoreId: the cover is looked up with it.
                    string? catalogItemId = root.TryGetProperty("CatalogItemId", out var cidEl) ? cidEl.GetString() : null;
                    string? appName       = root.TryGetProperty("AppName", out var anEl) ? anEl.GetString() : null;
                    string? nameSpace     = root.TryGetProperty("CatalogNamespace", out var nsEl) ? nsEl.GetString() : null;

                    string installLocation = locEl.GetString() ?? "";
                    string exePath = Path.Combine(installLocation, exeEl.GetString() ?? "");
                    game = new DiscoveredGame(name, Store, null, exePath, catalogItemId,
                                              InstallDir: installLocation, LaunchId: LaunchId(nameSpace, catalogItemId, appName));
                }
                catch { report.Partial.Add(Store); }

                if (game != null) yield return game;
            }
        }

        /// <summary>
        /// The id the launcher's protocol wants. Running the game's exe cannot work for most Epic
        /// titles however the launcher is started: the entitlement and Epic Online Services tokens
        /// are handed over on the command line, so a direct launch runs the intro and then exits —
        /// which is exactly what Alan Wake 2 does. Only the launcher can start it properly.
        /// The triple disambiguates editions and DLC that share a name; the bare app name is the
        /// documented fallback when the rest is missing.
        /// </summary>
        private static string? LaunchId(string? nameSpace, string? itemId, string? appName) =>
            string.IsNullOrWhiteSpace(appName) ? null
            : !string.IsNullOrWhiteSpace(nameSpace) && !string.IsNullOrWhiteSpace(itemId)
                ? $"{nameSpace}:{itemId}:{appName}"
                : appName;

        // ── Names and covers ──────────────────────────────────────────────────

        /// <summary>Cover address by catalog item id.</summary>
        internal static Dictionary<string, string> CoverUrls(Sources from) => Urls(from, item => item.CoverUrl);

        /// <summary>The landscape picture of a game, or null. ⚠️ Key art of the store: the game's
        /// title is printed in it, which is why GameArt never pairs it with a logo.</summary>
        internal static string? WideUrl(Sources from, string itemId) =>
            Urls(from, item => item.WideUrl).GetValueOrDefault(itemId);

        // From both launchers' catalogs; the rebuilt launcher's wins, being the one kept up to date.
        private static Dictionary<string, string> Urls(Sources from, Func<CatalogItem, string?> pick)
        {
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(from.LegacyCatalog))
                {
                    // Base64 of a JSON array of catalog items.
                    byte[] decoded = Convert.FromBase64String(ReadShared(from.LegacyCatalog).Trim());
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(decoded));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        foreach (var item in doc.RootElement.EnumerateArray())
                            if (Str(item, "id") is { Length: > 0 } id && pick(Read(item)) is { } url)
                                urls[id] = url;
                }
            }
            catch { }
            foreach (var (id, item) in ReadCatalog(from.Catalog))
                if (pick(item) is { } url) urls[id] = url;
            return urls;
        }

        /// <summary>The rebuilt launcher's catalog: <c>{"items":{"&lt;itemId&gt;":{"item":{…}}}}</c>.
        /// Empty when it is missing or unreadable — it is a cache, and the games do not depend on it.</summary>
        internal static Dictionary<string, CatalogItem> ReadCatalog(string path)
        {
            var catalog = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return catalog;
                using var doc = JsonDocument.Parse(ReadShared(path));
                if (Get(doc.RootElement, "items") is not { ValueKind: JsonValueKind.Object } items) return catalog;
                foreach (var entry in items.EnumerateObject())
                    if (Get(entry.Value, "item") is { ValueKind: JsonValueKind.Object } item)
                        catalog[entry.Name] = Read(item);
            }
            catch { }
            return catalog;
        }

        private static CatalogItem Read(JsonElement item) =>
            new(Str(item, "title"), Cover(item), Wide(item), IsGame(item));

        // Only an item whose categories are there and leave "games" out is known not to be one.
        private static bool IsGame(JsonElement item)
        {
            if (Get(item, "categories") is not { ValueKind: JsonValueKind.Array } categories
                || categories.GetArrayLength() == 0) return true;
            return categories.EnumerateArray().Any(c => Str(c, "path") == "games");
        }

        // The portrait box first, then the landscape one, then whatever there is.
        private static string? Cover(JsonElement item)
        {
            if (Get(item, "keyImages") is not { ValueKind: JsonValueKind.Array } images) return null;
            string? wide = null, any = null;
            foreach (var image in images.EnumerateArray())
            {
                if (Str(image, "url") is not { Length: > 0 } url) continue;
                string? type = Str(image, "type");
                if (type == "DieselGameBoxTall") return url;
                if (type == "DieselGameBox") wide ??= url;
                any ??= url;
            }
            return wide ?? any;
        }

        private static string? Wide(JsonElement item)
        {
            if (Get(item, "keyImages") is not { ValueKind: JsonValueKind.Array } images) return null;
            foreach (string type in new[] { "DieselGameBox", "DieselGameBoxWide", "OfferImageWide" })
                foreach (var image in images.EnumerateArray())
                    if (Str(image, "type") == type && Str(image, "url") is { Length: > 0 } url) return url;
            return null;
        }

        // ── Shared ────────────────────────────────────────────────────────────

        // The launcher may be running: never stand in the way of its own writes.
        private static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private static JsonElement? Get(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

        private static string? Str(JsonElement e, string name) =>
            Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

        private static bool True(JsonElement e, string name) =>
            Get(e, name) is { ValueKind: JsonValueKind.True };
    }
}
