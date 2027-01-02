using System;
using System.Collections.Generic;
using System.Linq;

namespace StreamTweak.Mic
{
    /// <summary>Windows' default recording device, one per role (0 console, 1 multimedia, 2 communications).</summary>
    internal interface IDefaultMicrophones
    {
        /// <summary>The device's id, or null when the role has none.</summary>
        string? Get(int role);
        bool Set(int role, string id);
        /// <summary>Whether the device is there and working.</summary>
        bool IsActive(string id);
    }

    /// <summary>
    /// Makes the virtual microphone the default one while a client's is in use, and puts the previous
    /// ones back (10.8.0).
    ///
    /// <para>The previous ones are written down BEFORE anything changes, and crossed out only once they
    /// are back: whatever ends StreamTweak in between, the next start finds them
    /// (<see cref="RestoreLeftOver"/>). Written down means read back: when it cannot be done, nothing is
    /// changed. A role the user changed meanwhile is theirs, and is left alone.</para>
    /// </summary>
    internal sealed class MicDefaultSwitch(IDefaultMicrophones windows, Func<string> load, Action<string> save)
    {
        private const int Roles = 3;

        // The one at startup runs beside the bridge, which may already be starting a microphone.
        private readonly object _lock = new();
        private bool _inUse;

        /// <summary>Whether the virtual microphone is the default one because it was put there here,
        /// until <see cref="Restore"/>.</summary>
        public bool Switch(string microphone)
        {
            lock (_lock) return _inUse = SwitchLocked(microphone);
        }

        /// <summary>The microphone is no longer in use: puts back what was written down.</summary>
        public void Restore()
        {
            lock (_lock)
            {
                _inUse = false;
                RestoreLocked();
            }
        }

        /// <summary>At startup, what a StreamTweak that was killed left changed. ⚠️ Nothing while a
        /// microphone is in use: the note is then its own, not a left over.</summary>
        public void RestoreLeftOver()
        {
            lock (_lock)
                if (!_inUse) RestoreLocked();
        }

        private bool SwitchLocked(string microphone)
        {
            // Left by a session that never ended: those are the real previous ones, and come back first.
            RestoreLocked();
            var (oursBefore, waiting) = Noted();

            var previous = new Dictionary<int, string>();
            var change = new List<int>();
            for (int role = 0; role < Roles; role++)
            {
                string? id = windows.Get(role);
                if (string.IsNullOrEmpty(id)) continue;
                if (!Same(id, microphone))
                {
                    previous[role] = id;
                    change.Add(role);
                }
                // Still on the virtual one because its own was unplugged: that one goes on waiting.
                // Otherwise it is there by the user's choice, with nothing to put back.
                else if (Same(oursBefore, microphone) && waiting.TryGetValue(role, out string? unplugged))
                    previous[role] = unplugged;
            }
            if (change.Count == 0) return previous.Count > 0;

            string note = microphone + "\n" + string.Join("\n", previous.Select(b => $"{b.Key}|{b.Value}"));
            save(note);
            if (load() != note)
            {
                DebugLogger.Log("[Mic] the default microphones could not be written down: left as they are");
                return false;
            }
            bool any = previous.Count > change.Count;
            foreach (int role in change)
                if (windows.Set(role, microphone)) any = true;
                else DebugLogger.Log($"[Mic] the default microphone (role {role}) could not be changed");
            return any;
        }

        private void RestoreLocked()
        {
            var (ours, previous) = Noted();
            if (previous.Count == 0) return;

            bool allBack = true;
            foreach (var (role, id) in previous)
            {
                string? now = windows.Get(role);
                // None at all: Windows' audio is not up yet, at sign-in after an abrupt end. Not the
                // user's doing, and the note waits for the next time.
                if (string.IsNullOrEmpty(now)) { allBack = false; continue; }
                if (!Same(now, ours)) continue;      // changed by the user meanwhile
                if (!windows.IsActive(id))
                {
                    DebugLogger.Log($"[Mic] the previous default microphone (role {role}) is not there now");
                    allBack = false;
                    continue;
                }
                if (!windows.Set(role, id)) allBack = false;
            }
            if (allBack) save("");
        }

        // First line the virtual microphone, then one "role|id" per line.
        private (string Ours, Dictionary<int, string> Previous) Noted()
        {
            var previous = new Dictionary<int, string>();
            string[] lines = (load() ?? "").Split('\n');
            foreach (string line in lines.Skip(1))
            {
                int bar = line.IndexOf('|');
                if (bar > 0 && int.TryParse(line[..bar], out int role) && role is >= 0 and < Roles)
                    previous[role] = line[(bar + 1)..];
            }
            return (lines[0], previous);
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
