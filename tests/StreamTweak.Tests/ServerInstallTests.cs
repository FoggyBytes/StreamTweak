namespace StreamTweak.Tests;

/// <summary>
/// ServerInstall (10.7.0): when a streaming server counts as installed, for a write in ProgramData and for
/// the restart. Services and files are made up; no real one is asked about.
/// </summary>
public static class ServerInstallTests
{
    private const string Data = @"X:\ProgramData", Programs = @"X:\Program Files";
    private static readonly string[] Roots = { Programs, @"X:\Program Files (x86)", Data };

    private static string Service(string folder) => $"\"{folder}\\tools\\sunshinesvc.exe\" --service";

    /// <summary>One made-up PC. A service or a file whose value is an exception, or null, cannot be asked about.</summary>
    private sealed class Pc
    {
        public readonly Dictionary<string, Func<ServerInstall.Config?>> Services = new();
        public readonly Dictionary<string, bool?> Files = new(StringComparer.OrdinalIgnoreCase);

        public Pc With(string service, string? pathName, string? account = "LocalSystem")
        {
            Services[service] = () => new(pathName, account);
            return this;
        }

        public Pc Broken(string service) { Services[service] = () => throw new InvalidOperationException("no answer"); return this; }

        public Pc Holding(string folder, bool? server = true, bool? list = true)
        {
            Files[folder + @"\sunshine.exe"] = server;
            Files[folder + @"\config\apps.json"] = list;
            return this;
        }

        public ServerInstall.Source Source => new(
            s => Services.TryGetValue(s, out var c) ? c() : null, f => Files.TryGetValue(f, out var there) ? there : false, Roots);
    }

    public static IEnumerable<TestCase> Cases()
    {
        yield return new("T60", "ProgramData: only the very config\\apps.json of an installed server", _ =>
        {
            const string sunshine = Data + @"\Sunshine", apollo = Data + @"\Apollo", list = sunshine + @"\config\apps.json";
            var pc = new Pc().With("SunshineService", Service(sunshine)).Holding(sunshine);
            Is(ServerInstallState.Installed, pc, list, "installed there");
            Is(ServerInstallState.Installed, pc, list.ToUpperInvariant(), "whatever the case");
            Is(ServerInstallState.Absent, pc, sunshine + @"\apps.json", "beside the config folder");
            Is(ServerInstallState.Absent, pc, sunshine + @"\old\config\apps.json", "further down");
            Is(ServerInstallState.Absent, pc, apollo + @"\config\apps.json", "another server's name");
            Is(ServerInstallState.Absent, new Pc(), list, "no server at all");

            // Two servers: the second one is found too.
            Is(ServerInstallState.Installed, new Pc().With("SunshineService", Service(Programs + @"\Sunshine")).Holding(Programs + @"\Sunshine")
                .With("ApolloService", Service(apollo)).Holding(apollo), apollo + @"\config\apps.json", "the second server");

            Is(ServerInstallState.Absent, new Pc().With("SunshineService", Service(sunshine), "NT AUTHORITY\\LocalService").Holding(sunshine), list, "another account");
            Is(ServerInstallState.Absent, new Pc().With("SunshineService", $"\"{sunshine}\\sunshinesvc.exe\"").Holding(sunshine), list, "another binary");
            Is(ServerInstallState.Absent, new Pc().With("SunshineService", Service(sunshine)).Holding(sunshine, server: false), list, "no sunshine.exe");
            Is(ServerInstallState.Absent, new Pc().With("OtherService", Service(sunshine)).Holding(sunshine), list, "a service of another name");
        });

        yield return new("T67", "What cannot be found out is never \"not installed\"", _ =>
        {
            const string sunshine = Data + @"\Sunshine", list = sunshine + @"\config\apps.json", elsewhere = Programs + @"\Sunshine";
            Is(ServerInstallState.Unknown, new Pc().Broken("SunshineService"), list, "the first service cannot be asked about");
            Is(ServerInstallState.Unknown, new Pc().Broken("ApolloService"), list, "the second cannot");
            Is(ServerInstallState.Unknown, new Pc().With("SunshineService", Service(elsewhere)).Holding(elsewhere).Broken("ApolloService"), list, "one elsewhere, one unknown");
            Is(ServerInstallState.Unknown, new Pc().With("SunshineService", null), list, "a service that does not say what it runs");
            Is(ServerInstallState.Unknown, new Pc().With("SunshineService", Service(sunshine), null).Holding(sunshine), list, "nor as whom");
            Is(ServerInstallState.Unknown, new Pc().With("SunshineService", Service(sunshine)).Holding(sunshine, server: null), list, "sunshine.exe cannot be looked for");
            Is(ServerInstallState.Unknown, new Pc().With("SunshineService", Service(sunshine)).Holding(sunshine, list: null), list, "nor apps.json");

            // But one certain yes is a yes, and trouble in another server's folder is not about this file.
            Is(ServerInstallState.Installed, new Pc().With("ApolloService", Service(sunshine)).Holding(sunshine).Broken("SunshineService"), list, "found all the same");
            Is(ServerInstallState.Absent, new Pc().With("SunshineService", Service(elsewhere)).Holding(elsewhere, server: null, list: null), list, "trouble elsewhere");
        });

        yield return new("T67c", "Whether a file is there: yes, no, and cannot tell", dir =>
        {
            string file = dir.File("a.txt");
            File.WriteAllText(file, "a");
            Check.Equal((bool?)true, ServerInstall.FileIsThere(file), "a file");
            Check.Equal((bool?)false, ServerInstall.FileIsThere(dir.File("b.txt")), "no such file");
            Check.Equal((bool?)false, ServerInstall.FileIsThere(Path.Combine(dir.Path, "no", "such", "folder.txt")), "no such folder");
            Check.Equal((bool?)false, ServerInstall.FileIsThere(dir.Path), "a folder");
            Check.Equal((bool?)null, ServerInstall.FileIsThere(dir.File("a|b.txt")), "a question Windows does not take");
        });

        yield return new("T67b", "The restart: the same yes, no and log line as before the checks were moved", _ =>
        {
            string[] folders = { Programs + @"\Sunshine", Data + @"\Apollo", @"X:\Program Files (x86)\Vibeshine", @"X:\Games\Sunshine", Programs + "Evil\\Sunshine" };
            var paths = new List<string?> { null, "", "   ", "\"", "nothing.txt", "\"\"", @"tools\sunshinesvc.exe", @"X:\sunshinesvc.exe" };
            foreach (string f in folders)
            {
                paths.Add(Service(f));
                paths.Add($"{f}\\tools\\sunshinesvc.exe --service");         // not quoted
                paths.Add($"\"{f}\\TOOLS\\SunshineSvc.EXE\"");
                paths.Add($"\"{f}\\bin\\sunshinesvc.exe\"");
                paths.Add($"\"{f}\\tools\\other.exe\"");
                paths.Add($"\"{f}\\tools\\..\\tools\\sunshinesvc.exe\"");
            }

            int compared = 0, yes = 0;
            foreach (string? path in paths)
                foreach (string? account in new[] { "LocalSystem", "localsystem", "NT AUTHORITY\\NetworkService", null })
                    foreach (bool? server in new bool?[] { true, false, null })
                        foreach (bool? list in new bool?[] { true, false, null })
                        {
                            var pc = new Pc().With("SunshineService", path, account);
                            foreach (string f in folders) pc.Holding(f, server, list);
                            Same(pc);
                        }
            Same(new Pc());
            Same(new Pc().Broken("SunshineService"));
            Check.True(yes > 0 && yes < compared, $"both answers were met ({yes} of {compared})");
            Console.WriteLine($"         {compared} services compared, {yes} accepted");

            void Same(Pc pc)
            {
                var (folder, why) = Before("SunshineService", pc.Source);
                var now = ServerInstall.Check("SunshineService", null, pc.Source);
                Check.Equal(folder, now.Folder, "folder");
                Check.Equal(why, now.Why, "why not");
                Check.Equal(folder != null, now.State == ServerInstallState.Installed, "state");
                compared++;
                if (folder != null) yes++;
            }
        });
    }

    private static void Is(ServerInstallState expected, Pc pc, string path, string what) =>
        Check.Equal(expected, ServerInstall.Of(path, pc.Source), what);

    /// <summary>
    /// StreamingServerRestart.CheckedInstallDir as it was up to 9bbde1f, to compare with. Changed only in where
    /// the answers come from (File.Exists said false when it could not look) and in giving the log line back.
    /// </summary>
    private static (string? Folder, string Why) Before(string name, ServerInstall.Source source)
    {
        string? pathName = null, startName = null;
        try
        {
            var svc = source.Service(name);
            pathName  = svc?.PathName;
            startName = svc?.StartName;
        }
        catch (Exception ex) { return (null, $"could not be read — {ex.Message}"); }
        if (string.IsNullOrWhiteSpace(pathName)) return (null, "is not installed");

        if (!string.Equals(startName, "LocalSystem", StringComparison.OrdinalIgnoreCase))
            return (null, $"does not run as LocalSystem ({startName})");

        string? exe = BinaryOf(pathName);
        string? installDir = null;
        try
        {
            if (exe != null)
            {
                exe = Path.GetFullPath(exe);
                string? tools = Path.GetDirectoryName(exe);
                if (string.Equals(Path.GetFileName(exe), "sunshinesvc.exe", StringComparison.OrdinalIgnoreCase)
                    && tools != null && string.Equals(Path.GetFileName(tools), "tools", StringComparison.OrdinalIgnoreCase))
                    installDir = Path.GetDirectoryName(tools);
            }
        }
        catch { installDir = null; }

        bool Exists(string file) => source.HasFile(file) == true;
        if (installDir == null || !IsUnderTrustedRoot(installDir)
            || !Exists(Path.Combine(installDir, "sunshine.exe"))
            || !Exists(Path.Combine(installDir, "config", "apps.json")))
            return (null, $"is not a streaming server this service may restart ({pathName})");
        return (installDir, "");

        static string? BinaryOf(string pathName)
        {
            string p = pathName.Trim();
            if (p.StartsWith('"'))
            {
                int end = p.IndexOf('"', 1);
                return end > 1 ? p.Substring(1, end - 1) : null;
            }
            int exe = p.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exe > 0 ? p.Substring(0, exe + 4) : null;
        }

        bool IsUnderTrustedRoot(string dir)
        {
            string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
            foreach (string root in source.Roots)
            {
                string r = root.TrimEnd(Path.DirectorySeparatorChar);
                if (r.Length > 0 && full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
