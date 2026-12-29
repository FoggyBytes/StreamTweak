using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StreamTweak
{
    /// <summary>
    /// Synchronises the local game library with Sunshine's apps.json.
    ///
    /// StreamTweak's own entries carry "_streamtweak_managed"; every other entry is the server's or the user's
    /// and is never touched. How the list is changed is in SunshineSync.Edit.cs.
    ///
    /// Note: Sunshine reads apps.json on startup and when its own UI saves changes.
    /// If Sunshine is running, a Sunshine UI save may overwrite our changes.
    /// Restarting Sunshine after sync is recommended for changes to take effect immediately.
    /// </summary>
    public static partial class SunshineSync
    {
        // Custom field used to identify apps managed by StreamTweak.
        // Using a dedicated boolean field avoids collision with any Sunshine-native field.
        private const string MANAGED_FIELD = "_streamtweak_managed";

        // ── Path discovery ────────────────────────────────────────────────────

        private static readonly string[] _knownAppNames = { "Sunshine", "Apollo", "Vibeshine", "Vibepollo" };

        /// <summary>
        /// The streaming server's apps.json; null when there is none. When the place that comes first cannot be
        /// looked into it is that one's path, so that reading it says why (<see cref="Locate()"/>).
        /// </summary>
        public static string? FindAppsJsonPath()
        {
            var (place, path, why) = Locate();
            // Once for each reason: this is asked every few seconds while a Library page is open.
            string said = place == AppsJsonPlace.Unsure ? why : "";
            if (said.Length > 0 && said != _lastWhy) DebugLogger.Log($"SunshineSync: apps.json — {said}");
            _lastWhy = said;
            return path;
        }
        private static string _lastWhy = "";

        /// <summary>
        /// Resolves a launched executable path (from the server log's "Executing:" line) to the
        /// display name of the matching app in apps.json, matched by exe filename against each
        /// app's "cmd". This is the ground-truth game name (StreamTweak-synced OR manually added
        /// in the server UI), robust to launcher→game handoffs that process scanning misses.
        /// Returns null if apps.json is unavailable or nothing matches.
        /// </summary>
        public static string? ResolveAppNameForExecutable(string exePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath)) return null;
                string exeFile = Path.GetFileName(exePath);
                if (string.IsNullOrEmpty(exeFile)) return null;

                string? appsJsonPath = FindAppsJsonPath();
                if (string.IsNullOrEmpty(appsJsonPath) || !File.Exists(appsJsonPath)) return null;

                if (JsonNode.Parse(File.ReadAllText(appsJsonPath)) is not JsonObject root) return null;
                if (root["apps"] is not JsonArray apps) return null;

                // Collect ALL matches instead of returning the first one. Several games can
                // legitimately share a launch binary: every Battle.net title launches the
                // Battle.net client, and Xbox/Game Pass titles all go through explorer.exe
                // (see §9). Returning the first match would credit the wrong game — starting
                // Overwatch would log "Diablo IV" purely because it comes first in apps.json.
                // When the executable doesn't identify a single app we return null and leave
                // the game to the process monitor: a missing game is recoverable, a wrong one
                // silently corrupts the session history.
                var matches = new List<string>();
                foreach (var node in apps)
                {
                    if (node is not JsonObject app) continue;
                    string name = app["name"]?.ToString() ?? "";
                    if (string.IsNullOrEmpty(name)) continue;
                    string cmd = app["cmd"]?.ToString() ?? "";
                    if (cmd.IndexOf(exeFile, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !matches.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        matches.Add(name);
                    }
                }

                if (matches.Count == 1) return matches[0];
                if (matches.Count > 1)
                {
                    DebugLogger.Log($"SunshineSync: '{exeFile}' matches {matches.Count} apps " +
                                    $"({string.Join(", ", matches)}) — ambiguous, leaving the game to the process monitor");
                }
            }
            catch { /* apps.json unreadable/parse error — fall through to null */ }
            return null;
        }

        /// <summary>
        /// Resolves a launch command to the display name of the app that carries it, matching the
        /// whole command exactly. This is the counterpart of
        /// <see cref="ResolveAppNameForExecutable"/> for commands that are not executable paths —
        /// Steam titles reach the log as <c>steam://rungameid/…</c> and Xbox ones as
        /// <c>explorer.exe shell:appsFolder\…</c>, where there is no filename to match.
        /// <para><b>Both <c>cmd</c> and <c>detached</c> are searched.</b> Steam and Xbox apps are
        /// written with an empty <c>cmd</c> and the real launch in <c>detached</c> (see
        /// <c>BuildLaunchCommand</c>), so looking only at <c>cmd</c> would never match the two
        /// biggest stores.</para>
        /// <para>The exact match still can't be assumed unique: when the Battle.net scanner fails
        /// to resolve a game's own binary it falls back to the Battle.net client, and every game
        /// that fell back then carries the identical command. Same rule as the executable lookup —
        /// more than one match means we don't know, and a missing name is recoverable while a wrong
        /// one silently corrupts what the user is told.</para>
        /// </summary>
        public static string? ResolveAppNameForCommand(string command)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(command)) return null;
                string wanted = NormalizeCommand(command);
                if (wanted.Length == 0) return null;

                string? appsJsonPath = FindAppsJsonPath();
                if (string.IsNullOrEmpty(appsJsonPath) || !File.Exists(appsJsonPath)) return null;

                if (JsonNode.Parse(File.ReadAllText(appsJsonPath)) is not JsonObject root) return null;
                if (root["apps"] is not JsonArray apps) return null;

                var matches = new List<string>();
                foreach (var node in apps)
                {
                    if (node is not JsonObject app) continue;
                    string name = app["name"]?.ToString() ?? "";
                    if (string.IsNullOrEmpty(name)) continue;
                    if (matches.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;

                    bool hit = string.Equals(NormalizeCommand(app["cmd"]?.ToString() ?? ""), wanted,
                                             StringComparison.OrdinalIgnoreCase) && wanted.Length > 0;

                    if (!hit && app["detached"] is JsonArray detached)
                    {
                        foreach (var d in detached)
                        {
                            if (string.Equals(NormalizeCommand(d?.ToString() ?? ""), wanted,
                                              StringComparison.OrdinalIgnoreCase))
                            {
                                hit = true;
                                break;
                            }
                        }
                    }

                    if (hit) matches.Add(name);
                }

                if (matches.Count == 1) return matches[0];
                if (matches.Count > 1)
                {
                    DebugLogger.Log($"SunshineSync: command '{wanted}' matches {matches.Count} apps " +
                                    $"({string.Join(", ", matches)}) — ambiguous, no name resolved");
                }
            }
            catch { /* apps.json unreadable/parse error — fall through to null */ }
            return null;
        }

        /// <summary>
        /// apps.json stores executable commands quoted (<c>"C:\games\x.exe"</c>) while the server
        /// log prints them unquoted, so the two never compare equal without this.
        /// </summary>
        private static string NormalizeCommand(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1].Trim();
            return s;
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// Generates a stable positive numeric app ID from the game name using FNV-1a.
        /// Sunshine uses a numeric string as the app ID in the Moonlight protocol.
        /// The same name always produces the same ID, so IDs survive re-syncs.
        /// </summary>
        private static string StableAppId(string name)
        {
            uint hash = 2166136261u;
            foreach (char c in name.ToLowerInvariant())
            {
                hash ^= (uint)c;
                hash *= 16777619u;
            }
            // Clamp to positive 31-bit range to match Sunshine's signed-int app IDs
            return (hash & 0x7FFFFFFFu).ToString();
        }

        // ── What apps.json says (10.0) ────────────────────────────────────────

        /// <summary>One app as the streaming server will run it: its command, the detached
        /// commands and the folder it starts in, read back from apps.json.</summary>
        public sealed record AppCommand(string Name, string Cmd, IReadOnlyList<string> Detached, string WorkingDir)
        {
            /// <summary>What the Library shows: the command, else the first detached one.</summary>
            public string Shown => Cmd.Length > 0 ? Cmd : Detached.FirstOrDefault() ?? "";

            /// <summary>"cmd" or "detached", for the label before it.</summary>
            public string Kind => Cmd.Length > 0 ? "cmd" : Detached.Count > 0 ? "detached" : "";
        }

        /// <summary>
        /// Every app in apps.json, by name (case-insensitive). The Library shows each game's
        /// command from here and Play runs it, so the page can never show one thing while the
        /// server runs another. Empty when the file cannot be read.
        /// </summary>
        public static Dictionary<string, AppCommand> ReadCommands(string appsJsonPath, GameLibraryState? state = null)
        {
            var result = new Dictionary<string, AppCommand>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var snapshot = AppsJsonFile.Read(appsJsonPath);
                if (!snapshot.IsValid || JsonNode.Parse(snapshot.Text)?["apps"] is not JsonArray apps) return result;
                var unique = state?.UniqueNames();
                foreach (var group in apps.OfType<JsonObject>().GroupBy(a => TextOf(a["name"])?.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    if (group.Key is not { Length: > 0 } name || group.Count() != 1) continue;
                    var row = group.Single();
                    if (OwnerOf(row) != Owner.Ours || Detached(row["detached"]) is not { } commands ||
                        TextOf(row["cmd"]) is not { } cmd || TextOf(row["working-dir"]) is not { } dir) continue;
                    if (unique != null)
                    {
                        if (!unique.TryGetValue(name, out var game)) continue;
                        var item = Settle(game.ToLaunchGame());
                        var entry = new Entry(0, row);
                        if (row.ContainsKey(Identity) ? TextOf(row[Identity]) != item.Key
                            : SpeaksAgainst(entry, item) || !Recognized(entry, item)) continue;
                    }
                    result[name] = new AppCommand(name, cmd.Trim(), commands.Where(c => c.Trim().Length > 0)
                        .Select(c => c.Trim()).ToList(), dir);
                }
            }
            catch { result.Clear(); }
            return result;
        }

        /// <summary>
        /// 10.6.2: an app of apps.json whose name satisfies <paramref name="isIt"/>, as an entry good
        /// enough to look its pictures up (<see cref="GameArt"/>): a Steam game when the entry says
        /// which one, a bare name otherwise. Null when there is none or the file cannot be read.
        /// Read only, and never added to StreamTweak's library.
        /// </summary>
        public static GameLibraryEntry? FindServerGame(Func<string, bool> isIt)
        {
            try
            {
                string? path = FindAppsJsonPath();
                if (path == null || JsonNode.Parse(File.ReadAllText(path))?["apps"] is not JsonArray apps) return null;
                var matches = apps.OfType<JsonObject>().Where(a => TextOf(a["name"]) is { Length: > 0 } name && isIt(name)).Take(2).ToList();
                if (matches.Count != 1) return null;
                string? appId = SteamAppIdOf(matches[0]);
                return new GameLibraryEntry { Name = Text(matches[0]["name"]), Store = appId != null ? "Steam" : "", SteamAppId = appId };
            }
            catch (Exception ex) { DebugLogger.Log($"SunshineSync: apps.json not read for a game's pictures — {ex.Message}"); }
            return null;
        }

        // The Steam app an entry stands for: "steam-id", as Vibeshine's and Vibepollo's own Steam sync
        // writes it (read in steam_sync_policy.cpp, 2.24.41), our "_steam_appid", or the
        // steam://rungameid/ address it starts. A non-Steam shortcut's rungameid is a 64-bit number,
        // not an app: it does not parse as an int and is passed over.
        private static string? SteamAppIdOf(JsonNode app)
        {
            foreach (string field in new[] { "steam-id", "_steam_appid" })
                if (int.TryParse(Text(app[field]), out int id) && id > 0) return id.ToString();

            var commands = new List<string> { Text(app["cmd"]) };
            if (app["detached"] is JsonArray detached)
                foreach (var d in detached) commands.Add(Text(d));
            foreach (string c in commands)
            {
                var m = System.Text.RegularExpressions.Regex.Match(c, @"steam://(?:rungameid|run|launch)/(\d+)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int id) && id > 0) return id.ToString();
            }
            return null;
        }

        // A string or a number as text, anything else as "": the servers write ids both ways.
        private static string Text(JsonNode? node) => node is JsonValue v ? v.ToString() : "";

        // ── Launch command helpers ────────────────────────────────────────────

        /// <summary>
        /// The URI a store's own launcher needs to start a game, or <c>null</c> when the game is
        /// started by running its executable.
        /// </summary>
        /// <remarks>
        /// Until 10.0 the Library's Play button had launch rules of its own and used this too, so
        /// that an Epic title would not stream correctly and fail from StreamTweak's window. Since
        /// 10.0 Play runs the command written in apps.json (<see cref="ReadCommands"/>): there is
        /// one launcher, the one the server uses.
        /// </remarks>
        public static string? StoreLaunchUri(string? store, string? launchId)
        {
            if (string.Equals(store, "Epic Games", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(launchId))
            {
                // Verbatim, no Uri.EscapeDataString — see the note in BuildStoreCommand.
                return $"com.epicgames.launcher://apps/{launchId}?action=launch&silent=true";
            }

            return null;
        }

        /// <summary>
        /// 10.4.0: what apps.json gets for a game — the user's choice first (a custom command, or
        /// the store's way on purpose), then the game's own program when the store declared a
        /// launcher in front of it, then the store's way (<see cref="BuildStoreCommand"/>).
        /// </summary>
        private static void BuildLaunchCommand(DiscoveredGame game, out string cmd, out string detached, out string workingDir)
        {
            if (game.LaunchChoice == GameLibraryEntry.ChoiceCustom && !string.IsNullOrWhiteSpace(game.CustomCommand))
            {
                // As written: the user's own command line, a program with its arguments or a URI.
                cmd        = game.CustomCommand.Trim();
                detached   = "";
                workingDir = game.CustomWorkingDir ?? ProgramFolder(cmd) ?? "";
                return;
            }

            if (game.LaunchChoice != GameLibraryEntry.ChoiceStore && !string.IsNullOrEmpty(game.GameExePath))
            {
                cmd        = string.IsNullOrEmpty(game.GameArguments) ? $"\"{game.GameExePath}\"" : $"\"{game.GameExePath}\" {game.GameArguments}";
                detached   = "";
                workingDir = game.GameWorkingDir ?? Path.GetDirectoryName(game.GameExePath) ?? "";
                return;
            }

            BuildStoreCommand(game, out cmd, out detached);
            workingDir = string.IsNullOrEmpty(game.ExePath) ? "" : Path.GetDirectoryName(game.ExePath) ?? "";
        }

        /// <summary>The folder of a command line's program, when it names one by an absolute path.</summary>
        private static string? ProgramFolder(string commandLine)
        {
            string line = commandLine.Trim(), file;
            if (line.StartsWith('"')) { int end = line.IndexOf('"', 1); file = end > 0 ? line[1..end] : line.Trim('"'); }
            else { int space = line.IndexOf(' '); file = space > 0 ? line[..space] : line; }
            try { return Path.IsPathRooted(file) && !file.Contains("://") ? Path.GetDirectoryName(file) : null; }
            catch { return null; }
        }

        /// <summary>
        /// 10.4.0: the command a game would get with the choice it carries (the command, else the
        /// detached one) — for the Library's menu, which shows the default way before it is picked.
        /// </summary>
        public static string DescribeLaunch(DiscoveredGame game)
        {
            BuildLaunchCommand(game, out string cmd, out string detached, out _);
            return cmd.Length > 0 ? cmd : detached;
        }

        /// <summary>The store's own way to start a game: its protocol, or the program the scanner found.</summary>
        private static void BuildStoreCommand(DiscoveredGame game, out string cmd, out string detached)
        {
            switch (game.Store)
            {
                case "Steam" when game.SteamAppId != null:
                    // Use Steam protocol so the Steam overlay works correctly
                    cmd      = "";
                    detached = $"steam://rungameid/{game.SteamAppId}";
                    break;

                case "Epic Games" when !string.IsNullOrEmpty(game.LaunchId):
                    // Through the launcher's own protocol, and it has to be. Most Epic titles
                    // cannot be started by running their exe at all — the entitlement and Epic
                    // Online Services tokens come in on the command line from the launcher, so a
                    // direct launch plays the intro and then quits. Having the launcher already
                    // running changes nothing; the game has to be started *by* it.
                    //
                    // This is what the comment here always claimed the code did. It didn't:
                    // it ran the exe, and Alan Wake 2 quit to the client every time.
                    //
                    // ⚠️ The id goes in verbatim — no Uri.EscapeDataString. It is built only
                    // from the manifest's own ids (namespace, catalog item, app name), which
                    // are hex, so the only thing escaping would touch is the two colons *we*
                    // put between them, turning them into %3A. Plain colons are the form Epic
                    // writes into its own desktop shortcuts, so that is the form with evidence
                    // behind it; %3A may well work too, and that is precisely the difference
                    // between an untested launch and a tested one.
                    cmd      = "";
                    detached = StoreLaunchUri(game.Store, game.LaunchId)!;
                    break;

                case "Epic Games":
                    // No launch id in the manifest: nothing better to try than the exe, which is
                    // what every version up to now did for all Epic titles.
                    cmd      = $"\"{game.ExePath}\"";
                    detached = "";
                    break;

                case "Xbox" when !string.IsNullOrEmpty(game.StoreId):
                    // Xbox/Game Pass UWP apps must be launched via the shell:appsFolder protocol
                    // StoreId = "PackageFamilyName!ApplicationId"
                    cmd      = "";
                    detached = $"explorer.exe shell:appsFolder\\{game.StoreId}";
                    break;

                default:
                    // Direct exe launch (GOG, Ubisoft Connect, EA App, etc.)
                    cmd      = $"\"{game.ExePath}\"";
                    detached = "";
                    break;
            }
        }
    }
}
