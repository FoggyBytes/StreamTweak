namespace StreamTweak.Tests;

/// <summary>The harness itself: a run logs in its own folder, and never in the user's debug.log.</summary>
public static class IsolationTests
{
    private static readonly string RealLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamTweak", "debug.log");

    // Taken before Program redirects anything: where the app logs when nobody redirects it.
    private static readonly string DefaultLog = DebugLogger.LogPath;

    /// <summary>Called first thing by Program, so that <see cref="DefaultLog"/> is the untouched default.</summary>
    public static void RememberDefaults() => _ = DefaultLog;

    public static IEnumerable<TestCase> Cases()
    {
        yield return new("H01", "Without a redirect the log is still %LOCALAPPDATA%\\StreamTweak\\debug.log", _ =>
            Check.Equal(RealLog, DefaultLog, "default log"));

        // With two logs of the test's own. That the real one is out of the way is H01's and the Runner's
        // to say, from the paths alone: it is never opened, not even to look.
        yield return new("H02", "A redirected line lands in the log it was redirected to, and in no other", dir =>
        {
            string before = DebugLogger.LogPath, first = dir.File("first.log"), second = dir.File("second.log");
            string one = $"isolation check {Guid.NewGuid():N}", two = $"isolation check {Guid.NewGuid():N}";
            try
            {
                DebugLogger.RedirectTo(first);
                DebugLogger.Log(one);
                DebugLogger.RedirectTo(second);
                DebugLogger.Log(two);
            }
            finally { DebugLogger.RedirectTo(before); }

            string inFirst = File.ReadAllText(first), inSecond = File.ReadAllText(second);
            Check.True(inFirst.Contains(one) && !inFirst.Contains(two), "the first log has its own line only");
            Check.True(inSecond.Contains(two) && !inSecond.Contains(one), "the second log has its own line only");
            Check.Equal(before, DebugLogger.LogPath, "back to the run's log");
        });

        yield return new("H03", "A redirected log keeps its format and still rolls at 5 MB", dir =>
        {
            string before = DebugLogger.LogPath, log = dir.File("rolled.log");
            try
            {
                DebugLogger.RedirectTo(log);
                DebugLogger.Log("first");
                byte[] head = File.ReadAllBytes(log);
                Check.True(head[0] == (byte)'[', "no BOM, starts with the timestamp");
                string big = new('x', 200_000);
                for (int i = 0; i < 30; i++) DebugLogger.Log(big);
                Check.True(File.Exists(log + ".1"), "the previous generation is there");
                Check.True(new FileInfo(log).Length < 5 * 1024 * 1024, "the current file is under the cap");
            }
            finally { DebugLogger.RedirectTo(before); }
        });

        yield return new("H04", "Each test has a new, empty folder under %TEMP%", dir =>
        {
            Check.True(dir.Path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase), "it is in %TEMP%");
            Check.Equal(0, Directory.GetFileSystemEntries(dir.Path).Length, "entries");
        });
    }
}
