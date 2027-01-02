# Security Policy

## Supported versions

Only the **latest release** on the [Releases page](https://github.com/FoggyBytes/StreamTweak/releases) receives fixes. StreamTweak shows when a newer release is out.

## Reporting a vulnerability

Please **do not open a public issue** for a security problem.

Report it privately through GitHub: **[Report a vulnerability](https://github.com/FoggyBytes/StreamTweak/security/advisories/new)** (Security tab → *Report a vulnerability*). Include the version, what an attacker can do, and the steps to reproduce it.

StreamTweak is maintained by one person, so there is no fixed response time — but a security report is read before anything else, and you will get an answer in the advisory thread. Fixes ship as a normal release, with the advisory published once users have had the update available.

## Security-relevant design

StreamTweak runs on the PC you stream **from**. It is made of three parts:

- **`StreamTweakUI.exe`** — the tray app, running as the signed-in user, **without administrator rights**.
- **`StreamTweakService.exe`** — a Windows service running as **LocalSystem**, which performs the few operations that need administrator rights.
- **`StreamTweak.Core.dll`** — shared code, loaded by the tray app.

### Why a LocalSystem service, and what it will do

Changing a network adapter's link speed needs administrator rights. Asking for them with a UAC prompt every time a stream starts — on a PC nobody is sitting at — would make the feature useless, so StreamTweak follows the usual Windows pattern: **the administrator consents once, at installation**, and a small service does the privileged work afterwards. It is not a way around UAC: the service can only be installed by an administrator, through the setup's own elevation prompt, and it is listed in *Services* as **StreamTweak Speed Service**.

The service accepts requests only through a local named pipe (`StreamTweakService`), never from the network, and it does not run arbitrary commands. It knows a fixed set of operations, each checked before it runs:

| Operation | What it may touch |
|---|---|
| Set the link speed | The `*SpeedDuplex` property of an existing network adapter — only to a value its driver lists — then restarts that adapter |
| Replace the streaming server's `apps.json` | Only an existing valid `apps.json` below a supported server folder under Program Files or ProgramData. ProgramData also requires the installed service's exact configuration path and a check for file and directory links. |
| Swap / restore the host's tile pictures | Only `desktop.png` and `steam.png` in the `assets` folder of one of those servers, keeping a backup of the originals — and only with the two pictures StreamTweak installs beside the service |
| Scan for and install Windows updates | Through the Windows Update Agent, only when asked |
| Set up the virtual microphone (10.8.0) | Only Steam's own `SteamStreamingMicrophone.inf`, from Steam's folder under Program Files, only when asked from *Setup › Microphone* — see *Shared microphone* below |
| Read GPU power | Read-only NVIDIA readings (NVML) for the session history; it never sets a limit |
| Restart the streaming server (10.0.0) | Only the service named `SunshineService` or `ApolloService`, only when its own binary is `tools\sunshinesvc.exe` inside the folder of the server whose `apps.json` StreamTweak writes, and only through the Service Control Manager — see *Sync and restart* below |

**Only StreamTweak's own tray app may talk to it.** Any signed-in user can open the pipe, but the service then asks Windows which process is on the other end and refuses every request unless that process is the `StreamTweakUI.exe` installed **next to the service**, in the Program Files folder that only administrators can write to. Paths are normalised before they are compared, so `..` segments and look-alike folders (`C:\Program FilesX`) do not pass.

### The bridge on TCP 47998

[StreamLight](https://github.com/FoggyBytes/StreamLight), the client, talks to StreamTweak over TCP port 47998 on the local network (or Tailscale). The setup opens that port in Windows Firewall with a rule called **StreamTweak Bridge**, limited to `StreamTweakUI.exe`; the uninstaller removes it.

- **Authentication is mandatory.** Apart from `CAPS` (which says that authentication is required) and `ENROLL` (a request to be approved), every command must be preceded by an RSA-SHA256 signature made with the client's Moonlight certificate. The host verifies it against the certificate it approved, rejects timestamps outside ±60 seconds and rejects replays.
- **The host's clock is told, never trusted (10.5.0).** `CAPS` also carries this PC's time (`time=`, Unix milliseconds), so StreamLight can tell its user that the device's clock is off by more than the window allows — otherwise every command is refused and nothing says why. StreamLight only *shows* the gap; it never signs with the host's time. `CAPS` is unsigned, and a time taken from it would let someone answering in the host's place on the network obtain commands signed for the future and deliver them later. The window stays ±60 seconds, measured on each machine's own clock.
- **A client is approved once, by the person at the host.** An `ENROLL` request only puts a dialog on the host's screen with the client's name, address and a 4-digit PIN that the client shows too; nothing is trusted until someone compares the two and clicks *Approve*. An approved client can be revoked from the *Clients* page.
- Commands that act on the PC — sleep, restart, shut down, Windows Update, link speed, clipboard, microphone, touch keyboard — run only when the signature verifies.
- **The touch keyboard** (10.6.0). `KEYBOARD`, with no argument, opens Windows' touch keyboard on this host's screen or closes it, for a device whose controller is moving the pointer. It needs the signature but not *Host management*: it changes no setting, and a device that streams can already press any key here. The tray app does it as the signed-in user, through Windows' own input service; the only program it may start is Windows' `TabTip.exe`, from Common Files, when that service is not running yet.
- **Host management** (10.0.0) is a second, per-device permission, set on the *Clients* page and chosen at approval (*Approve with host management* / *Approve* / *Deny*; closing the dialog denies). Only a device that holds it can change this host's settings from StreamLight's host section, and what it can change is a short, fixed list of switches over state that already exists here: whether an app in *Apps* is managed (`SETAPP`, naming the app by a 16-hex-digit hash of its path, so no path travels back), spatial audio on or off (`SETAUDIO`), NVIDIA Sentinel's auto-restore (`SETSENTINEL`, refused without a saved profile). **No path, file or command line is ever accepted from a client**, and the link-speed permission is not among the things a client can write. The section's reads (`DASHBOARD`, `APPS`, `NVIDIA`, and the session history: `SESSIONS`, `SESSION`, `SERIES`, `COVER`) are signed like `STATS` and change nothing; sessions are named by their short id, covers and app icons are sent as pictures, not as paths. `GAMEART` (10.5.0) is one more such read: it names a game of the library — or, from 10.6.2, of the streaming server's own list, which is only read — by the same 16-hex-digit hash as `LIBRARY` and answers with two **web addresses** (a wallpaper and a logo on Steam's, GOG's, Microsoft's or, from 10.8.0, Epic's image servers) that the host looked up and checked to answer with an image; StreamLight downloads them itself, and only from those servers. Devices approved before 10.0.0 were given the permission on upgrade — they could already power the host off — and are listed once on the *Clients* page so it can be withdrawn.
- **Sync and restart** (10.0.0) and **pairing with a Hue bridge** (10.1.0) are the two *actions* a client can ask for beyond those switches — see the next two sections. The Hue Sync rules (`SETHUE`) are switches like the ones above.
- The **shared clipboard** (can be switched off on the host) is encrypted with AES-256-GCM under a key made for each stream, sent to the client wrapped with RSA-OAEP for its certificate, and discarded when the stream ends.

### Shared microphone (10.8.0)

StreamLight 9.5.0 can send the microphone of the device you stream to, so that games and voice apps on this PC hear it. It is off on the client until someone turns it on there, and can be switched off on the host (*Setup › Microphone*).

- **Who can send.** Only an approved client, with a verified signature (`MICSTART`, ended by `MICEND`), and only while a stream is live. One device at a time. Never during a PIN unlock. It does not need *Host management*: it changes no setting. The session ends with the stream, when the device is revoked or sharing is switched off, when this PC sleeps or shuts down, and after 30 seconds without a valid packet.
- **How it travels.** Over UDP port 47997, open only while a microphone is in use, encrypted with AES-256-GCM under a key made for that session and wrapped with RSA-OAEP for the client's certificate. Packets that do not authenticate, or that were already seen, are dropped. The host never answers on that port, and never sends this PC's own microphone to anyone. The setup opens the port in Windows Firewall with a rule called **StreamTweak Microphone**, limited to `StreamTweakUI.exe`; the uninstaller removes it.
- **Where it goes.** Only to a virtual microphone, recognised by the name its driver gives it, never to the speakers. Nothing is recorded or written to disk, and the log holds counts, never audio.
- **The default microphone** of this PC can be switched to the virtual one while the client's is in use (a setting, on by default). The previous one is saved first and put back at the end, or at the next start if StreamTweak was closed abruptly; if it cannot be saved, nothing is changed.
- **The driver.** The setup of StreamTweak never installs one. *Setup › Microphone › Set up* installs Steam's own *Steam Streaming Microphone*, which comes with Steam and is signed through Microsoft. The service takes no path for this: it installs that one file from Steam's folder under Program Files — refusing it if a link is in the way or if it names another device — or nothing, and Windows verifies its signature. StreamTweak downloads no driver, and the uninstaller leaves this one: it is Steam's.

### Sync and restart (10.0.0)

StreamLight 8.0's *Library* tab can ask the host to sync its game library and restart the streaming server, because none of Sunshine, Apollo, Vibeshine or Vibepollo rereads `apps.json` while it runs. Restarting a program that runs as SYSTEM is the most sensitive thing a client can ask for, so it is fenced on three levels.

**What the client can send.** One fixed verb with no arguments, `LIBSYNC`, and one read: `LIBRARY` for the list and the progress, each game named by a 16-hex-digit hash of its name. No picture travels: StreamLight draws the covers it already has from the streaming server. No game, path, service name or command travels: the client cannot choose *what* is synced or *which* server restarts, only ask for the sync that the host would run on its own schedule. `LIBSYNC` runs only with a verified signature **and** the device's *Host management*; the host refuses it with a reason:

- `ERR_STREAMING` — a stream is live from any client (the server's UDP sockets, the same probe that ends forgotten sessions): a restart would cut it;
- `ERR_GAME_RUNNING` — the server still has a game open, a paused session for instance: stopping the server closes the game it launched (`proc.terminate()` on exit, read in Vibeshine 2.0.1);
- `ERR_BUSY` — a sync or a restart is already under way (up to 10.4.4 also when one had finished less than two minutes ago; from 10.5.0 nothing waits, and within that time both the host's Library page and StreamLight say so and ask for a confirmation — every run still needs the signature, Host management and the user's confirmation on the client);
- `ERR_NO_SERVER` — no streaming server found, or its service does not pass the checks below.

**How the Library updates the server list in 10.7.0**

The host keeps excluded games out of the list and preserves entries when a scan cannot establish that the game was removed. It reads a UTF-8 document up to 4 MiB and validates the structure before changing it. The writer compares the source hash again before replacement, keeps a backup of the preceding version and reports an unfinished backup separately. An invalid document is left in place for manual review. An explicit conflict can trigger one fresh calculation if the intended change still applies. Independent editors can still overwrite a file after our last check.

The tray app uses its own Windows account for user files. Privileged updates use `REPLACEAPPSJSON` on the local pipe. The service validates the destination independently. Under ProgramData, a directory name alone is insufficient. A link or an inconclusive installation check stops the update. A custom installation name outside the supported set receives no elevation. The tray app never retries a refused service write with local file access.

Update the tray app and service together. The new service rejects the former `WRITEFILE` command. An older service cannot perform the new replacement. An uncertain reply is reported and prevents automatic restart. The StreamLight protocol is unchanged.

**What the service will restart.** The tray app asks the service for a restart through the named pipe — as for every service operation, only `StreamTweakUI.exe` installed next to the service is answered. The request names one of two fixed services, `SunshineService` (Sunshine, Vibeshine) or `ApolloService` (Apollo, Vibepollo); the service then checks, itself and before touching anything, that:

- the service exists and runs as LocalSystem;
- its binary, read from the service's own configuration (`Win32_Service`, which the Service Control Manager keeps), is `tools\sunshinesvc.exe` with `sunshine.exe` beside the `tools` folder, under Program Files or ProgramData — a service's configuration can be changed only by an administrator, which is what makes this binary trustworthy (ProgramData alone would not be: ordinary users may create folders there);
- that folder holds a `config\apps.json`. The tray app names the service whose folder holds the `apps.json` it just wrote, so with two servers installed the one that was synced is the one restarted;
- no stream is live, checked again at this point.

It then stops the service and starts it again **through the Service Control Manager only**. The server's own service stops it gracefully and waits up to 20 seconds before forcing it; StreamTweak never kills `sunshine.exe`, which would also trip the crash-loop guard of Vibeshine and Vibepollo. A start is attempted even when the stop times out, so the server is not left down. Paired clients are kept by the server across the restart.

**What the client sees.** The progress (scanning → writing → stopping → starting → waiting for the server) through `LIBRARY`, which keeps answering during the restart because the bridge is not part of the streaming server. The restart is done when the service runs **and** the server answers again, within about 60 seconds; past that the client is told it failed and to look at the host. While it lasts, the host shows as offline to Moonlight-protocol clients; StreamLight knows why and says so.

If Vibeshine's or Vibepollo's own Steam sync is on, Steam games would be listed twice; the client warns before the sync, and the host does not override either program.

**Clear library, on the host only.** The Library page also has *Clear library*: the same job, whose first step takes every entry StreamTweak wrote out of `apps.json` (the server's own entries stay) and empties StreamTweak's list, followed by the same restart, the same checks and the same refusals. No bridge verb starts it: a client can only sync.

### Hue Sync (10.1.0)

A Philips Hue bridge streams to **one entertainment area at a time**, and Hue Sync takes the lights as soon as it starts syncing. When the host is woken from a client whose Hue Sync is already syncing, the host's Hue Sync starts with Windows and takes the lights away, and the client's Hue Sync does not get them back by itself. StreamTweak 10.1.0 can start Hue Sync on the host itself, and only while no other device is syncing. StreamLight 8.4.0's *Hue Sync* tab shows it and sets it.

**What StreamTweak does with the bridge: it only reads.** Once paired it asks the bridge which entertainment areas exist, how many lights each has, which one is streaming and which app opened that stream — the app's name as the bridge lists it, for example *Hue Sync#FOGGY-STREAM*. It never turns a light on or off, never starts or stops a stream, never changes a scene, a light or an area, and never removes an app from the bridge.

- **Pairing needs the bridge's button**, pressed by someone in the room. Started from the host or from a client, StreamTweak asks the bridge for a key for 60 seconds and then stops. The key is kept in `config.json`, encrypted with Windows DPAPI for the signed-in user (`CryptProtectData`, no extra library). *Unpair* on the host forgets it; the entry stays on the bridge until it is removed from the Hue app.
- **Only the bridge on the local network.** Its address comes from Hue Sync's own settings on this PC or from mDNS (`_hue._tcp`), never from a client. StreamTweak talks to it over HTTPS on the local network only, with no Hue account and no cloud. Before pairing, the bridge's certificate must chain to one of Signify's two Hue root CAs (`root-bridge` and `Hue Root CA 01`, built into StreamTweak) and name the bridge's id (10.1.1; until then the name was the only check). The certificate seen at pairing is pinned: a different one later stops StreamTweak talking to that bridge until it is paired again — unless it chains to Signify and names the same bridge, a certificate re-issued by a firmware update, which becomes the new pin. A pairing made before 10.1.1 recorded no bridge id: from 10.5.0 StreamTweak learns it, through the pinned connection while the pin still holds, or — once a re-issued certificate has broken it — through a connection that accepts only a certificate from Signify named after the id the bridge reports, and only if the bridge also still accepts StreamTweak's key; then that certificate becomes the pin.
- **What leaves the host, and only to an approved client:** the area names, the number of lights in each, which one is streaming and the name of the app streaming to it; the bridge's model; whether Hue Sync is installed, running or waiting here, and whether it starts with Windows by itself; the rules, with the name of the device they give way to. Never a key, an address, or the bridge's list of apps.

**What StreamTweak may start: only Hue Sync, as the signed-in user.** Hue Sync is found where its installer registered it — the Windows *Uninstall* entry named *Hue Sync*, else its folder under Program Files — and started by the tray app, without administrator rights; the LocalSystem service has no part in any of this. It is started at three moments, each time only if the rule below lets it: when StreamTweak starts, when a session ends and StreamTweak reopens the apps it closed (*Setup › Apps*), and once a minute while it is waiting. From 10.5.1 the check also runs once a minute while Hue Sync runs here, and StreamTweak may **close and start again** one Hue Sync process of its own, the one it looks after: a Hue Sync that was running here while another device streamed (displaced — it does not sync again by itself), or one it started that is not yet syncing. It does so only when no area is streaming, the device that had the lights is gone (below), the process has run at least 55 seconds, and at most five times, spaced from 55 seconds to 10 minutes, after which it is left alone. A Hue Sync that was syncing here and was then paused by hand is never one of them, and nothing else about the bridge makes StreamTweak close Hue Sync: closing it when a session starts is the existing *Setup › Apps* feature, unchanged. Hue Sync's own *start with Windows* (a startup task of its package) is never changed either; StreamTweak reads whether it is on and says so, because it would start Hue Sync before StreamTweak could check.

**The rule.** *Wait while the lights are in use*, off by default: Hue Sync is started only when no area of the bridge is streaming. If the bridge cannot be read, Hue Sync waits too (10.5.0; until then it was started anyway) and the bridge is read again every minute. *Give way to*: **any device**, so any stream holds it; or **this device**, so only a stream opened by Hue Sync on the device that chose the rule holds it. That device is matched by name — the name it enrolled with on this host against the computer name Hue Sync writes after `#` on the bridge. A wrong match can only make the host wait when it need not, or not wait; it gives no one access to anything. From 10.5.1 three more things make Hue Sync wait: a PIN unlock under way (a client declared it with `UNLOCKBEGIN`, or its masked Desktop session is running); the device that last held the lights — seen streaming in the last 5 minutes — still sending this host signed commands in the last 30 seconds, matched by name as above; and a free reading that a second reading 20 seconds later does not confirm. They only ever delay a start; none of them takes anything from a client.

**What the client can send.** One read, `HUESYNC`, signed like `STATS`. Three writes, each with a verified signature **and** the device's *Host management*:

- `HUEPAIR` — start the 60-second pairing (`ERR_BUSY` while one is under way, `ERR_NO_BRIDGE` when no bridge is found);
- `SETHUE HOLD ON|OFF` — the first rule;
- `SETHUE GIVEWAY ANY|THIS` — the second; `THIS` records the device that signed it.

No address, path, key, area name or command line is accepted from a client. **Taking the lights back is done by the client on its own PC** — StreamLight restarts its own Hue Sync, which then takes the lights — and asks nothing of the host: the host is never asked to close Hue Sync, and no verb can make it.

### What changes on the PC

Installation:

- installs to Program Files and registers **StreamTweak Speed Service** (LocalSystem, automatic start, restarted by Windows if it stops) with its path quoted — unquoted before 10.1.1; a folder chosen outside Program Files is given Program Files' permissions, so only administrators can change what the service runs, and the system tools the setup calls are taken from Windows' own folder;
- adds two firewall rules, **StreamTweak Bridge** for TCP 47998 and **StreamTweak Microphone** for UDP 47997 (10.8.0), both limited to `StreamTweakUI.exe`, and removes *block* rules that an earlier "Windows Security Alert" answer may have left on `StreamTweakUI.exe`;
- installs the .NET 10 runtime (.NET 8 before 10.2.0) and the Windows App SDK runtime if they are missing.

While running, and only for the features you turn on: the network adapter's link speed, spatial audio, the games listed by your streaming server, the server's Desktop/Steam tile pictures, closing and reopening the apps you list in *Setup › Apps*, starting Hue Sync only while the lights are free (*Setup › Hue Sync*, with the Hue bridge's key kept in `config.json`), the default microphone while a client's is in use and, if you press *Set up*, Steam's virtual microphone driver (*Setup › Microphone*), start with Windows (a Run entry or a scheduled task), and — when an approved client asks — sleep, restart, shutdown, Windows Update and, with *Host management*, a library sync with a restart of the streaming server.

The uninstaller (*Settings → Apps*) stops and deletes the service and removes the firewall rules and the autostart entry or task. A link speed StreamTweak changed is restored by StreamTweak when a client asks for it or from the tray, so put it back before uninstalling.

### Builds

Releases are built on GitHub Actions from this repository ([`.github/workflows/build-windows.yml`](.github/workflows/build-windows.yml)); release assets carry a SHA-256 digest on the release page. Since 9.2.4 every file StreamTweak ships that is not its own is **signed by Microsoft**: SQLite is Windows' own `winsqlite3.dll`, and the tray icon is drawn with the Windows API directly instead of a third-party library.
