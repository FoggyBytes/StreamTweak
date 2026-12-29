using System;
using System.IO;
using System.Linq;
using Microsoft.Management.Infrastructure;

namespace StreamTweak
{
    public enum ServerInstallState
    {
        /// <summary>A streaming server Windows runs as a service, and everything about it checks out.</summary>
        Installed,
        /// <summary>Every question got its answer, and there is none, or none that qualifies.</summary>
        Absent,
        /// <summary>Something could not be asked. Never to be taken for <see cref="Absent"/>.</summary>
        Unknown,
    }

    /// <summary>
    /// Whether a streaming server is really installed (10.7.0): the checks StreamTweakService makes before it
    /// restarts one (10.0.0, SECURITY.md — keep the two in step), moved here from StreamingServerRestart so
    /// that the question "may the service write this apps.json in ProgramData?" has the same answer.
    ///
    /// <para>The service must be one of two names, run as LocalSystem, and its binary must be
    /// tools\sunshinesvc.exe with sunshine.exe beside the tools folder and config\apps.json in the same
    /// folder, under Program Files or ProgramData. Only an administrator can change a service's
    /// configuration: that is what makes its folder one to trust, not where the folder is.</para>
    ///
    /// <para>StreamTweakService compiles this file by link. Each side asks for itself. Nothing throws.</para>
    /// </summary>
    public static class ServerInstall
    {
        // Sunshine and Vibeshine install as SunshineService, Apollo and Vibepollo as ApolloService:
        // the name does not tell the fork, which is why the binary is checked (plan 8.0 / 10.0).
        public static readonly string[] Services = { "SunshineService", "ApolloService" };

        /// <summary>What the Service Control Manager keeps about a service.</summary>
        internal sealed record Config(string? PathName, string? StartName);

        /// <summary>Where the answers come from. The tests bring their own.</summary>
        /// <param name="Service">A service's configuration; null when there is no such service. Throws when it
        /// could not be asked.</param>
        /// <param name="HasFile">Whether a file is there; null when that could not be found out.</param>
        internal sealed record Source(Func<string, Config?> Service, Func<string, bool?> HasFile, string[] Roots)
        {
            // Program Files (both) and ProgramData, where the servers install. Not a trust boundary by
            // itself — ordinary users may create folders in ProgramData — but the service's binary path
            // comes from its configuration, which only an administrator can change.
            public static readonly Source Windows = new(ReadConfig, FileIsThere, new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            });
        }

        /// <param name="Folder">The server's folder, when it is installed.</param>
        /// <param name="Why">Otherwise why not, to follow the service's name in a log line.</param>
        public sealed record Verdict(ServerInstallState State, string? Folder, string Why);

        /// <summary>The checks on one of <see cref="Services"/>.</summary>
        public static Verdict Check(string service) => Check(service, null, Source.Windows);

        /// <summary>Whether this is the config\apps.json of an installed server.</summary>
        public static ServerInstallState Of(string appsJsonPath) => Of(appsJsonPath, Source.Windows);

        internal static ServerInstallState Of(string appsJsonPath, Source source)
        {
            bool all = true;
            foreach (string service in Services)
            {
                var state = Check(service, appsJsonPath, source).State;
                if (state == ServerInstallState.Installed) return state;
                if (state == ServerInstallState.Unknown) all = false;
            }
            return all ? ServerInstallState.Absent : ServerInstallState.Unknown;
        }

        /// <param name="only">When only one apps.json is of interest: a server in another folder is no answer
        /// to that, whatever else can or cannot be found out about it.</param>
        internal static Verdict Check(string service, string? only, Source source)
        {
            static Verdict No(string why) => new(ServerInstallState.Absent, null, why);
            static Verdict CannotTell(string why) => new(ServerInstallState.Unknown, null, why);

            Config? config;
            try { config = source.Service(service); }
            catch (Exception ex) { return CannotTell($"could not be read — {ex.Message}"); }
            if (config == null) return No("is not installed");
            // The service is there and Windows does not say what it runs: no answer, not "none".
            if (string.IsNullOrWhiteSpace(config.PathName)) return CannotTell("is not installed");

            string? folder = null;
            try
            {
                string? exe = BinaryOf(config.PathName);
                if (exe != null)
                {
                    exe = Path.GetFullPath(exe);
                    string? tools = Path.GetDirectoryName(exe);
                    if (string.Equals(Path.GetFileName(exe), "sunshinesvc.exe", StringComparison.OrdinalIgnoreCase)
                        && tools != null && string.Equals(Path.GetFileName(tools), "tools", StringComparison.OrdinalIgnoreCase))
                        folder = Path.GetDirectoryName(tools);
                }
            }
            catch { folder = null; }

            string? appsJson = folder == null ? null : Path.Combine(folder, "config", "apps.json");
            if (only != null && !string.Equals(appsJson, only, StringComparison.OrdinalIgnoreCase))
                return No($"runs from another folder ({config.PathName})");

            if (!string.Equals(config.StartName, "LocalSystem", StringComparison.OrdinalIgnoreCase))
            {
                string why = $"does not run as LocalSystem ({config.StartName})";
                return config.StartName == null ? CannotTell(why) : No(why);
            }

            string notOurs = $"is not a streaming server this service may restart ({config.PathName})";
            if (folder == null || !IsUnder(folder, source.Roots)) return No(notOurs);
            bool? server = source.HasFile(Path.Combine(folder, "sunshine.exe")), list = source.HasFile(appsJson!);
            if (server == false || list == false) return No(notOurs);
            return server == null || list == null ? CannotTell(notOurs) : new(ServerInstallState.Installed, folder, "");
        }

        private static Config? ReadConfig(string service)
        {
            using var session = CimSession.Create(null);
            var found = session.QueryInstances(@"root\cimv2", "WQL",
                $"SELECT PathName, StartName FROM Win32_Service WHERE Name = '{service}'").FirstOrDefault();
            return found == null ? null : new(found.CimInstanceProperties["PathName"]?.Value as string,
                                              found.CimInstanceProperties["StartName"]?.Value as string);
        }

        // Not File.Exists: that one answers false also when it could not look.
        internal static bool? FileIsThere(string path)
        {
            try { return !File.GetAttributes(path).HasFlag(FileAttributes.Directory); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch { return null; }
        }

        // The service's command line: a quoted path, or a bare one up to ".exe".
        private static string? BinaryOf(string pathName)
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

        private static bool IsUnder(string dir, string[] roots)
        {
            string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
            foreach (string root in roots)
            {
                string r = root.TrimEnd(Path.DirectorySeparatorChar);
                if (r.Length > 0 && full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
