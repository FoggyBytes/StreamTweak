using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace StreamTweak
{
    /// <summary>
    /// A game's wallpaper and logo for StreamLight 9.0.0's Home (10.5.0, verb GAMEART).
    ///
    /// The host knows what the client cannot: which store a game came from and its id there. So it
    /// looks the pictures up and hands back their ADDRESSES, already checked to answer with an
    /// image — never the pictures themselves (the bridge carries lines, and the client keeps its
    /// own cache). Read on 23/11/2026, the sources that answer without a key:
    ///   • Steam — IStoreBrowseService/GetItems: <c>library_hero_2x</c> (3840 × 1240) under a hashed
    ///     name in <c>assets</c>; the LOGO is not listed there. ⚠️ 04/12/2026 (Marcello: «vedo loghi di
    ///     pochi giochi»): the old unhashed <c>logo_2x.png</c> / <c>logo.png</c> only answer for older
    ///     games — newer ones keep the logo under a hash of its own (<c>apps/&lt;id&gt;/&lt;hash&gt;/logo.png</c>),
    ///     which only Steam's app info carries. Steam on this PC keeps it in its library cache
    ///     (<c>appcache/librarycache/&lt;id&gt;/&lt;hash&gt;/logo.png</c>): the hash is read from there, for the
    ///     games of this PC's Steam library, and the CDN's address is what is handed out, as before.
    ///   • any other store — Steam's store search by the game's exact name, first: the same game on
    ///     Steam has the picture made for exactly this layout, logo included.
    ///   • GOG — api.gog.com <c>images.background</c> (2560 px wide) as the wallpaper. NO logo:
    ///     ⚠️ gamesdb.gog.com's <c>game.logo</c> is not transparent — measured on 26/11/2026, seven
    ///     games out of seven are a 1600 × 740 banner with its background and 0 % transparent
    ///     pixels (The Witcher 3 showed it on Home as a second cover). Logos come from Steam only.
    ///   • Xbox — displaycatalog by package family name: <c>SuperHeroArt</c> (3840). No logo: its
    ///     <c>Logo</c> purpose is the Store's square icon (≤ 300 px, often a JPEG), not a wordmark.
    ///   • Epic — only for a game Steam's search answered it does not have (02/01/2027, Marcello's
    ///     choice on the pictures themselves): the landscape picture of the launcher's own catalog
    ///     on this PC (<see cref="EpicLibrary"/>), as it is. ⚠️ The title is printed in it, so NEVER
    ///     a logo beside it, here or in StreamLight, which tells it by the source "epic".
    /// Ubisoft, Battle.net and EA answer only through Steam's search.
    ///
    /// Results are kept in gameart.json for a week (an empty one for a day), so a client asking
    /// for the focused game and its neighbours costs the stores one lookup per game per week.
    /// </summary>
    public static class GameArt
    {
        public sealed record Art(string Hero, string Logo, string Source, DateTime FetchedUtc);

        private static readonly HttpClient _http = CreateClient();
        private static readonly TimeSpan Fresh = TimeSpan.FromDays(7);
        private static readonly TimeSpan FreshEmpty = TimeSpan.FromDays(1);
        // A Steam answer without a logo cached before the local library cache was read (04/12/2026)
        // is looked up again once — it may have one now.
        private static readonly DateTime LogoFromLibraryCacheSince = new(2026, 12, 4, 17, 0, 0, DateTimeKind.Utc);
        private const string SteamCdn = "https://shared.fastly.steamstatic.com/store_item_assets/";

        private static readonly string CachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StreamTweak", "gameart.json");

        private static readonly object _lock = new();
        private static Dictionary<string, Art>? _cache;
        private static readonly Dictionary<string, Task<Art>> _running = new();

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("StreamTweak");
            return c;
        }

        /// <summary>The GAMEART reply for a game of the library or of the server's own list
        /// (<see cref="SunshineSync.FindServerGame"/>), or for none (in neither). Waits up
        /// to <paramref name="wait"/> for a lookup; past that the reply says "pending" and the
        /// lookup goes on, so the client's next ask finds it done.</summary>
        public static async Task<string> AnswerAsync(GameLibraryEntry? game, TimeSpan wait)
        {
            if (game == null)
                return new JsonObject { ["v"] = 1, ["known"] = false }.ToJsonString();

            string key = KeyOf(game);
            Task<Art> task;
            lock (_lock)
            {
                var cache = Cache();
                if (cache.TryGetValue(key, out var hit)
                    && DateTime.UtcNow - hit.FetchedUtc < (hit.Hero.Length > 0 || hit.Logo.Length > 0 ? Fresh : FreshEmpty)
                    && !(hit.Logo.Length == 0 && hit.Source == "steam" && hit.FetchedUtc < LogoFromLibraryCacheSince))
                    return Reply(hit);
                if (!_running.TryGetValue(key, out task!))
                {
                    var g = game;
                    task = Task.Run(() => LookupAndKeepAsync(key, g));
                    _running[key] = task;
                }
            }

            if (await Task.WhenAny(task, Task.Delay(wait)) == task)
                return Reply(await task);
            return new JsonObject { ["v"] = 1, ["known"] = true, ["pending"] = true }.ToJsonString();
        }

        internal static string Reply(Art a) => new JsonObject
        {
            ["v"] = 1, ["known"] = true,
            // A GOG answer cached before the 26/11/2026 review carries gamesdb's "logo", which is
            // the opaque 1600 × 740 banner, not a logo: it is never handed out. Epic's picture has
            // the title printed in it.
            ["hero"] = a.Hero, ["logo"] = a.Source is "gog" or "epic" ? "" : a.Logo, ["source"] = a.Source,
        }.ToJsonString();

        // Store + id when there is one, so a renamed game keeps its pictures; the name otherwise.
        private static string KeyOf(GameLibraryEntry g) =>
            g.Store == "Steam" && !string.IsNullOrEmpty(g.SteamAppId) ? "steam:" + g.SteamAppId
            : !string.IsNullOrEmpty(g.StoreId) ? g.Store.ToLowerInvariant() + ":" + g.StoreId
            : "name:" + g.Name.Trim().ToLowerInvariant();

        private static async Task<Art> LookupAndKeepAsync(string key, GameLibraryEntry g)
        {
            Art art;
            try { art = await LookupAsync(g); }
            catch (Exception ex)
            {
                DebugLogger.Log($"GameArt: lookup for '{g.Name}' failed — {ex.Message}");
                art = new Art("", "", "", DateTime.UtcNow);
            }
            DebugLogger.Log($"GameArt: '{g.Name}' → {(art.Source.Length > 0 ? art.Source : "nothing")}"
                            + $"{(art.Hero.Length > 0 ? " · wallpaper" : "")}{(art.Logo.Length > 0 ? " · logo" : "")}");
            lock (_lock)
            {
                Cache()[key] = art;
                _running.Remove(key);
                Save();
            }
            return art;
        }

        private static async Task<Art> LookupAsync(GameLibraryEntry g)
        {
            // A Steam game by its own id.
            if (g.Store == "Steam" && int.TryParse(g.SteamAppId, out int appId))
            {
                var steam = await SteamArtAsync(appId);
                if (steam != null) return steam;
            }

            // Every other store: the same game on Steam, matched by its exact name.
            if (g.Store != "Steam")
            {
                (int? found, bool answered) = await SteamIdByNameAsync(g.Name);
                if (found is int id)
                {
                    var steam = await SteamArtAsync(id);
                    if (steam != null) return steam;
                }
                // Only when Steam answered that it has no such game: with Steam out of reach, a
                // game that has its own wallpaper and logo there would keep Epic's for a week.
                else if (answered && g.Store == "Epic Games" && !string.IsNullOrEmpty(g.StoreId)
                         && EpicLibrary.WideUrl(EpicLibrary.ThisPc(), g.StoreId) is { } wide
                         && Uri.TryCreate(wide, UriKind.Absolute, out var address))
                {
                    // Escaped: some of Epic's addresses carry spaces.
                    string hero = await FirstImageAsync(new[] { address.AbsoluteUri });
                    if (hero.Length > 0) return new Art(hero, "", "epic", DateTime.UtcNow);
                }
            }

            if (g.Store == "GOG" && long.TryParse(g.StoreId, out long gogId))
            {
                var gog = await GogArtAsync(gogId);
                if (gog != null) return gog;
            }

            if (g.Store == "Xbox" && !string.IsNullOrEmpty(g.StoreId))
            {
                // "<PackageFamilyName>!<AppId>"
                string pfn = g.StoreId.Split('!')[0];
                var xbox = await XboxArtAsync(pfn);
                if (xbox != null) return xbox;
            }

            return new Art("", "", "", DateTime.UtcNow);
        }

        // ── Steam ─────────────────────────────────────────────────────────────

        private static async Task<Art?> SteamArtAsync(int appId)
        {
            var body = new
            {
                ids = new[] { new { appid = appId } },
                context = new { country_code = "US" },
                data_request = new { include_assets = true },
            };
            string url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json="
                       + Uri.EscapeDataString(JsonSerializer.Serialize(body));

            var candidates = new List<string>();
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync(url));
                if (doc.RootElement.TryGetProperty("response", out var resp)
                    && resp.TryGetProperty("store_items", out var items))
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (!item.TryGetProperty("assets", out var assets)) continue;
                        string format = Str(assets, "asset_url_format");
                        foreach (string field in new[] { "library_hero_2x", "library_hero" })
                        {
                            string file = Str(assets, field);
                            if (format.Length > 0 && file.Length > 0)
                                candidates.Add(SteamCdn + format.Replace("${FILENAME}", file));
                        }
                    }
                }
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: Steam {appId} — {ex.Message}"); }

            // The old unhashed names, which still answer when the API leaves the assets out.
            string folder = SteamCdn + "steam/apps/" + appId + "/";
            candidates.Add(folder + "library_hero_2x.jpg");
            candidates.Add(folder + "library_hero.jpg");

            string hero = await FirstImageAsync(candidates);
            // The logo under its own hash, as this PC's Steam knows it; then the old unhashed names.
            var logos = new List<string>();
            foreach (string hash in LocalSteamLogoHashes(appId))
            {
                logos.Add(folder + hash + "/logo_2x.png");
                logos.Add(folder + hash + "/logo.png");
            }
            logos.Add(folder + "logo_2x.png");
            logos.Add(folder + "logo.png");
            string logo = await FirstImageAsync(logos);
            if (hero.Length == 0 && logo.Length == 0) return null;
            return new Art(hero, logo, "steam", DateTime.UtcNow);
        }

        /// <summary>The hashes under which Steam on this PC keeps <paramref name="appId"/>'s logo: the
        /// folders of its library cache that hold a <c>logo.png</c> (40 hex characters each). Empty
        /// when Steam is not installed or the game is not in its library. Read only, nothing written.</summary>
        private static List<string> LocalSteamLogoHashes(int appId)
        {
            var hashes = new List<string>();
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (key?.GetValue("SteamPath") is not string steam || steam.Length == 0) return hashes;
                string dir = Path.Combine(steam, "appcache", "librarycache", appId.ToString());
                if (!Directory.Exists(dir)) return hashes;
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.Length == 40 && name.All(Uri.IsHexDigit) && File.Exists(Path.Combine(sub, "logo.png")))
                        hashes.Add(name.ToLowerInvariant());
                }
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: Steam library cache for {appId} — {ex.Message}"); }
            return hashes;
        }

        /// <summary>A Steam app for <paramref name="name"/> — never "the closest": a wrong wallpaper is
        /// worse than none. First the same name (letters and digits only, case aside); then, when
        /// there is none, the same name without its edition ("… - Game of the Year Edition", "GOTY",
        /// "Director's Cut", "(Remastered)"…), on both sides, and only when exactly one game matches
        /// (26/11/2026: the store names of other stores carry editions Steam's often does not).
        /// <c>Answered</c> is false when Steam could not be asked: then "none" proves nothing.</summary>
        private static async Task<(int? Id, bool Answered)> SteamIdByNameAsync(string name)
        {
            string want = Normalise(name);
            if (want.Length == 0) return (null, false);
            var found = new List<(int Id, string Name)>();
            bool answered = await SteamSearchAsync(name, found);
            foreach (var (id, n) in found)
                if (Normalise(n) == want) return (id, true);

            string baseName = WithoutEdition(name);
            string wantBase = Normalise(baseName);
            if (wantBase.Length == 0) return (null, answered);
            if (!string.Equals(baseName, name.Trim(), StringComparison.Ordinal))
                answered &= await SteamSearchAsync(baseName, found);
            var ids = found.Where(f => Normalise(WithoutEdition(f.Name)) == wantBase)
                           .Select(f => f.Id).Distinct().ToList();
            return (ids.Count == 1 ? ids[0] : null, answered);
        }

        /// <summary>Adds what Steam's store search finds to <paramref name="list"/>; false when it
        /// did not answer.</summary>
        private static async Task<bool> SteamSearchAsync(string term, List<(int Id, string Name)> list)
        {
            string url = "https://store.steampowered.com/api/storesearch/?cc=US&l=english&term="
                       + Uri.EscapeDataString(term.Trim());
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync(url));
                if (!doc.RootElement.TryGetProperty("items", out var items)) return false;
                foreach (var it in items.EnumerateArray())
                {
                    if (Str(it, "type") != "app") continue;
                    if (it.TryGetProperty("id", out var id) && id.TryGetInt32(out int v))
                        list.Add((v, Str(it, "name")));
                }
                return true;
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: Steam search — {ex.Message}"); }
            return false;
        }

        // The words that name an edition, not a game. ⚠️ Kept identical to StreamLight's
        // GameArtStore::withoutEdition (backend/gameart.cpp).
        private const string EditionWords =
            @"game of the year|goty|definitive|complete|ultimate|deluxe|gold|enhanced|anniversary|"
          + @"special|premium|legendary|collector'?s|digital deluxe|director'?s cut|remaster(?:ed)?|edition";
        private static readonly System.Text.RegularExpressions.Regex[] EditionTails =
        {
            // "Name - Game of the Year Edition", "Name: Definitive Edition" — only edition words after
            // the separator: "Skyrim Special Edition" after the colon is a name, not an edition
            new(@"^(.*\S)\s*(?:\s[-–—]\s|:\s)\s*(?:the\s+)?(?:(?:" + EditionWords + @")\s*)+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            // "Name (Remastered)", "Name [GOTY]"
            new(@"^(.*\S)\s*[\(\[]\s*(?:(?:" + EditionWords + @")\s*)+[\)\]]$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            // "Name Gold Edition", "Name GOTY", "Name Remastered" — ending on a word that says edition,
            // so "Fool's Gold" stays whole
            new(@"^(.*?\S)\s+(?:(?:" + EditionWords + @")\s+)*(?:edition|goty|remaster(?:ed)?|director'?s cut|game of the year)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase),
        };

        /// <summary>The name without its edition and without ™ ® ©; the name itself when it has
        /// none.</summary>
        private static string WithoutEdition(string name)
        {
            string s = name.Replace("™", "").Replace("®", "").Replace("©", "").Trim();
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var re in EditionTails)
                {
                    var m = re.Match(s);
                    if (m.Success && m.Groups[1].Value.Trim().Length > 0) { s = m.Groups[1].Value.Trim(); break; }
                }
            }
            return s;
        }

        private static string Normalise(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s.ToLowerInvariant())
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            return sb.ToString();
        }

        // ── GOG ───────────────────────────────────────────────────────────────

        private static async Task<Art?> GogArtAsync(long id)
        {
            string hero = "", logo = "";
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync($"https://api.gog.com/products/{id}"));
                if (doc.RootElement.TryGetProperty("images", out var images))
                {
                    string bg = Str(images, "background");
                    if (bg.StartsWith("//")) bg = "https:" + bg;
                    if (bg.Length > 0) hero = await FirstImageAsync(new[] { bg });
                }
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: GOG {id} — {ex.Message}"); }

            // No logo from gamesdb.gog.com: its "logo" is an opaque banner (see the class summary).

            if (hero.Length == 0 && logo.Length == 0) return null;
            return new Art(hero, logo, "gog", DateTime.UtcNow);
        }

        // ── Xbox ──────────────────────────────────────────────────────────────

        private static async Task<Art?> XboxArtAsync(string packageFamilyName)
        {
            string url = "https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value="
                       + Uri.EscapeDataString(packageFamilyName) + "&market=US&languages=en-us&fieldsTemplate=details";
            try
            {
                using var doc = JsonDocument.Parse(await _http.GetStringAsync(url));
                if (!doc.RootElement.TryGetProperty("Products", out var products)) return null;
                foreach (var p in products.EnumerateArray())
                {
                    if (!p.TryGetProperty("LocalizedProperties", out var locs)) continue;
                    foreach (var loc in locs.EnumerateArray())
                    {
                        if (!loc.TryGetProperty("Images", out var imgs)) continue;
                        string best = ""; int bestW = 0;
                        foreach (var img in imgs.EnumerateArray())
                        {
                            if (Str(img, "ImagePurpose") != "SuperHeroArt") continue;
                            int w = img.TryGetProperty("Width", out var wv) && wv.TryGetInt32(out int ww) ? ww : 0;
                            string uri = Str(img, "Uri");
                            if (uri.StartsWith("//")) uri = "https:" + uri;
                            if (uri.Length > 0 && w >= bestW) { best = uri; bestW = w; }
                        }
                        if (best.Length > 0)
                        {
                            string hero = await FirstImageAsync(new[] { best });
                            if (hero.Length > 0) return new Art(hero, "", "xbox", DateTime.UtcNow);
                        }
                    }
                }
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: Xbox {packageFamilyName} — {ex.Message}"); }
            return null;
        }

        // ── Shared ────────────────────────────────────────────────────────────

        /// <summary>The first address that answers 200 with an image. HEAD, so nothing is
        /// downloaded here: the client fetches the picture itself.</summary>
        private static async Task<string> FirstImageAsync(IEnumerable<string> urls)
        {
            foreach (string u in urls)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, u);
                    using var resp = await _http.SendAsync(req);
                    string type = resp.Content.Headers.ContentType?.MediaType ?? "";
                    if (resp.IsSuccessStatusCode && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        return u;
                }
                catch { }
            }
            return "";
        }

        private static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";

        // ── Cache file ────────────────────────────────────────────────────────

        /// <summary>Forgets every answer (Settings → Data → Delete logs and cache, 04/12/2026): the
        /// next GAMEART for a game looks it up again. A lookup still running saves its own answer.</summary>
        public static void ClearCache()
        {
            lock (_lock)
            {
                _cache = new Dictionary<string, Art>();
                try { File.Delete(CachePath); } catch { }
            }
        }

        private static Dictionary<string, Art> Cache()
        {
            if (_cache != null) return _cache;
            try
            {
                if (File.Exists(CachePath))
                    _cache = JsonSerializer.Deserialize<Dictionary<string, Art>>(File.ReadAllText(CachePath));
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: cache unreadable, starting empty — {ex.Message}"); }
            return _cache ??= new Dictionary<string, Art>();
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                string tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_cache));
                File.Move(tmp, CachePath, overwrite: true);
            }
            catch (Exception ex) { DebugLogger.Log($"GameArt: cache not saved — {ex.Message}"); }
        }
    }
}
