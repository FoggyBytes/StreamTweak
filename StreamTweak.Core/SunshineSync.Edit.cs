using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace StreamTweak
{
    /// <summary>What became of a change to the streaming server's list. What became of the file is
    /// <see cref="AppsJsonEdit.Write"/>: the two are not the same question.</summary>
    public enum AppsJsonIntent
    {
        /// <summary>Done, and the file is known to hold it.</summary>
        Applied,
        /// <summary>There was nothing to change, and the file is known to be so.</summary>
        AlreadyThere,
        /// <summary>The server does not list this game. ⚠️ Fine for a removal; for a change that is due it is
        /// a failure, and only the caller knows which.</summary>
        TargetAbsent,
        /// <summary>More than one entry could be meant, or it cannot be told whose it is, or it holds what we
        /// do not understand. None is touched.</summary>
        Ambiguous,
        /// <summary>The name, or the program, is listed already.</summary>
        Duplicate,
        /// <summary>apps.json is missing, cannot be read, or is damaged.</summary>
        NotRead,
        /// <summary>It can be read but not changed without risk, or the server would refuse the result.</summary>
        NotUsable,
        /// <summary>Another program changed it meanwhile, in a way this change does not get along with.</summary>
        Changed,
        /// <summary>The writer does not confirm it: see <see cref="AppsJsonEdit.Write"/>.</summary>
        NotConfirmed,
    }

    /// <param name="Write">The writer's result as it is; null when it was not asked.</param>
    /// <param name="Read">How the last reading went.</param>
    /// <param name="Attempts">1, or 2 when the change was worked out again on a newer version.</param>
    /// <param name="Added">Entries added and, with <paramref name="Removed"/>, removed. 0 unless confirmed.</param>
    /// <param name="Notes">Games and entries left as they are, and why. For the log.</param>
    /// <param name="Detail">For the log.</param>
    public sealed record AppsJsonEdit(AppsJsonIntent Intent, AppsJsonWriteResult? Write = null, AppsJsonReadStatus? Read = null,
        AppsJsonProblem Problem = AppsJsonProblem.None, int Attempts = 0, int Added = 0, int Removed = 0,
        IReadOnlyList<string>? Notes = null, string Detail = "")
    {
        /// <summary>The file is known to hold what was asked for.</summary>
        public bool Confirmed => Write?.Outcome == AppsJsonOutcome.InPlace;

        /// <summary>In a few words, why it was not done; null when it was. Shown after "could not …: ".</summary>
        public string? Error => Intent switch
        {
            AppsJsonIntent.Applied or AppsJsonIntent.AlreadyThere => null,
            AppsJsonIntent.TargetAbsent => "the streaming server does not list this game",
            AppsJsonIntent.Ambiguous    => $"it is not clear which entry of the server's list is meant ({Detail})",
            AppsJsonIntent.Duplicate    => Detail,
            AppsJsonIntent.NotRead      => Read switch
            {
                AppsJsonReadStatus.Missing      => "the server's apps.json is not there",
                AppsJsonReadStatus.Inaccessible => "the server's apps.json may not be read",
                AppsJsonReadStatus.Busy         => "the server's apps.json is in use — try again in a moment",
                AppsJsonReadStatus.Failed       => $"the server's apps.json cannot be read ({Detail})",
                _                               => "the server's apps.json is damaged; it was left as it is",
            },
            AppsJsonIntent.NotUsable => Detail,
            AppsJsonIntent.Changed   => "the server's list was changed meanwhile — try again",
            _ => Write?.Outcome switch
            {
                AppsJsonOutcome.ServiceUnavailable => "StreamTweakService is not running",
                AppsJsonOutcome.ServiceOutdated    => "StreamTweakService is older than StreamTweak — run the setup again",
                AppsJsonOutcome.Uncertain          => "StreamTweakService did not say whether it was done",
                AppsJsonOutcome.Refused            => "this apps.json is not one StreamTweak may write",
                _ => Write?.Status == AppsJsonReplaceStatus.Busy ? "the server's apps.json is in use — try again in a moment"
                                                                 : $"apps.json was not written ({Write?.Detail})",
            },
        };
    }

    /// <summary>One game as a sync sees it.</summary>
    /// <param name="Listed">True: the server is to list it. False: it is known that it must not — excluded by
    /// the user, or not a game. ⚠️ Not having seen a game is neither: leave it out, and its entry stays.</param>
    /// <param name="FormerName">The name it had, when the store has given it another since.</param>
    /// <param name="Preserve">Its entry stays exactly as it is, whatever <paramref name="Listed"/> says, and none is
    /// made; it only keeps other games from taking that entry for theirs.</param>
    public sealed record LibraryItem(DiscoveredGame Game, bool Listed, string? FormerName = null, bool Preserve = false, DiscoveredGame? Previous = null);

    /// <summary>What a change to apps.json goes through. Only the tests bring their own.</summary>
    /// <param name="MayLackEnv">Whether the server of this apps.json takes one without "env".</param>
    internal sealed record AppsJsonAccess(Func<string, AppsJsonSnapshot> Read,
        Func<string, ReadOnlyMemory<byte>, string, AppsJsonWriteResult> Replace, Func<string, bool> MayLackEnv)
    {
        internal Func<string, bool, byte[]> Encode { get; init; } = AppsJsonFile.Encode;

        // Sunshine and Vibeshine, which run as SunshineService, refuse the whole file without "env"; Apollo and
        // Vibepollo do not. No service found, or none that could be asked about, counts as the first kind.
        public static readonly AppsJsonAccess Default = new(AppsJsonFile.Read, (path, bytes, hash) => AppsJsonWriter.Replace(path, bytes.Span, hash),
            path => StreamingServer.ServiceFor(path)?.Name == "ApolloService");
    }

    /// <summary>Whether there is an apps.json, and where.</summary>
    internal enum AppsJsonPlace
    {
        Found,
        /// <summary>Looked for everywhere, and there is none.</summary>
        None,
        /// <summary>Somewhere that comes first could not be looked into: that is not "none", and no reason to
        /// go on to another server's.</summary>
        Unsure,
    }

    // The one way apps.json is changed (10.7.0). Read and checked, changed on a copy, checked again, and handed to
    // AppsJsonWriter with the hash of the version it was built from. A file that was not understood is not
    // written, nothing is made up in its place, and there is no second way to write it.
    public static partial class SunshineSync
    {
        /// <summary>
        /// Works a change out and has it written. <paramref name="change"/> gets a draft and either edits it or says
        /// why not; it must depend on nothing but the draft and what was settled before the first reading, because
        /// after a conflict it is worked out once more, on the version that is there then — never applied as it was.
        /// </summary>
        /// <param name="stillMeans">Whether the change still means the same on the newer version: (then, now).</param>
        private static AppsJsonEdit Edit(string path, Func<Draft, Refusal?> change, Func<Draft, Draft, bool> stillMeans, AppsJsonAccess access)
        {
            JsonObject? first = null;
            for (int attempt = 1; ; attempt++)
            {
                var snapshot = access.Read(path);
                if (!snapshot.IsValid)
                    return Done(new(AppsJsonIntent.NotRead, Problem: snapshot.Problem, Detail: snapshot.Detail));
                if (!snapshot.HasEnv && !access.MayLackEnv(path))
                    return Done(new(AppsJsonIntent.NotUsable, Detail: "the server's apps.json has no \"env\", so the server would refuse it; it was left as it is"));

                Draft draft;
                ReadOnlyMemory<byte> bytes;
                bool same;
                try
                {
                    var now = (JsonObject)JsonNode.Parse(snapshot.Text)!;
                    if (first != null && !stillMeans(new Draft(first), new Draft(now)))
                        return Done(new(AppsJsonIntent.Changed, Detail: "what the change is about was changed too"));

                    draft = new Draft(now);
                    if (change(draft) is { } refusal)
                        return Done(new(refusal.Intent, Notes: draft.Notes, Detail: refusal.Why));

                    var next = (JsonObject)now.DeepClone();
                    next["apps"] = draft.Build();
                    same = JsonNode.DeepEquals(now, next);
                    // The very bytes that were read when nothing changes: how the file is laid out is no reason to
                    // write it. The writer is asked all the same, and says whether that is still what is there.
                    bytes = same ? snapshot.Bytes : access.Encode(next.ToJsonString(Indented), snapshot.HasBom);
                    if (bytes.Length > AppsJsonFile.MaxBytes)
                        return Done(new(AppsJsonIntent.NotUsable, Notes: draft.Notes, Detail: "the server's list would become too large"));
                    if (!same && !OnlyWhatWasMeant(now, bytes, draft))
                        return Done(new(AppsJsonIntent.NotUsable, Notes: draft.Notes, Detail: "the server's list could not be changed without changing something else"));
                    first ??= now;
                }
                // Text that is no text, a value nested too deep: whatever it is, it is not ours to lose.
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
                { return Done(new(AppsJsonIntent.NotUsable, Detail: $"the server's list holds something that cannot be kept as it is ({ex.Message})")); }

                var write = access.Replace(path, bytes, snapshot.Hash);
                if (write.Outcome == AppsJsonOutcome.InPlace)
                    return Done(new(same ? AppsJsonIntent.AlreadyThere : AppsJsonIntent.Applied, write,
                                    Added: draft.Appended.Count, Removed: draft.Removed.Count, Notes: draft.Notes));

                // Only a conflict somebody declared means that nothing was written. One that was worked out from
                // the file afterwards does not, nor does silence.
                bool declared = write is { Outcome: AppsJsonOutcome.Conflict, Status: AppsJsonReplaceStatus.Conflict,
                                           Evidence: AppsJsonEvidence.Direct or AppsJsonEvidence.Answer };
                if (declared && attempt == 1) continue;
                return Done(new(write.Outcome == AppsJsonOutcome.Conflict ? AppsJsonIntent.Changed : AppsJsonIntent.NotConfirmed,
                                write, Notes: draft.Notes, Detail: write.Detail));

                AppsJsonEdit Done(AppsJsonEdit edit) => edit with { Attempts = attempt, Read = snapshot.Status, Notes = edit.Notes ?? [] };
            }
        }

        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

        private sealed record Refusal(AppsJsonIntent Intent, string Why = "");

        // ── The list, while it is being changed ───────────────────────────────

        private const string Identity = "_streamtweak_key";
        public static bool ServerOwned(JsonObject app) => OwnerOf(app) == Owner.NotOurs;

        private const string LegacyMark = "streamtweak-managed";

        private enum Owner { Ours, NotOurs, Unclear }

        /// <summary>One app, in the place it has. What is not an object is not an entry: it only keeps its place.</summary>
        private sealed class Entry(int index, JsonObject app)
        {
            public int Index { get; } = index;
            public JsonObject App { get; } = app;
            public Owner Owner { get; } = OwnerOf(app);
            public string? Name => App["name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
            public string AppId { get; } = app["_steam_appid"] is JsonValue v && v.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? v.ToString().Trim() : "";
            public bool Called(string? name) => name != null && string.Equals(Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whose entry it is. The mark counts as true also as text: a server that saves the list may write it so.
        /// Up to 5.x the mark was in "output". One mark that says no and one that says yes, or a mark that is
        /// neither, is nobody's to decide: such an entry is never touched.
        /// </summary>
        private static Owner OwnerOf(JsonObject app)
        {
            bool legacy = app["output"] is JsonValue o && o.GetValueKind() == JsonValueKind.String && o.GetValue<string>() == LegacyMark;
            if (app[MANAGED_FIELD] is not { } mark) return legacy ? Owner.Ours : Owner.NotOurs;
            string said = mark is JsonValue v ? v.ToString().Trim() : "";
            bool known = mark.GetValueKind() is JsonValueKind.True or JsonValueKind.False or JsonValueKind.String;
            if (known && said.Equals("true", StringComparison.OrdinalIgnoreCase)) return Owner.Ours;
            if (known && said.Equals("false", StringComparison.OrdinalIgnoreCase)) return legacy ? Owner.Unclear : Owner.NotOurs;
            return Owner.Unclear;
        }

        /// <summary>A copy of the list. Entries keep their order and new ones go at the end; what is touched, removed
        /// and added is written down, so that it can be checked that nothing else was.</summary>
        private sealed class Draft
        {
            private readonly List<JsonNode?> _slots;
            public List<Entry> Entries { get; }
            public HashSet<int> Removed { get; } = [];
            public HashSet<int> Touched { get; } = [];
            public List<JsonObject> Appended { get; } = [];
            public List<string> Notes { get; } = [];

            public Draft(JsonObject document)
            {
                _slots = document["apps"]!.AsArray().Select(n => n?.DeepClone()).ToList();
                Entries = _slots.Select((node, i) => (node, i)).Where(x => x.node is JsonObject).Select(x => new Entry(x.i, (JsonObject)x.node!)).ToList();
            }

            public IEnumerable<Entry> Ours => Entries.Where(e => e.Owner == Owner.Ours);

            public bool Lists(string? name, Entry? otherThan = null) =>
                Entries.Any(e => e != otherThan && !Removed.Contains(e.Index) && e.Called(name)) || Appended.Any(a => new Entry(-1, a).Called(name));

            public JsonArray Build() => new([.. _slots.Where((_, i) => !Removed.Contains(i)).Select(n => n?.DeepClone()), .. Appended.Select(a => a.DeepClone())]);
        }

        /// <summary>The fields StreamTweak writes. In an entry of ours everything else is somebody else's.</summary>
        private static readonly HashSet<string> OurFields = ["name", "cmd", "detached", "working-dir", "image-path", "_steam_appid", MANAGED_FIELD, Identity];

        /// <summary>The proof, on the bytes that would be written: the root, the entries left alone, their order and the
        /// foreign fields of those that were changed are what they were.</summary>
        private static bool OnlyWhatWasMeant(JsonObject before, ReadOnlyMemory<byte> bytes, Draft draft)
        {
            var check = AppsJsonFile.Inspect(bytes.Span);
            if (!check.IsValid || JsonNode.Parse(check.Text) is not JsonObject after) return false;
            if (!JsonNode.DeepEquals(draft.Build(), after["apps"])) return false;
            if (!before.Select(p => p.Key).SequenceEqual(after.Select(p => p.Key))) return false;
            if (before.Any(p => p.Key != "apps" && !JsonNode.DeepEquals(p.Value, after[p.Key]))) return false;

            JsonArray old = before["apps"]!.AsArray(), now = after["apps"]!.AsArray();
            if (now.Count != old.Count - draft.Removed.Count + draft.Appended.Count) return false;
            int at = 0;
            for (int i = 0; i < old.Count; i++)
            {
                if (draft.Removed.Contains(i)) continue;
                var kept = now[at++];
                if (!draft.Touched.Contains(i)) { if (!JsonNode.DeepEquals(old[i], kept)) return false; continue; }
                if (old[i] is not JsonObject was || kept is not JsonObject app) return false;
                foreach (string field in was.Select(p => p.Key).Union(app.Select(p => p.Key)))
                {
                    if (OurFields.Contains(field) || JsonNode.DeepEquals(was[field], app[field])) continue;
                    bool filledIn = field is "id" or "uuid" && was[field] == null;
                    bool oldMark  = field == "output" && was[field] is JsonValue v && v.ToString() == LegacyMark && !app.ContainsKey(field);
                    if (!filledIn && !oldMark) return false;
                }
            }
            return true;
        }

        // ── Which entry is which game's ───────────────────────────────────────

        private enum Hit { One, None, Many }

        /// <summary>
        /// The entry of each game, among ours only. A Steam game's is the one with its app id. Otherwise the name
        /// is all an entry has to go by, so it counts only where nothing speaks against it and it is the only one,
        /// both among the entries and among the games. Anything else is left open.
        /// </summary>
        private static (Hit Hit, Entry? Entry)[] Match(IReadOnlyList<Item> items, Draft draft)
        {
            var found = new (Hit Hit, Entry? Entry)?[items.Count];
            var taken = new HashSet<Entry>();
            // A persisted identity outranks a display name. Refuse even a unique name when the
            // key identifies a different game. Only a verified ID upgrade can use a previous key.
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var hits = draft.Ours.Where(e => TextOf(e.App[Identity]) is { Length: > 0 } key
                    && (key == item.Key || key == item.PreviousKey)).ToList();
                if (hits.Count == 0) continue;
                found[i] = hits.Count == 1 && (hits[0].AppId.Length == 0 || hits[0].AppId == item.Game.SteamAppId)
                    && items.Count(x => x.Key == item.Key) == 1 ? (Hit.One, hits[0]) : (Hit.Many, null);
                taken.UnionWith(hits);
            }
            for (int i = 0; i < items.Count; i++)
            {
                if (found[i] != null || items[i].Game.SteamAppId is not { Length: > 0 } id) continue;
                var hits = draft.Ours.Where(e => !e.App.ContainsKey(Identity) && e.AppId == id).ToList();
                if (hits.Count == 0) continue;
                found[i] = hits.Count == 1 && items.Count(x => x.Game.SteamAppId == id) == 1 ? (Hit.One, hits[0]) : (Hit.Many, null);
                taken.UnionWith(hits);
            }

            // Migrate old titles with no key only if the launch data identifies exactly one
            // candidate in both directions. Reserve that row before resolving namesakes.
            var commands = items.Select((item, i) => found[i] != null ? [] : draft.Ours.Where(e =>
                !taken.Contains(e) && (e.Called(item.Game.Name) || e.Called(item.FormerName))
                && !SpeaksAgainst(e, item) && Recognized(e, item)).ToList()).ToList();
            for (int i = 0; i < items.Count; i++)
            {
                if (commands[i].Count != 1) continue;
                var entry = commands[i][0];
                if (commands.Count(hits => hits.Contains(entry)) != 1) continue;
                found[i] = (Hit.One, entry);
                taken.Add(entry);
            }

            var byName = items.Select((item, i) => found[i] != null ? [] : draft.Ours.Where(e => !taken.Contains(e)
                && (e.Called(item.Game.Name) || e.Called(item.FormerName)) && !SpeaksAgainst(e, item)).ToList()).ToList();
            for (int i = 0; i < items.Count; i++)
                found[i] ??= byName[i].Count == 0 ? (Hit.None, null)
                           : byName[i].Count == 1 && byName.Count(c => c.Contains(byName[i][0])) == 1
                             && Recognized(byName[i][0], items[i]) ? (Hit.One, byName[i][0]) : (Hit.Many, null);
            return found.Select(f => f!.Value).ToArray();
        }

        // Old non-Steam entries lack a store ID. A title alone never proves ownership.
        private static bool Recognized(Entry entry, Item item)
        {
            if (entry.AppId.Length > 0) return entry.AppId == item.Game.SteamAppId;
            var known = item.Launch.Known;
            if (TextOf(entry.App["cmd"]) is { Length: > 0 } command)
                return known.Contains(command.Trim());
            return Detached(entry.App["detached"])?.Any(line => known.Contains(line.Trim())) == true;
        }

        /// <summary>Whether an entry of the same name shows that it is another store's game. The stores' own ways to
        /// start one are written in "detached"; a command the user chose is not, and proves nothing.</summary>
        private static bool SpeaksAgainst(Entry entry, Item item)
        {
            if (entry.App.ContainsKey(Identity)) return true;
            if (entry.App["_steam_appid"] != null && entry.AppId.Length == 0) return true;
            if (entry.AppId.Length > 0) return entry.AppId != item.Game.SteamAppId;
            foreach (string way in Detached(entry.App["detached"]) ?? [])
            {
                if (item.Launch.Known.Contains(way.Trim())) continue;
                var steam = Regex.Match(way, @"steam://rungameid/(\d+)", RegexOptions.IgnoreCase);
                if (steam.Success && steam.Groups[1].Value != item.Game.SteamAppId) return true;
                if (way.Contains("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) && item.Game.Store != "Epic Games") return true;
                if (way.Contains(@"shell:appsFolder\", StringComparison.OrdinalIgnoreCase) && item.Game.Store != "Xbox") return true;
            }
            return false;
        }

        /// <summary>The one entry a change is about, or why there is not one.</summary>
        /// <param name="items">The game and, after it, the library's others of that name: an entry that could be theirs
        /// as well is not known to be its own.</param>
        private static Refusal? Target(Draft draft, IReadOnlyList<Item> items, out Entry? entry)
        {
            var item = items[0];
            (var hit, entry) = Match(items, draft)[0];
            if (hit == Hit.One) return null;
            if (hit == Hit.Many) return new(AppsJsonIntent.Ambiguous, $"several games or entries are called \"{item.Game.Name}\"");
            return draft.Entries.Any(e => e.Owner == Owner.Unclear && e.Called(item.Game.Name))
                ? new(AppsJsonIntent.Ambiguous, $"\"{item.Game.Name}\" is marked in a way that does not say whose it is")
                : new(AppsJsonIntent.TargetAbsent, $"\"{item.Game.Name}\"");
        }

        /// <summary>For the changes to one entry: it is there as it was, or its absence speaks for itself.</summary>
        private static Func<Draft, Draft, bool> SameTarget(IReadOnlyList<Item> items) => (then, now) =>
            Target(then, items, out var was) != null || Target(now, items, out var isNow) != null || JsonNode.DeepEquals(was!.App, isNow!.App);

        private static List<Item> WithNamesakes(DiscoveredGame game, IReadOnlyList<DiscoveredGame>? namesakes) =>
            [Settle(game), .. (namesakes ?? []).Select(n => Settle(n))];

        // ── What is written about a game ──────────────────────────────────────

        /// <param name="Known">Every way of starting this game that StreamTweak may have written.</param>
        private sealed record Launch(string Cmd, string Detached, string Dir, HashSet<string> Known);

        /// <summary>A game with everything that goes into its entry, settled once: the file may be read twice, the disk
        /// is asked and an id is made up only here.</summary>
        private sealed record Item(DiscoveredGame Game, bool Listed, string? FormerName, bool Preserve, Launch Launch, string Cover, string Uuid, string Key, string? PreviousKey);

        private static Item Settle(DiscoveredGame game, string? coverDir = null, bool listed = true, string? formerName = null, bool preserve = false, DiscoveredGame? previous = null)
        {
            BuildLaunchCommand(game, out string cmd, out string detached, out string dir);
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? choice in new[] { null, GameLibraryEntry.ChoiceStore, GameLibraryEntry.ChoiceCustom })
            {
                BuildLaunchCommand(game with { LaunchChoice = choice }, out string c, out string d, out _);
                if (c.Trim().Length > 0) known.Add(c.Trim());
                if (d.Trim().Length > 0) known.Add(d.Trim());
            }
            string cover = coverDir == null ? "" : CoverArtFetcher.GetCachedPath(game, coverDir) ?? "";
            if (previous != null)
            {
                BuildLaunchCommand(previous, out string before, out string priorDetached, out _);
                if (before.Length > 0) known.Add(before.Trim());
                if (priorDetached.Length > 0) known.Add(priorDetached.Trim());
            }
            return new(game, listed, formerName, preserve, new(cmd, detached, dir, known), cover,
                Guid.NewGuid().ToString("D").ToUpperInvariant(), LibraryPlan.ServerKey(game),
                previous == null ? null : LibraryPlan.ServerKey(previous));
        }

        private static JsonObject NewEntry(Draft draft, Item item)
        {
            var app = new JsonObject { [MANAGED_FIELD] = true, [Identity] = item.Key, ["id"] = FreeId(draft, item.Game.Name), ["uuid"] = item.Uuid };
            if (!string.IsNullOrEmpty(item.Game.SteamAppId)) app["_steam_appid"] = item.Game.SteamAppId;
            app["name"]        = item.Game.Name;
            app["cmd"]         = item.Launch.Cmd;
            app["image-path"]  = item.Cover;
            app["working-dir"] = item.Launch.Dir;
            app["prep-cmd"]    = new JsonArray();
            app["detached"]    = item.Launch.Detached.Length > 0 ? new JsonArray(item.Launch.Detached) : new JsonArray();
            return app;
        }

        /// <summary>The id of its name, as ever; the next free one should another entry have it.</summary>
        private static string FreeId(Draft draft, string name)
        {
            var used = draft.Entries.Select(e => e.App).Concat(draft.Appended).Select(a => (a["id"] as JsonValue)?.ToString()).ToHashSet();
            uint id = uint.Parse(StableAppId(name));
            while (used.Contains(id.ToString())) id = (id + 1) & 0x7FFFFFFFu;
            return id.ToString();
        }

        /// <summary>The text of a field, "" when there is none; null when it is something else than text.</summary>
        private static string? TextOf(JsonNode? node) =>
            node == null ? "" : node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

        /// <summary>The commands in "detached". A server that saves the list may write none as "". Null when it holds
        /// anything but commands.</summary>
        private static List<string>? Detached(JsonNode? node)
        {
            if (node is not JsonArray list) return TextOf(node) is not { } one ? null : one.Length > 0 ? [one] : [];
            var texts = list.Select(n => n == null ? null : TextOf(n)).ToList();
            return texts.Contains(null) ? null : texts.Select(t => t!).ToList();
        }

        /// <summary>
        /// How an entry of ours starts its game: "cmd", "working-dir" and our command in "detached". We only ever
        /// write one of the two, so next to a "cmd" what is detached is the user's, and so is whatever stands
        /// beside our command. False when it cannot be told which is ours; nothing is changed then.
        /// </summary>
        private static bool SetLaunch(Draft draft, Entry entry, Launch launch)
        {
            var app = entry.App;
            if (TextOf(app["cmd"]) is not { } cmd || TextOf(app["working-dir"]) == null || Detached(app["detached"]) is not { } old) return false;

            bool IsOurs(string way) => launch.Known.Contains(way.Trim()) || (cmd.Length == 0 && old.Count == 1);
            if (cmd.Length == 0 && old.Count > 1 && !old.Any(IsOurs)) return false;

            var now = new List<string>();
            bool placed = launch.Detached.Length == 0;
            foreach (string way in old)
            {
                if (!IsOurs(way)) { now.Add(way); continue; }
                if (!placed) now.Add(launch.Detached);
                placed = true;
            }
            if (!placed) now.Insert(0, launch.Detached);

            SetText(draft, entry, "cmd", launch.Cmd);
            SetText(draft, entry, "working-dir", launch.Dir);
            if (!now.SequenceEqual(old))
            {
                app["detached"] = new JsonArray(now.Select(w => (JsonNode)w).ToArray());
                draft.Touched.Add(entry.Index);
            }
            return true;
        }

        private static void SetText(Draft draft, Entry entry, string field, string value)
        {
            if (TextOf(entry.App[field]) == value) return;
            entry.App[field] = value;
            draft.Touched.Add(entry.Index);
        }

        // ── The six changes ───────────────────────────────────────────────────

        /// <summary>
        /// The library's games into the server's list. An entry is updated where it stands, a new one goes at the
        /// end, and one is removed only when its game is among <paramref name="items"/> as not to be listed. An entry
        /// of ours that no game here is about stays: a game that was not seen may be on a disk that is not there.
        /// </summary>
        internal static AppsJsonEdit Sync(string path, IReadOnlyList<LibraryItem> items, string coverDir) => Sync(path, items, coverDir, AppsJsonAccess.Default);

        internal static AppsJsonEdit Sync(string path, IReadOnlyList<LibraryItem> items, string coverDir, AppsJsonAccess access)
        {
            var all = items.Select(i => Settle(i.Game, coverDir, i.Listed, i.FormerName, i.Preserve, i.Previous)).ToList();
            var edit = Edit(path, draft => Merge(draft, all), SameForSync, access);
            foreach (string note in edit.Notes!) DebugLogger.Log($"SunshineSync: {note}");
            return edit.Confirmed ? edit : edit with { Added = 0, Removed = 0 };

            // The result for our entries depends on them, and on which of the names to be written others have.
            bool SameForSync(Draft then, Draft now)
            {
                static List<Entry> Relevant(Draft d) => d.Entries.Where(e => e.Owner != Owner.NotOurs).ToList();
                List<Entry> a = Relevant(then), b = Relevant(now);
                return a.Count == b.Count && a.Zip(b).All(p => JsonNode.DeepEquals(p.First.App, p.Second.App))
                    && all.Where(i => i.Listed && !i.Preserve).All(i => Others(then, i) == Others(now, i));
                static bool Others(Draft d, Item i) => d.Entries.Any(e => e.Owner == Owner.NotOurs && e.Called(i.Game.Name));
            }
        }

        private static Refusal? Merge(Draft draft, List<Item> items)
        {
            var found = Match(items, draft);
            // Never advance the local title if a previous name is still needed to identify
            // an unresolved legacy entry. Otherwise the next sync could append a second copy.
            for (int i = 0; i < items.Count; i++)
                if (found[i].Hit == Hit.Many && items[i].FormerName is string former
                    && !string.Equals(former, items[i].Game.Name, StringComparison.OrdinalIgnoreCase))
                    return new(AppsJsonIntent.Ambiguous, $"check the server command for \"{former}\" before renaming");
            // What goes, first: it frees names.
            for (int i = 0; i < items.Count; i++)
                if (found[i].Hit == Hit.One && !items[i].Listed && !items[i].Preserve) draft.Removed.Add(found[i].Entry!.Index);

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                string name = item.Game.Name;
                if (found[i].Hit == Hit.Many) { draft.Notes.Add($"\"{name}\" ({item.Game.Store}): the server command differs or several entries match, none touched"); continue; }
                if (!item.Listed || item.Preserve) continue;
                if (found[i].Entry is not { } entry)
                {
                    if (draft.Lists(name)) draft.Notes.Add($"\"{name}\" ({item.Game.Store}): not added, an entry has that name already");
                    else draft.Appended.Add(NewEntry(draft, item));
                    continue;
                }
                if (TextOf(entry.App["image-path"]) == null || !SetLaunch(draft, entry, item.Launch))
                { draft.Notes.Add($"\"{name}\" ({item.Game.Store}): its entry holds something StreamTweak does not know, left as it is"); continue; }

                if (entry.Name != name)
                {
                    if (draft.Lists(name, otherThan: entry)) draft.Notes.Add($"\"{entry.Name}\": not renamed \"{name}\", an entry has that name already");
                    else SetText(draft, entry, "name", name);
                }
                if (!string.IsNullOrEmpty(item.Game.SteamAppId) && entry.AppId != item.Game.SteamAppId) SetText(draft, entry, "_steam_appid", item.Game.SteamAppId);
                if (item.Cover.Length > 0) SetText(draft, entry, "image-path", item.Cover);
                if (entry.App["id"] == null)   { entry.App["id"] = FreeId(draft, name); draft.Touched.Add(entry.Index); }
                if (entry.App["uuid"] == null) { entry.App["uuid"] = item.Uuid;         draft.Touched.Add(entry.Index); }
                SetText(draft, entry, Identity, item.Key);
                if (TextOf(entry.App["output"]) == LegacyMark)
                {
                    // The old mark is in a field that means something to the server: the screen to stream.
                    entry.App.Remove("output");
                    entry.App[MANAGED_FIELD] = true;
                    draft.Touched.Add(entry.Index);
                }
            }
            return null;
        }

        /// <summary>One game added at the end. Never a second entry of a name, whoever's the first is, nor of a program
        /// StreamTweak lists already.</summary>
        internal static AppsJsonEdit AddApp(string path, DiscoveredGame game, string coverDir) => AddApp(path, game, coverDir, AppsJsonAccess.Default);

        internal static AppsJsonEdit AddApp(string path, DiscoveredGame game, string coverDir, AppsJsonAccess access,
            bool recoverManual = false)
        {
            var item = Settle(game, coverDir);
            return Edit(path, draft =>
            {
                if (recoverManual && game.Store == "Manual")
                {
                    var existing = draft.Entries.Where(e => e.Called(game.Name) || TextOf(e.App[Identity]) == item.Key
                        || string.Equals(TextOf(e.App["cmd"])?.Trim(), item.Launch.Cmd, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (existing.Count == 1 && existing[0] is { Owner: Owner.Ours } old && old.Called(game.Name)
                        && (!old.App.ContainsKey(Identity) || TextOf(old.App[Identity]) == item.Key)
                        && old.App["_steam_appid"] == null && Recognized(old, item))
                        return null; // verify the unchanged document, then reconnect the local record
                }
                if (draft.Ours.Any(e => TextOf(e.App[Identity]) == item.Key))
                    return new(AppsJsonIntent.Duplicate, "This program is already on the server.");
                if (draft.Lists(game.Name)) return new(AppsJsonIntent.Duplicate, $"the server already lists \"{game.Name}\"");
                string cmd = item.Launch.Cmd.Trim();
                var twin = cmd.Length == 0 ? null : draft.Ours.FirstOrDefault(e => string.Equals(TextOf(e.App["cmd"])?.Trim(), cmd, StringComparison.OrdinalIgnoreCase));
                if (twin != null) return new(AppsJsonIntent.Duplicate, $"the server already lists this program as \"{twin.Name}\"");
                draft.Appended.Add(NewEntry(draft, item));
                return null;
            }, (_, _) => true, access);         // a duplicate that has appeared since is seen by the change itself
        }

        /// <summary>One entry of ours removed. The server's own of the same name is not it.</summary>
        /// <param name="namesakes">Here and in the two below: the library's other games of that name, if any.</param>
        internal static AppsJsonEdit RemoveApp(string path, DiscoveredGame game, IReadOnlyList<DiscoveredGame>? namesakes = null) =>
            RemoveApp(path, game, namesakes, AppsJsonAccess.Default);

        internal static AppsJsonEdit RemoveApp(string path, DiscoveredGame game, IReadOnlyList<DiscoveredGame>? namesakes, AppsJsonAccess access)
        {
            var items = WithNamesakes(game, namesakes);
            return Edit(path, draft =>
            {
                if (Target(draft, items, out var entry) is { } no) return no;
                draft.Removed.Add(entry!.Index);
                return null;
            }, SameTarget(items), access);
        }

        /// <summary>Every entry that is certainly ours removed; the server's own, and those it cannot be told of, stay.</summary>
        internal static AppsJsonEdit ClearAll(string path) => ClearAll(path, AppsJsonAccess.Default);

        internal static AppsJsonEdit ClearAll(string path, AppsJsonAccess access)
        {
            return Edit(path, draft =>
            {
                draft.Removed.UnionWith(draft.Ours.Select(e => e.Index));
                foreach (var e in draft.Entries.Where(e => e.Owner == Owner.Unclear)) draft.Notes.Add($"\"{e.Name}\": it does not say whose it is, left as it is");
                return null;
            }, SameSet, access);

            static bool SameSet(Draft then, Draft now)
            {
                var left = now.Ours.ToList();
                return then.Ours.All(e => left.FindIndex(x => JsonNode.DeepEquals(e.App, x.App)) is >= 0 and var at && Take(left, at)) && left.Count == 0;
                static bool Take(List<Entry> list, int at) { list.RemoveAt(at); return true; }
            }
        }

        /// <summary>How one entry of ours starts its game: "cmd", our command in "detached", "working-dir".</summary>
        internal static AppsJsonEdit UpdateLaunch(string path, DiscoveredGame game, IReadOnlyList<DiscoveredGame>? namesakes = null) =>
            UpdateLaunch(path, game, namesakes, AppsJsonAccess.Default);

        internal static AppsJsonEdit UpdateLaunch(string path, DiscoveredGame game, IReadOnlyList<DiscoveredGame>? namesakes,
            AppsJsonAccess access, DiscoveredGame? previous = null)
        {
            var items = WithNamesakes(game, namesakes);
            if (previous != null) items[0] = Settle(game, previous: previous);
            return Edit(path, draft =>
                Target(draft, items, out var entry) ?? (SetLaunch(draft, entry!, items[0].Launch) ? null
                    : new(AppsJsonIntent.Ambiguous, $"\"{game.Name}\" has other commands, and which is StreamTweak's cannot be told")),
                SameTarget(items), access);
        }

        /// <summary>The name of one entry of ours, its picture, or both. Its ids stay, also when they came from the old name.</summary>
        internal static AppsJsonEdit UpdateAppLook(string path, DiscoveredGame game, string? newName, string? imagePath,
            IReadOnlyList<DiscoveredGame>? namesakes = null) => UpdateAppLook(path, game, newName, imagePath, namesakes, AppsJsonAccess.Default);

        internal static AppsJsonEdit UpdateAppLook(string path, DiscoveredGame game, string? newName, string? imagePath,
            IReadOnlyList<DiscoveredGame>? namesakes, AppsJsonAccess access)
        {
            var items = WithNamesakes(game, namesakes);
            return Edit(path, draft =>
            {
                if (Target(draft, items, out var entry) is { } no) return no;
                // Asked of the very version that is changed.
                if (!string.IsNullOrEmpty(newName) && draft.Lists(newName, otherThan: entry))
                    return new(AppsJsonIntent.Duplicate, $"the server already lists \"{newName}\"");
                if (!string.IsNullOrEmpty(newName))   SetText(draft, entry!, "name", newName);
                if (!string.IsNullOrEmpty(imagePath) && TextOf(entry!.App["image-path"]) == null)
                    return new(AppsJsonIntent.Ambiguous, "the current picture has an unknown format");
                if (!string.IsNullOrEmpty(imagePath)) SetText(draft, entry!, "image-path", imagePath);
                return null;
            }, SameTarget(items), access);
        }

        // ── Where apps.json is ────────────────────────────────────────────────

        /// <summary>What looking for it depends on. Only the tests bring their own.</summary>
        /// <param name="Folder">A known folder; "" when this PC has none.</param>
        /// <param name="HasFile">Null when that could not be found out.</param>
        /// <param name="InstallDir">Where the registry says a server is; null when it says nothing. Throws when it
        /// could not be asked.</param>
        /// <param name="DriveIsThere">Whether the drive of a path is.</param>
        internal sealed record Whereabouts(Func<Environment.SpecialFolder, string> Folder, Func<string, bool?> HasFile,
                                           Func<string, string?> InstallDir, Func<string, bool> DriveIsThere)
        {
            public static readonly Whereabouts Windows = new(Environment.GetFolderPath, ServerInstall.FileIsThere, app =>
            {
                foreach (string key in new[] { $@"SOFTWARE\{app}", $@"SOFTWARE\WOW6432Node\{app}" })
                {
                    using var opened = Registry.LocalMachine.OpenSubKey(key);
                    if (opened?.GetValue("InstallLocation") is string dir) return dir;
                }
                return null;
            }, path => Path.GetPathRoot(path) is { Length: > 0 } root && Directory.Exists(root));
        }

        /// <summary>
        /// Looks for apps.json in the known places, in the order they have always had. The first place that cannot be
        /// looked into ends the search: going on would find another server's file and take it for this one's. Its
        /// path is given all the same, so that whoever goes on with it is told what is wrong with it.
        /// </summary>
        internal static (AppsJsonPlace Place, string? Path, string Why) Locate() => Locate(Whereabouts.Windows);

        internal static (AppsJsonPlace Place, string? Path, string Why) Locate(Whereabouts at)
        {
            foreach (string app in _knownAppNames)
                foreach (var (folder, inside) in new[]
                {
                    (Environment.SpecialFolder.ApplicationData,        @"config\apps.json"), (Environment.SpecialFolder.ApplicationData,       "apps.json"),
                    (Environment.SpecialFolder.LocalApplicationData,   @"config\apps.json"), (Environment.SpecialFolder.LocalApplicationData,  "apps.json"),
                    (Environment.SpecialFolder.CommonApplicationData,  @"config\apps.json"), (Environment.SpecialFolder.CommonApplicationData, "apps.json"),
                    (Environment.SpecialFolder.ProgramFiles,           @"config\apps.json"), (Environment.SpecialFolder.ProgramFilesX86,       @"config\apps.json"),
                })
                {
                    string root = at.Folder(folder);
                    if (string.IsNullOrEmpty(root)) continue;       // or the path would be one below the current folder
                    string candidate = Path.Combine(root, app, inside);
                    if (at.HasFile(candidate) is not { } there) return (AppsJsonPlace.Unsure, candidate, "it could not be looked for in one of the folders");
                    if (there) return (AppsJsonPlace.Found, candidate, "");
                }

            foreach (string app in _knownAppNames)
            {
                string? dir;
                try { dir = at.InstallDir(app); }
                catch (Exception ex) { return (AppsJsonPlace.Unsure, null, $"the registry could not be read: {ex.Message}"); }
                if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir)) continue;
                string candidate = Path.Combine(dir, "config", "apps.json");
                bool? there = at.HasFile(candidate);
                if (there == true) return (AppsJsonPlace.Found, candidate, "");
                if (there == null || !at.DriveIsThere(dir)) return (AppsJsonPlace.Unsure, candidate, "the folder the server is installed in is not there now");
            }
            return (AppsJsonPlace.None, null, "");
        }
    }
}
