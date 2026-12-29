namespace StreamTweak;

/// <summary>A frozen proposal. Scanning and editing apps.json never mutate live Library rows.</summary>
internal sealed class LibraryPlan
{
    internal sealed record Row(GameLibraryEntry? Live, GameLibraryEntry Proposed, bool Preserve, bool Retire)
    {
        internal LibraryItem Item => new(Proposed.ToLaunchGame(), !Retire && Proposed.Enabled,
            Live?.Name, Preserve, Live?.IsManual == true ? null : Live?.ToLaunchGame());
    }

    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    internal readonly List<Row> Rows = new();
    internal readonly HashSet<string> Incomplete = new(Same);
    private readonly List<GameLibraryEntry> _archive = new();
    private readonly List<LibraryItem> _withdrawals = new();
    internal List<LibraryItem> Items() => [.. Rows.Select(row => row.Item), .. _withdrawals];

    // A native store key survives a move. An executable path can link successive scans in
    // the same installation, but never carries preferences to another installation by name.
    internal static string? Id(DiscoveredGame game)
    {
        string? value = game.SteamAppId ?? game.StoreId ?? game.LaunchId;
        if (!string.IsNullOrWhiteSpace(value)) return game.Store + ":" + value;
        return null;
    }

    internal static string Key(DiscoveredGame game) => Id(game)
        ?? (game.Store + "|path|" + (string.IsNullOrWhiteSpace(game.ExePath)
            ? "" : Path.GetFullPath(game.ExePath)) + (game.ManualVariant == null ? "" : "|variant|" + game.ManualVariant));

    internal static string ServerKey(DiscoveredGame game) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Key(game).ToUpperInvariant())));

    private static string? XboxPackage(string? id) => id?.Split('!')[0];

    // A partial Xbox ID can be upgraded only for the same package and application. Different
    // full publisher IDs are never equivalent. An ambiguous fallback must not receive a choice.
    internal static bool XboxMatch(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        string[] x = a.Split('!', 2), y = b.Split('!', 2);
        if (x.Length == 2 && y.Length == 2 && !Same.Equals(x[1], y[1])) return false;
        return Same.Equals(x[0], y[0]) || Same.Equals(x[0].Split('_')[0], y[0].Split('_')[0])
            && (!x[0].Contains('_') || !y[0].Contains('_'));
    }

    private static bool Downgrade(string? old, string? next) =>
        (XboxPackage(old)?.Contains('_') == true && XboxPackage(next)?.Contains('_') != true)
        || (old?.Contains('!') == true && next?.Contains('!') != true);

    // Independent evidence is required: a source that listed successfully AND a readable
    // parent library that no longer contains this installation. Never infer absence via Exists.
    internal static bool Gone(GameLibraryEntry entry, GameLibraryScanner.ScanReport scan)
    {
        if (!scan.Complete.Contains(entry.Store) || scan.Partial.Contains(entry.Store)
            || scan.UncertainGames.Contains(Key(entry.ToLaunchGame()))
            || string.IsNullOrWhiteSpace(entry.InstallDir) || !Path.IsPathFullyQualified(entry.InstallDir)) return false;
        try
        {
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.InstallDir));
            if (entry.Store == "Xbox" && Same.Equals(Path.GetFileName(folder), "Content"))
                folder = Path.GetDirectoryName(folder)!;
            string? parent = Path.GetDirectoryName(folder);
            if (parent == null || (entry.Store is "Steam" or "Xbox" && !scan.Libraries.Contains(parent))) return false;
            if (entry.Store == "Steam" && scan.SteamLibraries.Contains(parent) &&
                entry.SteamAppId is { Length: > 0 } id && id.All(char.IsAsciiDigit))
            {
                string manifests = Path.GetDirectoryName(parent)!;
                // Saves and workshop files often outlive the Steam manifest.
                if (!Directory.Exists(parent)) return false;
                string manifest = Path.Combine(manifests, $"appmanifest_{id}.acf");
                if (Directory.EnumerateFileSystemEntries(manifests).Any(file => Same.Equals(file, manifest))) return false;
                try { File.GetAttributes(manifest); }
                catch (FileNotFoundException) { return true; }
                return false;
            }
            if (Directory.EnumerateFileSystemEntries(parent).Any(child => Same.Equals(child, folder))) return false;
            try { File.GetAttributes(folder); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return Directory.Exists(parent); }
        }
        catch { /* missing parent, offline drive or permission denied */ }
        return false;
    }

    internal static LibraryPlan Prepare(GameLibraryState state, GameLibraryScanner.ScanReport scan,
        List<DiscoveredGame> filtered, Func<string, bool>? readable = null)
    {
        readable ??= Directory.Exists;
        var plan = new LibraryPlan();
        plan._archive.AddRange(state.Retired);
        var live = state.Games.ToList();
        // 10.6.2 sometimes saved the same manual entry twice even though the server
        // accepted it only once. Collapse identical copies, never conflicting choices.
        foreach (var group in live.Where(x => x.IsManual).GroupBy(e => System.Text.Json.JsonSerializer.Serialize(e)).ToList())
            foreach (var extra in group.Skip(1)) live.Remove(extra);
        var duplicateKeys = live.GroupBy(e => Key(e.ToLaunchGame()), Same)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(Same);
        var available = live.Where(x => !x.IsManual).Concat(state.Retired).ToList();
        var existing = available.ToLookup(e => Key(e.ToLaunchGame()), Same);
        var matched = new HashSet<GameLibraryEntry>();
        // Reserve established manual, offline and unambiguous names. On legacy duplicates
        // use an explicit store label instead of silently assigning one game's command.
        var duplicates = live.GroupBy(e => e.Name.Trim(), Same).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(Same);
        var names = new HashSet<string>(live.Select(e => e.Name.Trim()), Same);
        var excluded = new HashSet<string>(state.ExcludedGames, Same);
        var discoveries = filtered.GroupBy(Key, Same).Select(g => g.First()).ToList();
        var seen = scan.Games.Select(Key).ToHashSet(Same);
        var kept = discoveries.Select(Key).ToHashSet(Same);

        foreach (var group in existing.Where(g => g.Count() > 1)) duplicateKeys.Add(group.Key);

        // Preserve the name of the established owner. Give newcomers deterministic, distinct
        // display names even when two stores supply exactly the same title.
        string Reserve(string title, string store)
        {
            if (names.Add(title)) return title;
            string candidate = $"{title} ({store})";
            for (int n = 2; !names.Add(candidate); n++) candidate = $"{title} ({store} {n})";
            return candidate;
        }

        foreach (var game in discoveries.OrderBy(Key, Same))
        {
            if (duplicateKeys.Contains(Key(game))) continue;
            var old = existing[Key(game)].SingleOrDefault();
            if (old == null && !string.IsNullOrEmpty(game.InstallDir) && game.Store is "EA App" or "Epic Games")
            {
                var inFolder = available.Where(x => !state.Retired.Contains(x) && Same.Equals(x.Store, game.Store)
                    && Same.Equals(x.InstallDir, game.InstallDir)
                    && (Id(x.ToLaunchGame()) == null || Id(game) == null)).ToList();
                if (inFolder.Count > 1 || (inFolder.Count > 0 && discoveries.Count(x => x.Store == game.Store
                    && Same.Equals(x.InstallDir, game.InstallDir)) > 1))
                    throw new InvalidDataException("Several store entries refer to the same installation. Check the game folder.");
                old = inFolder.SingleOrDefault();
            }
            if (game.Store == "Xbox" && old == null)
            {
                var possible = available.Where(x => x.Store == "Xbox" && XboxMatch(x.StoreId, game.StoreId)).ToList();
                if (possible.Count > 1 || (possible.Count == 1 && discoveries.Count(x => x.Store == "Xbox"
                    && XboxMatch(x.StoreId, possible[0].StoreId)) > 1))
                    throw new InvalidDataException("Ambiguous Xbox package. Try syncing after the package list refreshes.");
                old = possible.SingleOrDefault();
            }
            if (old != null && !matched.Add(old)) throw new InvalidDataException("A game matched several installations.");
            bool retired = old != null && plan._archive.Contains(old);
            if (excluded.Contains(GameLibraryState.KeyFor(game)) ||
                (old != null && excluded.Contains(GameLibraryState.GetExclusionKey(old))))
            {
                if (old != null && !retired) plan.Rows.Add(new(old, old.Copy(), false, true));
                continue;
            }

            if (string.IsNullOrWhiteSpace(game.Name) || string.IsNullOrWhiteSpace(game.ExePath)
                || scan.UncertainGames.Contains(Key(game))
                || (game.Store == "Xbox" && (XboxPackage(game.StoreId)?.Contains('_') != true || game.StoreId?.Contains('!') != true))
                || (old != null && Id(old.ToLaunchGame()) != null && Id(game) == null)
                || (game.InstallDir != null && !readable(game.InstallDir))
                || (old != null && (game.Store == "Xbox" && Downgrade(old.StoreId, game.StoreId)
                    || old.LaunchId != null && game.LaunchId == null
                    || old.GameExePath != null && game.GameExePath == null && game.Store != "GOG")))
            {
                plan.Incomplete.Add(game.Store);
                if (old != null && !retired) plan.Rows.Add(new(old, old.Copy(), old.Enabled, false));
                continue;
            }

            if (retired) plan._archive.Remove(old!);
            var proposed = old?.Copy() ?? new GameLibraryEntry();
            string title = proposed.UserRenamed ? proposed.Name : game.Name.Trim();
            // Keep a disambiguated title stable on subsequent scans.
            if (old != null && !retired && duplicates.Contains(old.Name.Trim()))
                proposed.Name = Reserve(title, game.Store);
            else if (old != null && !retired && (Same.Equals(title, old.Name)
                || old.Name.StartsWith(title + " (" + game.Store, StringComparison.OrdinalIgnoreCase)))
                proposed.Name = old.Name;
            else if (old != null && !retired && names.Contains(title))
                proposed.Name = old.Name;
            else proposed.Name = Reserve(title, game.Store);
            proposed.Refresh(game);
            plan.Rows.Add(new(retired ? null : old, proposed, false, false));
        }

        foreach (var old in live.Where(x => !matched.Contains(x)))
        {
            // Legacy emulator profiles may share a binary. Keep their discriminator stable
            // across renames and reboots, without allowing a second add of the same program.
            if (old.IsManual && old.ManualVariant == null && !string.IsNullOrWhiteSpace(old.ExePath)
                && duplicateKeys.Contains(Key(old.ToLaunchGame())) && !duplicates.Contains(old.Name.Trim()))
            {
                var profile = old.Copy();
                profile.ManualVariant = old.Name.Trim();
                plan.Rows.Add(new(old, profile, false, false));
                continue;
            }
            if (duplicateKeys.Contains(Key(old.ToLaunchGame())) || (Id(old.ToLaunchGame()) == null && string.IsNullOrWhiteSpace(old.ExePath)))
            {
                plan.Incomplete.Add(old.Store);
                plan.Rows.Add(new(old, old.Copy(), true, false));
                continue;
            }
            if (old.IsManual)
            {
                var proposed = old.Copy();
                if (duplicates.Contains(old.Name.Trim())) proposed.Name = Reserve(old.Name, old.Store);
                plan.Rows.Add(new(old, proposed, false, false));
                continue;
            }
            string key = Key(old.ToLaunchGame());
            bool filteredOut = old.SteamAppId != null && seen.Contains(key) && !kept.Contains(key);
            bool remove = filteredOut || Gone(old, scan);
            if (!remove) plan.Incomplete.Add(old.Store);
            plan.Rows.Add(new(old, old.Copy(), !remove && old.Enabled, remove));
        }
        // A Steam tool explicitly filtered out of the scan may still have a managed server
        // entry from a previous version, even if it is missing from local state.
        var known = live.Select(e => Key(e.ToLaunchGame())).ToHashSet(Same);
        foreach (var group in scan.Games.Where(g => g.SteamAppId != null).GroupBy(Key, Same))
            if (!known.Contains(group.Key) && !kept.Contains(group.Key))
                plan._withdrawals.Add(new(group.First(), Listed: false));
        return plan;
    }

    // Called only after the server document is confirmed. Update existing instances without
    // writing back the captured Enabled bit: Exclude might have changed while we were waiting.
    internal void Apply(GameLibraryState state)
    {
        var next = new List<GameLibraryEntry>();
        foreach (var row in Rows)
        {
            var game = row.Live ?? row.Proposed;
            if (row.Retire)
            {
                if (Id(game.ToLaunchGame()) != null && (!game.Enabled || game.UserRenamed || game.CustomCover != null
                    || game.CustomCommand != null || game.LaunchChoice != null))
                    _archive.Add(game);
                continue;
            }
            if (row.Live != null && !row.Preserve)
            {
                game.Name = row.Proposed.Name;
                game.ManualVariant = row.Proposed.ManualVariant;
                game.Refresh(row.Proposed.ToLaunchGame());
            }
            next.Add(game);
        }
        state.Retired = _archive;
        state.Games = next.OrderBy(g => g.Name, Same).ToList();
        state.LastSyncUtc = DateTime.UtcNow;
    }
}
