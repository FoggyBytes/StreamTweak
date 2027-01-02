using System;
using System.IO;
using System.Linq;

namespace StreamTweak.Mic
{
    /// <summary>
    /// Steam's own virtual microphone driver, as Steam leaves it on this PC (10.8.0). Shared by the tray
    /// app, which only looks whether it is there, and by the service, which installs it — compiled into
    /// both, the service does not reference this library.
    ///
    /// <para>⚠️ The service installs this one file or nothing: nobody passes it a path. SECURITY.md
    /// describes the checks; keep the two in step.</para>
    /// </summary>
    public static class SteamMicDriver
    {
        public const string HardwareId = @"ROOT\SteamStreamingMicrophone";

        private static readonly string Root = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);

        public static string InfPath { get; } = Path.Combine(Root, "Steam", "drivers", "Windows10", "x64", "SteamStreamingMicrophone.inf");

        /// <summary>Null when it may be installed, or why not.</summary>
        public static string? Problem() => Problem(InfPath, Root);

        internal static string? Problem(string inf, string root)
        {
            try
            {
                if (string.IsNullOrEmpty(root) || !File.Exists(inf)) return "not there";

                // Under Program Files only administrators write. A link on the way would lead elsewhere.
                string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                string path = Path.GetFullPath(inf);
                if (!path.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return "outside Program Files";
                for (string? p = path; p != null && p.Length > top.Length; p = Path.GetDirectoryName(p))
                    if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) return "a link";

                // The signature covers this text, and Windows checks it while installing.
                return File.ReadLines(path).Any(l => l.Split(',').Last().Trim().Equals(HardwareId, StringComparison.OrdinalIgnoreCase))
                    ? null : "another device's";
            }
            catch (Exception ex) { return ex.Message; }
        }
    }
}
