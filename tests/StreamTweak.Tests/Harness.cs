using System.Diagnostics;

namespace StreamTweak.Tests;

/// <summary>A check that did not hold. Anything else thrown by a test is a failure too.</summary>
public sealed class CheckFailed(string message) : Exception(message);

/// <summary>A test that cannot run on this machine — reported as such, never as passed.</summary>
public sealed class Skipped(string why) : Exception(why);

public sealed record TestCase(string Id, string Name, Action<TestDir> Run);

/// <summary>
/// One test's own folder, made new under this run's folder in %TEMP%. Everything a test writes
/// goes in here.
/// </summary>
public sealed class TestDir(string path)
{
    public string Path { get; } = path;

    public string File(string name) => System.IO.Path.Combine(Path, name);
}

public static class Check
{
    public static void True(bool ok, string what)
    {
        if (!ok) throw new CheckFailed(what);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailed($"{what}: expected <{expected}>, got <{actual}>");
    }

    public static void Same(byte[] expected, byte[] actual, string what)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new CheckFailed($"{what}: the bytes differ ({expected.Length} expected, {actual.Length} found)");
    }
}

/// <summary>
/// Runs the cases one after another, each in its own folder, and removes only the folder this run
/// made. A failed case keeps its folder and says where it is.
/// </summary>
public static class Runner
{
    private const string Marker = "streamtweak-tests-run.txt";

    public static int Run(IReadOnlyList<TestCase> all, string[] args)
    {
        if (args.Contains("--list"))
        {
            foreach (var t in all) Console.WriteLine($"{t.Id,-6} {t.Name}");
            return 0;
        }

        var duplicate = all.GroupBy(t => t.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null) return CannotRun($"two tests are called {duplicate.Key}");

        var wanted = all.Where(t => args.Length == 0 || args.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        var unknown = args.Where(a => all.All(t => !t.Id.Equals(a, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0) return CannotRun($"no such test: {string.Join(", ", unknown)}");

        // The app's real log, read before anything can write: no test may ever log there.
        string realLog = DebugLogger.LogPath;
        string root = Path.Combine(Path.GetTempPath(), "StreamTweak.Tests", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        try
        {
            if (Directory.Exists(root)) return CannotRun($"{root} is already there");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, Marker), "Made by StreamTweak.Tests; safe to delete.");
        }
        catch (Exception ex) { return CannotRun($"no temporary folder: {ex.Message}"); }

        DebugLogger.RedirectTo(Path.Combine(root, "logs", "debug.log"));
        if (string.Equals(DebugLogger.LogPath, realLog, StringComparison.OrdinalIgnoreCase))
            return CannotRun("the log is still the real one");

        int passed = 0, failed = 0, skipped = 0;
        var clock = Stopwatch.StartNew();
        foreach (var t in wanted)
        {
            var dir = new TestDir(Path.Combine(root, t.Id));
            Directory.CreateDirectory(dir.Path);
            long from = clock.ElapsedMilliseconds;
            string verdict, detail = "";
            try { t.Run(dir); passed++; verdict = "PASS"; }
            catch (Skipped ex) { skipped++; verdict = "SKIP"; detail = ex.Message; }
            catch (Exception ex)
            {
                failed++; verdict = "FAIL";
                detail = (ex is CheckFailed ? ex.Message : ex.ToString()) + $"\n         folder kept: {dir.Path}";
            }
            Console.WriteLine($"{verdict}  {t.Id,-6} {t.Name}  ({clock.ElapsedMilliseconds - from} ms)");
            if (detail.Length > 0) Console.WriteLine($"         {detail}");
        }

        Console.WriteLine();
        Console.WriteLine($"{passed} passed, {failed} failed, {skipped} skipped, of {wanted.Count}");
        if (failed == 0) RemoveOwn(root);
        return failed == 0 ? 0 : 1;
    }

    // Only a folder carrying this run's marker is ever removed.
    private static void RemoveOwn(string root)
    {
        try
        {
            if (File.Exists(Path.Combine(root, Marker))) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) { Console.WriteLine($"The temporary folder stays: {root} ({ex.Message})"); }
    }

    private static int CannotRun(string why)
    {
        Console.Error.WriteLine($"The tests did not run: {why}");
        return 2;
    }
}
