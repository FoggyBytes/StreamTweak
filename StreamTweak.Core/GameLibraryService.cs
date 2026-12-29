namespace StreamTweak;

/// <summary>The document, local persistence and the need for a restart are separate outcomes.</summary>
public sealed record LibraryResult(bool Success, string Message, bool Pending = false, string Warning = "",
    AppsJsonEdit? Edit = null, bool NeedsName = false, long Revision = 0)
{
    public bool CanRestart => Success && Edit is { Confirmed: true, Error: null };
    public string Summary => Warning.Length == 0 ? Message : Message + " " + Warning;
}

public static class GameLibraryService
{
    private static readonly string CoverDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamTweak", "covers");
    private static readonly SemaphoreSlim SyncLock = new(1, 1);
    public static event Action? LibraryChanged;
    public static string LastNotice { get; private set; } = "";
    private static long _revision, _restarted;
    public static bool Pending => Interlocked.Read(ref _revision) != Interlocked.Read(ref _restarted);

    public static void Restarted(long revision)
    {
        Interlocked.Exchange(ref _restarted, revision);
        Notify();
    }

    private static void Notify()
    {
        try { LibraryChanged?.Invoke(); } catch { }
    }

    public static bool SaveChoice(Action<GameLibraryState> change, bool pending)
    {
        var state = GameLibraryState.Current;
        lock (state)
        {
            if (state.LoadFailed) return false;
            change(state);
            if (pending) Interlocked.Increment(ref _revision);
            if (state.Save()) return true;
            LastNotice = "Could not save your Library preferences. Changes are in memory only.";
            DebugLogger.Log("GameLibraryService: " + LastNotice);
            return false;
        }
    }

    private static async Task<LibraryResult> Run(Func<GameLibraryState, string, Task<LibraryResult>> work,
        string? expectedPath = null, bool sync = false, bool clear = false)
    {
        if (!await SyncLock.WaitAsync(sync ? TimeSpan.Zero : TimeSpan.FromSeconds(5)))
            return Report(new(false, "A sync is running. Please try again."), sync);
        try
        {
            var state = GameLibraryState.Current;
            if (state.LoadFailed && !(clear && state.BackUpUnreadable())) return Report(new(false, "Cannot read the local Library. Check gamelibrarystate.json before syncing."), sync);
            var (place, path, why) = SunshineSync.Locate();
            if (place != AppsJsonPlace.Found || path == null)
                return Report(new(false, place == AppsJsonPlace.None ? "Streaming server not found."
                    : "Cannot locate the server's apps.json. " + why), sync);
            if (expectedPath != null && !string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
                return Report(new(false, "The streaming server changed. Check its installation before syncing."), sync);
            return Report(await work(state, path), sync);
        }
        catch (Exception ex) { return Report(new(false, "Library operation failed. " + ex.Message), sync); }
        finally { SyncLock.Release(); }
    }

    private static LibraryResult Report(LibraryResult result, bool sync)
    {
        DebugLogger.Log("GameLibraryService: " + result.Summary);
        if (sync || result.Warning.Length > 0 || !result.Success)
            LastNotice = result.Success ? result.Warning : result.Summary;
        else LastNotice = "";
        if (sync || result.Pending) Notify();
        return result;
    }

    internal static string? ErrorOf(AppsJsonEdit edit, GameLibraryEntry entry) =>
        edit.Intent == AppsJsonIntent.TargetAbsent && !entry.Enabled ? null : edit.Error;

    private static LibraryResult FinishChoice(GameLibraryState state, GameLibraryEntry entry,
        AppsJsonEdit edit, Action commit, string done)
    {
        if (edit.Intent != AppsJsonIntent.TargetAbsent || ErrorOf(edit, entry) != null)
            return Finish(state, edit, commit, done);
        // An excluded title has no server command. Store the preference for its return.
        return SaveChoice(_ => commit(), pending: false)
            ? new(true, "Saved locally for when you include this game.", Edit: edit)
            : new(false, "Could not save your preference.", Edit: edit);
    }

    internal static LibraryResult Finish(GameLibraryState state, AppsJsonEdit edit, Action commit,
        string done, string warning = "", Func<bool>? save = null, long? revision = null)
    {
        if (!edit.Confirmed || edit.Error != null)
            return new(false, edit.Error ?? "The server did not confirm the change.", Edit: edit,
                NeedsName: edit.Intent == AppsJsonIntent.Duplicate && edit.Detail.Contains("already lists \"", StringComparison.Ordinal));

        lock (state)
        {
            commit();
            bool changed = edit.Intent == AppsJsonIntent.Applied;
            long current = changed ? Interlocked.Increment(ref _revision) : Interlocked.Read(ref _revision);
            // An Exclude made after planning was not in this document. Keep it pending.
            long applied = revision.HasValue && current != revision.Value + (changed ? 1 : 0) ? revision.Value : current;
            var warnings = new List<string>();
            if (warning.Length > 0) warnings.Add(warning);
            if (edit.Notes is { Count: > 0 }) warnings.Add($"Check the server list. {edit.Notes[0]}" +
                (edit.Notes.Count == 1 ? "" : $" ({edit.Notes.Count} notices in the log.)"));
            if (edit.Write?.BackupPending == true) warnings.Add("The server list is current, but its backup is pending.");
            if (!(save ?? state.Save)())
                return new(false, "The server list is current, but the local Library could not be saved. Retry before closing StreamTweak.",
                    true, string.Join(" ", warnings), edit, Revision: applied);
            return new(true, done, changed, string.Join(" ", warnings), edit, Revision: applied);
        }
    }

    public static Task<LibraryResult> PerformSyncAsync(string? expectedPath = null) => Run(async (state, path) =>
    {
        var scan = await Task.Run(GameLibraryScanner.Scan);
        var games = await SteamMetadataFetcher.EnrichAsync(scan.Games, state.Games);
        long revision = Interlocked.Read(ref _revision);
        var plan = await Task.Run(() => LibraryPlan.Prepare(state, scan, games));
        var activeKeys = plan.Rows.Where(r => !r.Retire && !r.Preserve && !r.Proposed.IsManual)
            .Select(r => LibraryPlan.Key(r.Proposed.ToLaunchGame())).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = games.Where(g => activeKeys.Contains(LibraryPlan.Key(g)))
            .GroupBy(LibraryPlan.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        if (active.Count > 0)
        {
            await CoverArtFetcher.FetchAllAsync(active, CoverDir);
            await StoreCoverFetcher.FetchAllAsync(active, CoverDir);
        }
        var edit = await Task.Run(() => SunshineSync.Sync(path, plan.Items(), CoverDir));
        string warning = plan.Incomplete.Count > 0
            ? $"Check these sources or duplicate entries ({string.Join(", ", plan.Incomplete)}). Unverified games were skipped or kept." : "";
        return Finish(state, edit, () => plan.Apply(state),
            $"Library synced. {edit.Added} added, {edit.Removed} removed.", warning, revision: revision);
    }, expectedPath, sync: true);

    public static Task<LibraryResult> ClearAsync(string? expectedPath = null) => Run(async (state, path) =>
    {
        var edit = await Task.Run(() => SunshineSync.ClearAll(path));
        return Finish(state, edit, () =>
        {
            state.AllowReset();
            state.Games = [];
            state.Retired = [];
            state.ExcludedGames = [];
            state.LastSyncUtc = null;
        }, "Library cleared.");
    }, expectedPath, sync: true, clear: true);

    internal static LibraryResult? Duplicate(GameLibraryState state, string exe, string name)
    {
        if (state.Games.Any(e => !string.IsNullOrWhiteSpace(e.ExePath)
            && StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(e.ExePath), Path.GetFullPath(exe))))
            return new(false, "This program is already in your Library.");
        return state.Games.Any(e => StringComparer.OrdinalIgnoreCase.Equals(e.Name.Trim(), name))
            ? new(false, "That name is taken. Choose a different name.", NeedsName: true) : null;
    }

    public static Task<LibraryResult> AddManualGameAsync(string exePath, string? requestedName = null) => Run(async (state, path) =>
    {
        string? name = requestedName?.Trim();
        if (name == null)
        {
            try { name = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).ProductName?.Trim(); } catch { }
            if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(exePath);
        }
        if (string.IsNullOrWhiteSpace(name)) return new(false, "Choose a name.", NeedsName: true);
        if (Duplicate(state, exePath, name) is { } refusal) return refusal;
        var entry = new GameLibraryEntry
        {
            Name = name, Store = "Manual", ExePath = exePath, InstallDir = Path.GetDirectoryName(exePath),
            IsManual = true, UserRenamed = requestedName != null
        };
        var edit = await Task.Run(() => SunshineSync.AddApp(path, entry.ToLaunchGame(), CoverDir,
            AppsJsonAccess.Default, recoverManual: true));
        return Finish(state, edit, () => state.Games = [.. state.Games, entry], edit.Intent == AppsJsonIntent.AlreadyThere
            ? "Already on the server. Restored the local entry." : $"Added \"{name}\" to the Library.");
    });

    private static bool Current(GameLibraryState state, GameLibraryEntry entry) => state.Games.Contains(entry);
    private static List<DiscoveredGame> NamesakesOf(GameLibraryState state, GameLibraryEntry entry) =>
        state.Games.Where(e => e != entry && StringComparer.OrdinalIgnoreCase.Equals(e.Name.Trim(), entry.Name.Trim()))
            .Select(e => e.ToLaunchGame()).ToList();
    private static LibraryResult Stale => new(false, "This game is missing or ambiguous. Refresh the Library and check its name.");

    internal static LibraryResult RemoveLocal(GameLibraryState state, GameLibraryEntry entry, string message, Func<bool>? save = null)
    {
        lock (state)
        {
            var previous = state.Games;
            state.Games = previous.Where(e => e != entry).ToList();
            if ((save ?? state.Save)()) return new(true, message);
            state.Games = previous;
            return new(false, "Could not save the local Library.");
        }
    }

    internal static bool IsLocalDuplicate(GameLibraryState state, GameLibraryEntry entry) =>
        entry.IsManual && state.Games.Any(e => e != entry && e.IsManual
            && StringComparer.OrdinalIgnoreCase.Equals(e.Name.Trim(), entry.Name.Trim())
            && StringComparer.OrdinalIgnoreCase.Equals(LibraryPlan.Key(e.ToLaunchGame()), LibraryPlan.Key(entry.ToLaunchGame())));

    public static Task<LibraryResult> RemoveGameAsync(GameLibraryEntry entry) => Run(async (state, path) =>
    {
        if (!Current(state, entry)) return Stale;
        bool duplicate = IsLocalDuplicate(state, entry);
        if (duplicate) return RemoveLocal(state, entry, "Removed the local duplicate. The other entry is unchanged.");
        var edit = await Task.Run(() => SunshineSync.RemoveApp(path, entry.ToLaunchGame(), NamesakesOf(state, entry)));
        if (entry.IsManual && edit.Intent == AppsJsonIntent.TargetAbsent)
            return RemoveLocal(state, entry, "Removed from the Library. Already absent from the server.");
        var result = Finish(state, edit, () =>
        {
            state.Games = state.Games.Where(e => e != entry).ToList();
            if (!entry.IsManual) state.ExcludedGames.Add(GameLibraryState.GetExclusionKey(entry));
        }, $"Removed \"{entry.Name}\".");
        if (result.Success) DeleteCustomCover(entry.CustomCover, state);
        return result;
    });

    public static Task<LibraryResult> SetLaunchChoiceAsync(GameLibraryEntry entry, string? choice,
        string? customCommand = null, string? customWorkingDir = null) => Run(async (state, path) =>
    {
        if (!Current(state, entry)) return Stale;
        var next = entry.Copy();
        next.LaunchChoice = choice;
        if (choice == GameLibraryEntry.ChoiceCustom)
        {
            if (string.IsNullOrWhiteSpace(customCommand)) return new(false, "Enter a command.");
            next.CustomCommand = customCommand.Trim();
            next.CustomWorkingDir = string.IsNullOrWhiteSpace(customWorkingDir) ? null : customWorkingDir.Trim();
        }
        var edit = await Task.Run(() => SunshineSync.UpdateLaunch(path, next.ToLaunchGame(), NamesakesOf(state, entry),
            AppsJsonAccess.Default, entry.ToLaunchGame()));
        return FinishChoice(state, entry, edit, () =>
        {
            entry.LaunchChoice = choice;
            entry.CustomCommand = next.CustomCommand;
            entry.CustomWorkingDir = next.CustomWorkingDir;
        }, "Launch command updated.");
    });

    public static Task<LibraryResult> RenameManualGameAsync(GameLibraryEntry entry, string newName) => Run(async (state, path) =>
    {
        if (!Current(state, entry) || !entry.IsManual) return Stale;
        newName = newName.Trim();
        if (newName.Length == 0) return new(false, "Enter a name.");
        if (state.Games.Any(x => x != entry && StringComparer.OrdinalIgnoreCase.Equals(x.Name.Trim(), newName)))
            return new(false, "Another game already has this name.");
        var edit = await Task.Run(() => SunshineSync.UpdateAppLook(path, entry.ToLaunchGame(), newName, null, NamesakesOf(state, entry)));
        return FinishChoice(state, entry, edit, () => { entry.Name = newName; entry.UserRenamed = true; }, "Name updated.");
    });

    public static Task<LibraryResult> SetCustomCoverAsync(GameLibraryEntry entry, string sourcePath) => Run(async (state, path) =>
    {
        if (!Current(state, entry) || !entry.IsManual) return Stale;
        byte[] bytes = await File.ReadAllBytesAsync(sourcePath);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant();
        string file = $"custom_{hash}.png";
        string image = Path.Combine(CoverDir, file);
        Directory.CreateDirectory(CoverDir);
        if (!File.Exists(image) && await StoreCoverFetcher.SaveBytesAsPngAsync(bytes, image) == 0 && !File.Exists(image))
            return new(false, "This picture could not be read.");
        var edit = await Task.Run(() => SunshineSync.UpdateAppLook(path, entry.ToLaunchGame(), null, image, NamesakesOf(state, entry)));
        string? previous = entry.CustomCover;
        var result = FinishChoice(state, entry, edit, () => entry.CustomCover = file, "Picture updated.");
        if (result.Success) DeleteCustomCover(previous, state);
        return result;
    });

    private static void DeleteCustomCover(string? fileName, GameLibraryState state)
    {
        if (string.IsNullOrEmpty(fileName) || !fileName.StartsWith("custom_", StringComparison.OrdinalIgnoreCase)) return;
        if (state.Games.Concat(state.Retired).Any(g => string.Equals(g.CustomCover, fileName, StringComparison.OrdinalIgnoreCase))) return;
        try { File.Delete(Path.Combine(CoverDir, Path.GetFileName(fileName))); } catch { }
    }
}
