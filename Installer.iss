; =====================================================
; StreamTweak v10.8.0 - GitHub Release Installer
; WinUI 3 (Windows App SDK 2.6) unpackaged deployment, .NET 10
; =====================================================
#define MyAppName "StreamTweak"
#define MyAppVersion "10.8.0"
#define MyAppPublisher "FoggyBytes"
#define MyAppExeName "StreamTweakUI.exe"
#define MyAppURL "https://github.com/FoggyBytes/StreamTweak"
#define ServiceName "StreamTweakService"
#define ServiceExe "StreamTweakService.exe"
; The TCP bridge StreamLight talks to (StreamTweakBridge.Port). Keep the two in step.
#define BridgePort "47998"
#define BridgeRuleName "StreamTweak Bridge"
; The microphone StreamLight shares (10.8.0, UDP): MicShare.Port. Keep the two in step.
#define MicPort "47997"
#define MicRuleName "StreamTweak Microphone"

#include "CodeDependencies.iss"

[Setup]
AppId={{D37D0ED6-5E8D-4131-B2C1-30A5840AC97B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
InfoBeforeFile=changelog.txt
SetupIconFile=StreamTweakUI\Resources\streamtweak.ico
; Wizard artwork lives under installer\ (not StreamTweakUI\Resources\): the WinUI
; targets glob images in the app's Resources folder into the build output, which the
; [Files] sweep would then ship into {app} — installer-only assets have no business
; in the install directory. Same layout as StreamLight.
WizardSmallImageFile=installer\resources\streamtweak.png
WizardImageFile=installer\resources\streamtweakinstaller.png
UninstallDisplayIcon={app}\Resources\streamtweak.ico
AllowNoIcons=yes
DirExistsWarning=no
; force since 10.2.1: Restart Manager first asks StreamTweak to close, and only ends it if it
; does not. StreamTweak up to 10.2.0 never answered that request (it lives in the tray, so
; Restart Manager has no window to close), and the setup stopped on "unable to automatically
; close all applications". From 10.2.1 the app exits by itself (Services/TrayIcon.cs), and an
; older one running from {app} is ended in PrepareToInstall without waiting
; (EndStreamTweakOlderThan1021); force is the net for anything those two miss.
CloseApplications=force
Compression=lzma2
SolidCompression=yes
OutputDir=Output
OutputBaseFilename=StreamTweak_{#MyAppVersion}_Installer
; WinUI 3 + Windows App SDK 2.x require Windows 10 1903+ (build 18362) — the 2.x line
; raised this from the 1809 (17763) floor of the 1.x line.
; StreamTweak targets 19041 (20H1), which is stricter than both, so nothing changes here.
MinVersion=10.0.19041
PrivilegesRequired=admin
; 64-bit Setup binary (Inno Setup 7+). The app is x64-only, so a 32-bit installer
; bought nothing; this also gets high-entropy ASLR by default.
SetupArchitecture=x64
; x64os (not the deprecated "x64", and not "x64compatible"): StreamTweak is the HOST
; tool — it drives the NIC via CIM, reads GPU sensors via D3DKMT/NVML and hosts the
; streaming server. Running that emulated on ARM64 is not a scenario worth supporting.
; StreamLight, the client, deliberately uses x64compatible instead.
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; Product version "X.Y.Z.0", as the three assemblies carry it (Directory.Build.props): SignPath
; requires the same product name and version on every file it signs, and without these lines
; Setup and the uninstaller said product version "9.2.3", in three parts, and Setup had no file
; version. (The uninstaller's FILE version stays Inno's own, 51.x: Inno compares it to decide
; whether to replace unins000.exe.) Same as StreamLight.iss.
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductTextVersion={#MyAppVersion}.0
; Signed uninstaller, switched on only by the GitHub Actions build when it signs
; (/DSignUninstaller). The uninstaller is not only unins000.exe: it is the same binary as the
; Setup program the loader unpacks to %TEMP% and runs during the install, so an unsigned one
; leaves Smart App Control something unsigned to stop even with a signed Setup.exe. With no
; SignTool, Inno works in two passes: the first compile writes uninst-<version>-<hash>.e64 into
; SignedUninstallerDir and stops; once that file is signed, the second compile copies the
; signature in. Local builds never define SignUninstaller and compile as before.
#ifdef SignUninstaller
  #ifndef SignedUninstallerDir
    #define SignedUninstallerDir "Output\signing\uninstaller"
  #endif
SignedUninstaller=yes
SignedUninstallerDir={#SignedUninstallerDir}
#endif
WizardStyle=modern
DisableWelcomePage=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to the StreamTweak Setup Wizard
WelcomeLabel2=

[InstallDelete]
; 9.2.4: third-party DLLs no release ships any more. Inno never removes a file a new release
; leaves out, so on an upgrade these would stay in {app}, unsigned, unused and loaded by
; nothing: SQLite now comes from Windows (WinSqlite.cs), the tray icon from our own code
; (Services/TrayIcon.cs), and System.Drawing.Common only ever came with the tray library (§92.16).
Type: files; Name: "{app}\e_sqlite3.dll"
Type: files; Name: "{app}\SQLitePCLRaw.batteries_v2.dll"
Type: files; Name: "{app}\SQLitePCLRaw.core.dll"
Type: files; Name: "{app}\SQLitePCLRaw.provider.e_sqlite3.dll"
Type: files; Name: "{app}\Microsoft.Data.Sqlite.dll"
Type: files; Name: "{app}\H.NotifyIcon.dll"
Type: files; Name: "{app}\H.NotifyIcon.WinUI.dll"
Type: files; Name: "{app}\H.GeneratedIcons.System.Drawing.dll"
Type: files; Name: "{app}\System.Drawing.Common.dll"
; 10.0.0: the Donate button's PayPal icon, replaced by kofi.svg.
Type: files; Name: "{app}\Resources\paypal.svg"

[Files]
; ── Main WinUI 3 application ─────────────────────────────────────────────────
; dotnet build output. StreamTweak.Core.dll is included automatically (ProjectReference).
; Excludes:
;   *.pdb                        — debug symbols, not needed at runtime
;   ref\*                        — compiler-only reference assemblies
;   StreamTweakUI.exe.WebView2\* — WebView2 user-data folder. The app stopped creating it
;                                  in 7.2.0 (Store tab removed), but a stale one left over
;                                  from the 6.2.x era can still sit in bin and would be
;                                  swept in by recursesubdirs — it holds browsing cache
;                                  and cookies and must never ship. Safety net only.
Source: "StreamTweakUI\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\*"; DestDir: "{app}"; Excludes: "*.pdb,ref\*,StreamTweakUI.exe.WebView2\*"; Flags: ignoreversion recursesubdirs createallsubdirs

; ── Background service (LocalSystem account, manages NIC speed via CIM) ─────
Source: "StreamTweakService\bin\x64\Release\net10.0-windows\win-x64\*"; DestDir: "{app}"; Excludes: "*.pdb,ref\*"; Flags: ignoreversion recursesubdirs createallsubdirs

; ── Release notes ────────────────────────────────────────────────────────────
Source: "changelog.txt"; DestDir: "{app}"; Flags: ignoreversion

; ── Installer wizard logo (extracted to temp for the welcome page) ────────────
Source: "installer\resources\streamtweak.png"; Flags: dontcopy

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: postinstall skipifsilent nowait

[Code]
// ── Stop Windows from maximising the wizard ──────────────────────────────────
// Mirror of the same block in StreamLight.iss — keep the two identical.
//
// On a handheld the wizard opens filling the whole screen with the layout still
// drawn for a small window: artwork at natural size in the top-left, a large empty
// area around it. That is a window MAXIMISED after its layout was computed, not a
// wizard computed too large (which would stretch the artwork to full height). It is
// not the Inno Setup version — it did the same under Inno Setup 6.
//
// Windows only auto-maximises windows that can be maximised, so the fix is to say
// this one cannot: take the sizing frame and the maximise box off it. Setup's wizard
// is not meant to be resized anyway — Inno Setup 7 dropped WizardResizable for
// exactly that reason, which makes this a no-op there and a fix everywhere else.
//
// ⚠️ SetWindowLongW, not SetWindowLongPtrW. Both are exported by user32 on 64-bit,
// but the Ptr variant takes a LONG_PTR (8 bytes) and we build a 64-bit installer
// (SetupArchitecture=x64os), so handing it a 32-bit value is the argument-size
// mismatch Inno Setup 7's release notes warn about. Window styles are 32-bit, so the
// plain variant is the correct one for GWL_STYLE on any architecture.
const
  GWL_STYLE        = -16;
  WS_MAXIMIZEBOX   = $00010000;
  WS_THICKFRAME    = $00040000;
  SWP_NOSIZE       = $0001;
  SWP_NOMOVE       = $0002;
  SWP_NOZORDER     = $0004;
  SWP_NOACTIVATE   = $0010;
  SWP_FRAMECHANGED = $0020;

function GetWindowLong(hWnd: HWND; nIndex: Integer): LongInt;
  external 'GetWindowLongW@user32.dll stdcall';
function SetWindowLong(hWnd: HWND; nIndex: Integer; dwNewLong: LongInt): LongInt;
  external 'SetWindowLongW@user32.dll stdcall';
function SetWindowPos(hWnd: HWND; hWndInsertAfter: HWND; X, Y, cx, cy: Integer; uFlags: Cardinal): LongInt;
  external 'SetWindowPos@user32.dll stdcall';

procedure MakeWizardFixedSize;
begin
  SetWindowLong(WizardForm.Handle, GWL_STYLE,
    GetWindowLong(WizardForm.Handle, GWL_STYLE) and not (WS_MAXIMIZEBOX or WS_THICKFRAME));

  // Required after any style change: SetWindowLong alters the style bits but leaves the
  // cached non-client frame alone, so the window keeps the client area computed for the old
  // styles until Windows is asked to recompute it. SetWindowLong's own documentation
  // prescribes this call.
  //
  // ⚠️ It is NOT the fix for the check boxes being clipped on their left edge — that was my
  // first theory and hardware disproved it. That symptom appears only on the Ally and is
  // unexplained; see §28. This call stays because it is correct on its own terms.
  SetWindowPos(WizardForm.Handle, 0, 0, 0, 0, 0,
    SWP_NOMOVE or SWP_NOSIZE or SWP_NOZORDER or SWP_NOACTIVATE or SWP_FRAMECHANGED);
end;

var
  LogoImage: TBitmapImage;
  DevelopedByLabel: TNewStaticText;
  GitHubLinkLabel: TNewStaticText;
  StreamLightPage: TWizardPage;
  StreamLightIntroLabel: TNewStaticText;
  StreamLightBulletsLabel: TNewStaticText;
  StreamLightOutroLabel: TNewStaticText;
  StreamLightLearnMoreLabel: TNewStaticText;
  StreamLightLinkLabel: TNewStaticText;

procedure GitHubLinkClick(Sender: TObject);
var
  ErrorCode: Integer;
begin
  ShellExec('open', '{#MyAppURL}', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure StreamLightLinkClick(Sender: TObject);
var
  ErrorCode: Integer;
begin
  ShellExec('open', 'https://github.com/FoggyBytes/StreamLight', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure InitializeWizard;
var
  TmpFileName: String;
begin
  // Before anything is laid out: the window exists by now, but has not been shown.
  MakeWizardFixedSize;

  ExtractTemporaryFile('streamtweak.png');
  TmpFileName := ExpandConstant('{tmp}\streamtweak.png');

  LogoImage := TBitmapImage.Create(WizardForm);
  LogoImage.Parent := WizardForm.WelcomePage;
  // PngImage (not Bitmap) is the loader for .png — see Inno Setup's CodeClasses example.
  LogoImage.PngImage.LoadFromFile(TmpFileName);
  LogoImage.Left := WizardForm.WelcomeLabel1.Left;
  LogoImage.Top := WizardForm.WelcomeLabel1.Top + WizardForm.WelcomeLabel1.Height + ScaleY(25);
  // Sized explicitly, NOT with AutoSize.
  //
  // AutoSize draws the PNG at its native pixel size, so the artwork's own resolution silently
  // becomes the layout. That held while the file happened to be 96x96; the moment it was
  // replaced with a 672x672 master the logo rendered seven times too big and bled across the
  // welcome page. Stretch scales whatever it is given into the box below, so the asset can be
  // any resolution — and a higher one is now the better choice, since it downscales cleanly.
  //
  // ScaleX/ScaleY where AutoSize gave raw pixels: the rest of this layout is already
  // DPI-scaled, so the logo was the one element that shrank on a high-DPI display.
  LogoImage.AutoSize := False;
  LogoImage.Stretch := True;
  LogoImage.Width := ScaleX(96);
  LogoImage.Height := ScaleY(96);

  DevelopedByLabel := TNewStaticText.Create(WizardForm);
  DevelopedByLabel.Parent := WizardForm.WelcomePage;
  DevelopedByLabel.Left := LogoImage.Left;
  DevelopedByLabel.Top := LogoImage.Top + LogoImage.Height + ScaleY(30);
  DevelopedByLabel.Caption := 'Developed by FoggyBytes © 2026';
  DevelopedByLabel.Font.Size := 10;
  DevelopedByLabel.AutoSize := True;

  GitHubLinkLabel := TNewStaticText.Create(WizardForm);
  GitHubLinkLabel.Parent := WizardForm.WelcomePage;
  GitHubLinkLabel.Left := DevelopedByLabel.Left;
  GitHubLinkLabel.Top := DevelopedByLabel.Top + DevelopedByLabel.Height + ScaleY(15);
  GitHubLinkLabel.Caption := '{#MyAppURL}';
  GitHubLinkLabel.Cursor := crHand;
  GitHubLinkLabel.Font.Color := clHighlight;
  GitHubLinkLabel.Font.Style := [fsUnderline];
  GitHubLinkLabel.OnClick := @GitHubLinkClick;

  // Mirror of the StreamTweak page in StreamLight's own installer: each app points at
  // the other, since neither is much use to a streaming setup on its own. Same layout,
  // same full inner-page width — the Welcome page's right panel is too narrow for a
  // bullet list.
  StreamLightPage := CreateCustomPage(wpWelcome,
    'StreamLight — recommended companion app', #13#10 +
    'Install StreamLight on the device you play from to unlock StreamTweak''s features.');

  StreamLightIntroLabel := TNewStaticText.Create(StreamLightPage);
  StreamLightIntroLabel.Parent := StreamLightPage.Surface;
  StreamLightIntroLabel.Left := 0;
  StreamLightIntroLabel.Top := 0;
  StreamLightIntroLabel.Width := StreamLightPage.SurfaceWidth;
  StreamLightIntroLabel.WordWrap := True;
  StreamLightIntroLabel.AutoSize := True;
  StreamLightIntroLabel.Caption :=
    'StreamTweak tunes this host for any Moonlight-compatible client. Paired with ' +
    'StreamLight — a free open-source Moonlight fork for the client device, also ' +
    'developed by FoggyBytes — the two work as one:';

  StreamLightBulletsLabel := TNewStaticText.Create(StreamLightPage);
  StreamLightBulletsLabel.Parent := StreamLightPage.Surface;
  StreamLightBulletsLabel.Left := ScaleX(16);
  StreamLightBulletsLabel.Top := StreamLightIntroLabel.Top + StreamLightIntroLabel.Height + ScaleY(14);
  StreamLightBulletsLabel.AutoSize := True;
  StreamLightBulletsLabel.Caption :=
    // NB: this label has no WordWrap, so every bullet must stay on one line —
    // keep them at or under ~76 characters or they get clipped on the right.
    '•  Link-speed matching — this host follows the client, before connecting' + #13#10 +
    '•  Seamless launch — the client waits for your game, flags it if left open' + #13#10 +
    '•  Wake this host and type its PIN from the client, with the controller' + #13#10 +
    '•  This host''s GPU, encoder, VRAM, temperature and CPU in the game overlay' + #13#10 +
    '•  Store badges, game logos and wallpapers for your synced games' + #13#10 +
    '•  Per-session quality grading, charts and delivered-vs-target bitrate' + #13#10 +
    '•  Shared clipboard and microphone while you stream — both encrypted' + #13#10 +
    '•  Sleep, restart or power this host off, or update it, from the client' + #13#10 +
    '•  The host from the sofa — dashboard, sessions, library, apps, Sentinel' + #13#10 +
    '•  Windows'' touch keyboard on this host, opened from the controller' + #13#10 +
    '•  Hue Sync on this host waits while the client syncs the lights' + #13#10 +
    '•  Tailscale presence for streaming from outside your network';

  StreamLightOutroLabel := TNewStaticText.Create(StreamLightPage);
  StreamLightOutroLabel.Parent := StreamLightPage.Surface;
  StreamLightOutroLabel.Left := 0;
  StreamLightOutroLabel.Top := StreamLightBulletsLabel.Top + StreamLightBulletsLabel.Height + ScaleY(18);
  StreamLightOutroLabel.Width := StreamLightPage.SurfaceWidth;
  StreamLightOutroLabel.WordWrap := True;
  StreamLightOutroLabel.AutoSize := True;
  StreamLightOutroLabel.Caption :=
    'StreamLight is optional — StreamTweak works with any Moonlight-compatible client, ' +
    'and you can install it on the client device at any time. Click Next to continue ' +
    'installing StreamTweak.';

  StreamLightLearnMoreLabel := TNewStaticText.Create(StreamLightPage);
  StreamLightLearnMoreLabel.Parent := StreamLightPage.Surface;
  StreamLightLearnMoreLabel.Left := 0;
  StreamLightLearnMoreLabel.Top := StreamLightOutroLabel.Top + StreamLightOutroLabel.Height + ScaleY(16);
  StreamLightLearnMoreLabel.Caption := 'Learn more:';
  StreamLightLearnMoreLabel.AutoSize := True;

  StreamLightLinkLabel := TNewStaticText.Create(StreamLightPage);
  StreamLightLinkLabel.Parent := StreamLightPage.Surface;
  StreamLightLinkLabel.Left := StreamLightLearnMoreLabel.Left + StreamLightLearnMoreLabel.Width + ScaleX(4);
  StreamLightLinkLabel.Top := StreamLightLearnMoreLabel.Top;
  StreamLightLinkLabel.Caption := 'https://github.com/FoggyBytes/StreamLight';
  StreamLightLinkLabel.Cursor := crHand;
  StreamLightLinkLabel.Font.Color := clHighlight;
  StreamLightLinkLabel.Font.Style := [fsUnderline];
  StreamLightLinkLabel.OnClick := @StreamLightLinkClick;
  StreamLightLinkLabel.AutoSize := True;
end;

// ── Windows Firewall rules for the bridge (9.2.1) and the microphone (10.8.0) ─
// StreamTweakUI.exe listens on TCP {#BridgePort} for StreamLight, and until 9.2.1 nothing
// opened that port: with the firewall on, the client could not reach the host and showed
// "Not found on this host" (StreamTweak issue #12). The bridge only ever worked where a
// rule already existed — on the development host, one made by hand.
//
// Rules carrying OUR name are removed first, so an upgrade does not stack duplicates. The
// name is also the one the issue #12 workaround told users to create by hand, so that
// port-only rule is replaced by this narrower one. Inbound block rules on our exe go too —
// see RemoveBridgeBlockRules. Other rules are left alone.
//
// Scoped to the exe AND the port, every profile: many home networks end up classified as
// Public, and a Private-only rule would leave exactly those hosts unreachable. The bridge
// itself refuses unapproved clients (mandatory auth since 7.2.0). Any address, so a
// client on Tailscale reaches it as well. netsh failing (firewall service disabled) is
// ignored: there is nothing to open then.
//
// 10.8.0: the same for the voice of a StreamLight that shares its microphone, UDP {#MicPort}.
// The app holds that port open only while a microphone is in use, and drops whatever was not
// sealed with the key of that session.
procedure RemoveFirewallRules;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="{#BridgeRuleName}"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="{#MicRuleName}"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Inbound BLOCK rules on our exe, and nothing else. Dismissing Windows' "allow access"
// prompt for StreamTweakUI.exe leaves block rules on it, and in Windows Firewall a block
// rule wins over an allow rule — so with one of those in place the rule below would open
// nothing. netsh cannot filter a delete by action, hence PowerShell. The path is compared
// after expanding environment variables and ignoring case, the way Windows itself may
// have stored it. Allow rules, outbound rules and every other program's rules are left
// alone; rules pushed by Group Policy cannot be removed and are skipped silently.
// Authorised by Marcello on 13/10/2026 (§90.2).
procedure RemoveBridgeBlockRules(const ExePath: String);
var
  ResultCode: Integer;
  PsPath: String;
begin
  PsPath := ExePath;
  StringChangeEx(PsPath, '''', '''''', True);
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' +
    '$p = ''' + PsPath + '''; ' +
    'Get-NetFirewallApplicationFilter | ' +
    'Where-Object { [Environment]::ExpandEnvironmentVariables($_.Program) -ieq $p } | ' +
    'Get-NetFirewallRule | ' +
    'Where-Object { $_.Direction -eq ''Inbound'' -and $_.Action -eq ''Block'' } | ' +
    'Remove-NetFirewallRule -ErrorAction SilentlyContinue"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure AddFirewallRules(const ExePath: String);
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\netsh.exe'),
    'advfirewall firewall add rule name="{#BridgeRuleName}" dir=in action=allow' +
    ' program="' + ExePath + '" protocol=TCP localport={#BridgePort} profile=any enable=yes' +
    ' description="Lets StreamLight reach StreamTweak on this host."',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\netsh.exe'),
    'advfirewall firewall add rule name="{#MicRuleName}" dir=in action=allow' +
    ' program="' + ExePath + '" protocol=UDP localport={#MicPort} profile=any enable=yes' +
    ' description="Lets StreamLight send its microphone to StreamTweak on this host."',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// 10.2.1: a StreamTweak older than 10.2.1 never answers Restart Manager's request to close
// (it lives in the tray), so CloseApplications=force waited out Restart Manager's timeout
// before ending it — tens of seconds on the first update to 10.2.1, measured on 07/11/2026
// in the RestartManager event log. Ending it here, before the setup looks for files in use,
// is the same forced end without the wait. From 10.2.1 the app closes itself, cleanly, when
// Restart Manager asks, so a newer version is left alone.
procedure EndStreamTweakOlderThan1021;
var
  Exe: String;
  Installed: Int64;
  ResultCode: Integer;
begin
  Exe := ExpandConstant('{app}\{#MyAppExeName}');
  if not FileExists(Exe) or not GetPackedVersion(Exe, Installed) then
    Exit;
  if ComparePackedVersion(Installed, PackVersionComponents(10, 2, 1, 0)) >= 0 then
    Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log('StreamTweak older than 10.2.1: taskkill -> ' + IntToStr(ResultCode));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  EndStreamTweakOlderThan1021;

  // Stop the service BEFORE [Files] copies anything. On an upgrade over a running
  // install, StreamTweakService.exe holds a lock on its own binary, so overwriting it
  // would otherwise depend on Restart Manager (CloseApplications=yes) noticing the
  // service and shutting it down — which is implicit, not guaranteed, and can race
  // with the sc delete/create that runs later in ssPostInstall.
  // A failure here is ignored on purpose: on a first install the service doesn't exist.
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop ' + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // sc.exe returns as soon as the STOP is accepted, not once the service has actually
  // stopped, so give it a moment to release the file handle before the copy starts.
  Sleep(1500);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  AppDir: String;
begin
  if CurStep = ssPostInstall then
  begin
    AppDir := ExpandConstant('{app}');

    // ⚠️ 10.1.1 (security review, 05/11/2026): the service runs StreamTweakService.exe and its
    // DLLs from {app} as LocalSystem. Under Program Files only administrators can change them; a
    // folder chosen elsewhere (D:\…) inherits write access for every signed-in user from its
    // drive, and whoever replaced a file there would run as SYSTEM. Such a folder gets Program
    // Files' rights: SYSTEM and administrators full, users and app packages read.
    if Pos(Lowercase(ExpandConstant('{commonpf}')) + '\', Lowercase(AppDir) + '\') <> 1 then
    begin
      Exec(ExpandConstant('{sys}\icacls.exe'), '"' + AppDir + '" /setowner *S-1-5-32-544 /T /C /Q',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Exec(ExpandConstant('{sys}\icacls.exe'), '"' + AppDir + '" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F' +
        ' *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX *S-1-15-2-1:(OI)(CI)RX /C /Q',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Exec(ExpandConstant('{sys}\icacls.exe'), '"' + AppDir + '\*" /reset /T /C /Q',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;

    // Stop and remove any existing service instance before (re)creating
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop '   + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec(ExpandConstant('{sys}\sc.exe'), 'delete ' + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Create service with automatic start, running as LocalSystem.
    // ⚠️ 10.1.1: the path is quoted INSIDE the value (\"…\"). sc takes the outer quotes as the
    // argument's own, so until then the registry held C:\Program Files\StreamTweak\… with no
    // quotes — an unquoted service path, which Windows reads as C:\Program.exe first.
    Exec(ExpandConstant('{sys}\sc.exe'),
      'create ' + '{#ServiceName}' +
      ' binPath= "\"' + AppDir + '\{#ServiceExe}\""' +
      ' DisplayName= "StreamTweak Speed Service"' +
      ' start= auto',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Set service description
    Exec(ExpandConstant('{sys}\sc.exe'),
      'description ' + '{#ServiceName}' +
      ' "Applies network adapter speed changes for StreamTweak without UAC prompts."',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Restart the service by itself if it ever dies (9.2.0). It reads the GPU power through
    // NVML, and an NVML call can fault during a driver reset (TDR): without this the service
    // stayed down until the next reboot, NIC control included. 5 s, every time; the failure
    // count resets after a day.
    Exec(ExpandConstant('{sys}\sc.exe'),
      'failure ' + '{#ServiceName}' + ' reset= 86400 actions= restart/5000/restart/5000/restart/5000',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // The service's own log (10.3.0, ServiceLog.cs): what it does while nobody is signed in, such
    // as turning the Xbox controllers off at a Fast Startup shut down. Made here, with its own
    // rights, because the service never makes it: it runs as LocalSystem, and a folder a user had
    // made first would be theirs. Owned by administrators; SYSTEM and administrators full, users
    // read — as StreamLight's service logs.
    ForceDirectories(ExpandConstant('{commonappdata}\FoggyBytes\StreamTweak\logs'));
    Exec(ExpandConstant('{sys}\icacls.exe'), '"' + ExpandConstant('{commonappdata}\FoggyBytes\StreamTweak') + '" /setowner *S-1-5-32-544 /T /C /Q',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec(ExpandConstant('{sys}\icacls.exe'), '"' + ExpandConstant('{commonappdata}\FoggyBytes\StreamTweak') + '" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F' +
      ' *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX /C /Q',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec(ExpandConstant('{sys}\icacls.exe'), '"' + ExpandConstant('{commonappdata}\FoggyBytes\StreamTweak') + '\*" /reset /T /C /Q',
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Start the service immediately
    Exec(ExpandConstant('{sys}\sc.exe'), 'start ' + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

    // Open the bridge's port to clients (9.2.1), and the microphone's (10.8.0) — see AddFirewallRules.
    RemoveFirewallRules;
    RemoveBridgeBlockRules(AppDir + '\{#MyAppExeName}');
    AddFirewallRules(AppDir + '\{#MyAppExeName}');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    Exec(ExpandConstant('{sys}\sc.exe'), 'stop '   + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Exec(ExpandConstant('{sys}\sc.exe'), 'delete ' + '{#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // Remove autostart registry entry if the user had it enabled in-app
    RegDeleteValue(HKCU, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'StreamTweak');
    // ...and the logon task, if the user chose Priority instead. Without this the task
    // survives the uninstall and fails at every logon, forever, launching an exe that is gone.
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "StreamTweak Startup" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // ...and the firewall rules (9.2.1, 10.8.0), which would otherwise outlive the exe. The virtual
    // microphone stays: it is Steam's.
    RemoveFirewallRules;
    // ...and the service's settings and log (10.3.0): the Xbox controller switches in HKLM and
    // %ProgramData%\FoggyBytes\StreamTweak. FoggyBytes itself goes only if StreamLight left nothing.
    RegDeleteKeyIncludingSubkeys(HKLM, 'SOFTWARE\FoggyBytes\StreamTweak');
    RegDeleteKeyIfEmpty(HKLM, 'SOFTWARE\FoggyBytes');
    DelTree(ExpandConstant('{commonappdata}\FoggyBytes\StreamTweak'), True, True, True);
    RemoveDir(ExpandConstant('{commonappdata}\FoggyBytes'));
  end;
end;

function InitializeSetup: Boolean;
begin
  // .NET 10 base runtime (Microsoft.NETCore.App) — WinUI 3 does not need Desktop runtime.
  // .NET 8 until 10.1.1; an old 8.0 runtime stays on the PC, shared with other apps.
  Dependency_AddDotNet100;
  // Windows App SDK 2.6 runtime — provides the WinUI 3 XAML framework (DDLM package)
  Dependency_AddWindowsAppRuntime26;
  Result := True;
end;
