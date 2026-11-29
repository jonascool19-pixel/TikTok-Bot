#define ProductName "TikTok-Bot"
#ifndef SignedUninstaller
  #define SignedUninstaller "no"
#endif
[Setup]
AppId=TikTokBot.Windows
AppName={#ProductName}
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\TikTok-Bot
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=build
OutputBaseFilename=TikTok-Bot-Setup
SetupIconFile=TikTok-Bot.ico
UninstallDisplayIcon={app}\TikTok-Bot.exe
CloseApplications=yes
RestartApplications=no
SignedUninstaller={#SignedUninstaller}

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Files]
Source: "build\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; Flags: dontcopy solidbreak
Source: "build\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Registry]
Root: HKCU; Subkey: "Software\Google\Chrome\NativeMessagingHosts\com.tiktokbot.youtube_music"; Flags: deletekey

[InstallDelete]
Type: files; Name: "{app}\ai\llama-*.exe"
Type: files; Name: "{app}\youtube-native-host.json"
Type: files; Name: "{app}\youtube-extension\manifest.json"
Type: files; Name: "{app}\youtube-extension\worker.mjs"
Type: files; Name: "{app}\youtube-extension\player.mjs"
Type: dirifempty; Name: "{app}\youtube-extension"

[Tasks]
Name: "desktopicon"; Description: "Desktop-Symbol erstellen"; Flags: unchecked

[Icons]
Name: "{userprograms}\TikTok-Bot"; Filename: "{app}\TikTok-Bot.exe"
Name: "{userdesktop}\TikTok-Bot"; Filename: "{app}\TikTok-Bot.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\TikTok-Bot.exe"; Flags: nowait; Check: RestartAfterUpdate

[Code]
var
  InstallStarted: LongWord;
  LastProgressUpdate: LongWord;
  ProgressDetails: TNewStaticText;

function GetTickCount: LongWord;
  external 'GetTickCount@kernel32.dll stdcall';

procedure InitializeWizard;
begin
  ProgressDetails := TNewStaticText.Create(WizardForm);
  ProgressDetails.Parent := WizardForm.ProgressGauge.Parent;
  ProgressDetails.Left := WizardForm.ProgressGauge.Left;
  ProgressDetails.Top := WizardForm.ProgressGauge.Top + WizardForm.ProgressGauge.Height + ScaleY(10);
  ProgressDetails.Caption := 'Installation wird vorbereitet ...';
end;

function HasWebView2: Boolean;
var
  Version: String;
  Key: String;
begin
  Key := 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result := (RegQueryStringValue(HKLM32, Key, 'pv', Version) and
    (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, Key, 'pv', Version) and
    (Version <> '') and (Version <> '0.0.0.0'));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  if HasWebView2 then Exit;
  WizardForm.PreparingLabel.Caption := 'Mitgelieferte Microsoft WebView2-Laufzeit wird installiert ...';
  try
    ExtractTemporaryFile('MicrosoftEdgeWebView2RuntimeInstallerX64.exe');
    if not Exec(ExpandConstant('{tmp}\MicrosoftEdgeWebView2RuntimeInstallerX64.exe'),
      '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Result := Format('WebView2-Setup konnte nicht gestartet werden (Code %d).', [Code])
    else if not HasWebView2 then
      Result := Format('WebView2 konnte nicht eingerichtet werden (Code %d).', [Code]);
  except
    Result := 'WebView2 konnte nicht eingerichtet werden. ' + GetExceptionMessage;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    InstallStarted := GetTickCount;
    LastProgressUpdate := InstallStarted;
  end;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  NowTick: LongWord;
  Percent, Remaining: Integer;
  TimeText: String;
begin
  if (MaxProgress <= 0) or (CurProgress <= 0) then Exit;
  NowTick := GetTickCount;
  if (NowTick - LastProgressUpdate < 250) and (CurProgress < MaxProgress) then Exit;
  LastProgressUpdate := NowTick;
  Percent := Trunc(100.0 * CurProgress / MaxProgress);
  if CurProgress >= MaxProgress then
    TimeText := 'Installation wird abgeschlossen ...'
  else if (NowTick - InstallStarted < 2000) or (Percent < 3) then
    TimeText := 'Restzeit wird berechnet ...'
  else
  begin
    Remaining := Trunc(((NowTick - InstallStarted) / 1000.0) * (MaxProgress - CurProgress) / CurProgress);
    TimeText := Format('Noch ca. %d Min. %d Sek.', [Remaining div 60, Remaining mod 60]);
  end;
  ProgressDetails.Caption := Format('%d %%  |  %s', [Percent, TimeText]);
end;

function RestartAfterUpdate: Boolean;
begin
  Result := ExpandConstant('{param:UPDATEBOT|0}') = '1';
end;
