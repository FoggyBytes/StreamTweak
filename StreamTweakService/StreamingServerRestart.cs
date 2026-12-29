using System.Diagnostics;
using System.ServiceProcess;
using StreamTweak;

namespace StreamTweakService;

/// <summary>
/// Restarts the streaming server's own Windows service so it rereads apps.json (10.0.0, the
/// Library tab's Sync and restart — SECURITY.md describes every check below; keep the two in step).
///
/// The caller names one of two fixed services and nothing else. This class then decides by itself
/// whether that service is a streaming server it may touch: its binary, read from the Service
/// Control Manager, must be tools\sunshinesvc.exe with sunshine.exe beside the tools folder and
/// config\apps.json in the same folder, under Program Files or ProgramData; it must run as
/// LocalSystem; and no client may be streaming. Stop and start go through the SCM only — the
/// server's own service stops it gracefully, and killing sunshine.exe would also trip the
/// crash-loop guard of Vibeshine and Vibepollo (§93.19).
/// </summary>
public static class StreamingServerRestart
{
    // sunshinesvc waits up to 20 s for the server to close before forcing it.
    private static readonly TimeSpan StopWait  = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);

    /// <summary>"OK", or "ERROR:&lt;reason&gt;" — the reason is a word the tray app maps to a message.</summary>
    public static string Restart(string? serviceName, Action<string> log)
    {
        string? name = ServerInstall.Services.FirstOrDefault(s => string.Equals(s, serviceName, StringComparison.OrdinalIgnoreCase));
        if (name == null) return "ERROR:not allowed";

        string? installDir = CheckedInstallDir(name, log);
        if (installDir == null) return "ERROR:no server";

        if (IsStreaming(installDir))
        {
            log($"RestartServer: {name} refused, a client is streaming");
            return "ERROR:streaming";
        }

        using var sc = new ServiceController(name);
        bool stopped = true;
        try
        {
            sc.Refresh();
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, StopWait);
            }
        }
        catch (Exception ex)
        {
            // A stop that did not finish is no reason to leave the server down: start is tried anyway.
            stopped = false;
            log($"RestartServer: stopping {name} did not finish — {ex.Message}");
        }

        try
        {
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, StartWait);
        }
        catch (Exception ex)
        {
            log($"RestartServer: starting {name} failed — {ex.Message}");
            return "ERROR:start failed";
        }

        log($"RestartServer: {name} restarted ({installDir})" + (stopped ? "" : ", after a stop that timed out"));
        return "OK";
    }

    /// <summary>
    /// The server folder behind the service, when every check passes; null otherwise (logged). The checks
    /// are in ServerInstall since 10.7.0: writing an apps.json in ProgramData asks the same question. Not
    /// installed and not to be found out are told apart there; here both mean no.
    /// </summary>
    private static string? CheckedInstallDir(string name, Action<string> log)
    {
        var found = ServerInstall.Check(name);
        if (found.Folder == null) log($"RestartServer: {name} {found.Why}");
        return found.Folder;
    }

    // The server holds UDP sockets only while a client streams (§65): the same probe the tray app
    // uses, asked again here because this is the last moment before the stream would be cut.
    private static bool IsStreaming(string installDir)
    {
        string server = Path.Combine(installDir, "sunshine.exe");
        var pids = new List<int>();
        foreach (var p in Process.GetProcessesByName("sunshine"))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, server, StringComparison.OrdinalIgnoreCase))
                    pids.Add(p.Id);
            }
            catch { /* exited meanwhile */ }
            finally { p.Dispose(); }
        }
        return pids.Count > 0 && UdpSockets.PortsOwnedBy(pids.ToArray()).Length > 0;
    }
}
