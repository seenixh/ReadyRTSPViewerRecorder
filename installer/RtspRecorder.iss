; Inno Setup script for Ready RTSP Viewer/Recorder.
; Build it with build.ps1 (publishes the app into "stage" first), or compile this file in Inno Setup 6
; after running:  dotnet publish ..\RtspRecorder -c Release -r win-x64 --self-contained true -o stage

#define AppName      "Ready RTSP Viewer/Recorder"
; Windows doesn't allow "/" in folder and shortcut names.
#define AppFileName  "Ready RTSP Viewer-Recorder"
#define AppExeName   "RtspRecorder.exe"
#define AppUrl       "https://github.com/seenixh/ReadyRTSPViewerRecorder"
; Held by every running copy of the app (App.xaml.cs, RunningMutexName).
#define AppMutexName "RtspRecorder_AppRunning"
#define StageDir     "stage"
; "1.1.0.0" -> "1.1.0" (taken from the published exe, i.e. <Version> in RtspRecorder.csproj)
#define AppVersion   RemoveFileExt(GetVersionNumbersString(AddBackslash(SourcePath) + StageDir + "\" + AppExeName))

[Setup]
; Keep AppId the same in every version so upgrades replace the previous install.
AppId={{57770225-C9A9-49E0-9CF1-93AEF76DC05F}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup

; "Install for me only" (no admin prompt) by default; Setup offers "for all users" too.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppFileName}
DisableProgramGroupPage=yes
UsedUserAreasWarning=no

; 64-bit Windows 10 1809 or later (also needed for winget).
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

; Closing the app if it's running: see AppClosed in [Code] (it works like AppMutex, but an update started
; by the app itself waits for it to close, and reopens it afterwards).
CloseApplications=yes
RestartApplications=no

OutputDir=Output
OutputBaseFilename=ReadyRTSPViewerRecorder-{#AppVersion}-Setup
SetupIconFile=..\RtspRecorder\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start {#AppName} when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked
Name: "ffmpeg"; Description: "Install FFmpeg with winget (needed for recording; uses the internet)"; GroupDescription: "FFmpeg was not found on this PC:"; Check: OfferFfmpegInstall

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,DirectML.Debug.dll"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "ThirdPartyNotices.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "licenses\*"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; Shortcuts from before the app was renamed (the new ones replace them).
Type: files; Name: "{autoprograms}\RTSP Recorder.lnk"
Type: files; Name: "{autodesktop}\RTSP Recorder.lnk"
Type: files; Name: "{userstartup}\RTSP Recorder.lnk"

[Icons]
Name: "{autoprograms}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon
Name: "{userstartup}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"; Tasks: startup

[Run]
Filename: "{code:GetWingetExe}"; \
  Parameters: "install --id Gyan.FFmpeg -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity"; \
  StatusMsg: "Installing FFmpeg with winget. This can take a minute or two..."; \
  Flags: runhidden waituntilterminated; Tasks: ffmpeg; AfterInstall: CheckFfmpegAfterInstall
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  FfmpegChecked: Boolean;
  FfmpegFound: Boolean;

{ Expands %VARIABLE% references (PATH values in the registry often contain them). }
function ExpandEnvVars(const S: String): String;
var
  Rest, Name: String;
  P, Q: Integer;
begin
  Result := '';
  Rest := S;
  P := Pos('%', Rest);
  while P > 0 do
  begin
    Result := Result + Copy(Rest, 1, P - 1);
    Delete(Rest, 1, P);
    Q := Pos('%', Rest);
    if Q = 0 then
    begin
      Result := Result + '%';
      Break;
    end;
    Name := Copy(Rest, 1, Q - 1);
    Delete(Rest, 1, Q);
    Result := Result + GetEnv(Name);
    P := Pos('%', Rest);
  end;
  Result := Result + Rest;
end;

function DirHasFfmpeg(const Dir: String): Boolean;
begin
  Result := (Dir <> '') and FileExists(AddBackslash(Dir) + 'ffmpeg.exe');
end;

function PathListHasFfmpeg(const PathList: String): Boolean;
var
  Rest, Item: String;
  P: Integer;
begin
  Result := False;
  Rest := PathList;
  while (Rest <> '') and not Result do
  begin
    P := Pos(';', Rest);
    if P = 0 then
    begin
      Item := Rest;
      Rest := '';
    end
    else
    begin
      Item := Copy(Rest, 1, P - 1);
      Delete(Rest, 1, P);
    end;
    Item := Trim(RemoveQuotes(ExpandEnvVars(Item)));
    if Item <> '' then
      Result := DirHasFfmpeg(Item);
  end;
end;

{ winget installs FFmpeg under ...\WinGet\Packages\Gyan.FFmpeg_...\ffmpeg-<version>\bin }
function WingetPackagesHaveFfmpeg(const Base: String): Boolean;
var
  Package, Build: TFindRec;
begin
  Result := False;
  if FindFirst(Base + '\*FFmpeg*', Package) then
  try
    repeat
      if (Package.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        if FindFirst(Base + '\' + Package.Name + '\*', Build) then
        try
          repeat
            if ((Build.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and (Build.Name <> '.') and (Build.Name <> '..') then
              Result := DirHasFfmpeg(Base + '\' + Package.Name + '\' + Build.Name + '\bin');
          until Result or not FindNext(Build);
        finally
          FindClose(Build);
        end;
    until Result or not FindNext(Package);
  finally
    FindClose(Package);
  end;
end;

{ Same places the app itself looks (Services\FfmpegLocator.cs). }
function IsFfmpegInstalled: Boolean;
var
  PathValue: String;
begin
  Result := DirHasFfmpeg(ExpandConstant('{localappdata}\Microsoft\WinGet\Links'))
         or DirHasFfmpeg(ExpandConstant('{commonpf64}\WinGet\Links'))
         or PathListHasFfmpeg(GetEnv('PATH'));
  if not Result and RegQueryStringValue(HKCU, 'Environment', 'Path', PathValue) then
    Result := PathListHasFfmpeg(PathValue);
  if not Result and RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', PathValue) then
    Result := PathListHasFfmpeg(PathValue);
  if not Result then
    Result := WingetPackagesHaveFfmpeg(ExpandConstant('{localappdata}\Microsoft\WinGet\Packages'))
           or WingetPackagesHaveFfmpeg(ExpandConstant('{commonpf64}\WinGet\Packages'));
  if not Result then
    Result := DirHasFfmpeg('C:\ffmpeg\bin')
           or DirHasFfmpeg(ExpandConstant('{commonpf64}\ffmpeg\bin'))
           or FileExists('C:\ProgramData\chocolatey\bin\ffmpeg.exe')
           or DirHasFfmpeg(GetEnv('USERPROFILE') + '\scoop\shims');
end;

function GetWingetExe(Param: String): String;
begin
  Result := ExpandConstant('{localappdata}\Microsoft\WindowsApps\winget.exe');
end;

function WingetAvailable: Boolean;
begin
  Result := FileExists(GetWingetExe(''));
end;

function FfmpegMissing: Boolean;
begin
  if not FfmpegChecked then
  begin
    FfmpegFound := IsFfmpegInstalled;
    FfmpegChecked := True;
  end;
  Result := not FfmpegFound;
end;

{ The FFmpeg task is only shown (ticked) when FFmpeg is missing and winget is there to install it. }
function OfferFfmpegInstall: Boolean;
begin
  Result := FfmpegMissing and WingetAvailable;
end;

procedure ShowManualFfmpegHelp(const Intro: String);
begin
  SuppressibleMsgBox(Intro + #13#10#13#10 +
    '{#AppName} needs FFmpeg to record (the live view works without it). To install it, open PowerShell and run:' + #13#10#13#10 +
    '    winget install Gyan.FFmpeg' + #13#10#13#10 +
    'or put ffmpeg.exe next to RtspRecorder.exe, or choose it on the app''s Settings tab.',
    mbInformation, MB_OK, IDOK);
end;

procedure CheckFfmpegAfterInstall;
begin
  FfmpegChecked := False;
  if FfmpegMissing then
    ShowManualFfmpegHelp('FFmpeg could not be installed automatically.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  { FFmpeg missing and no winget to install it with: explain what to do instead. }
  if (CurStep = ssPostInstall) and FfmpegMissing and not WingetAvailable then
    ShowManualFfmpegHelp('FFmpeg was not found on this PC, and winget isn''t available to install it.');
end;

{ ---------------------------------------------------------------- the app running, and updates

  The app updates itself by running this Setup with
    /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /UPDATEAPP="<path of RtspRecorder.exe>"
  and then closing. Setup waits for it to close, installs, and starts it again (also if the update failed, so
  the old version carries on). }

function RestartAppPath: String;
begin
  Result := ExpandConstant('{param:UPDATEAPP|}');
  if (Result <> '') and (CompareText(ExtractFileName(Result), '{#AppExeName}') <> 0) then
    Result := '';
end;

function AppRunning: Boolean;
begin
  Result := CheckForMutexes('{#AppMutexName}');
end;

{ Like AppMutex: while the app runs, ask to close it (OK) or stop (Cancel). Silent with /SUPPRESSMSGBOXES, it
  stops without changing anything. An update started by the app first gives it up to 2 minutes to close. }
function AppClosed(const RunningMessage: String): Boolean;
var
  Waited: Integer;
begin
  if RestartAppPath <> '' then
  begin
    Waited := 0;
    while AppRunning and (Waited < 120000) do
    begin
      Sleep(250);
      Waited := Waited + 250;
    end;
    if not AppRunning then
      Log('The app has closed for the update.');
  end;

  Result := True;
  while AppRunning do
  begin
    if SuppressibleMsgBox(FmtMessage(RunningMessage, ['{#AppName}']), mbError, MB_OKCANCEL, IDCANCEL) <> IDOK then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

function InitializeSetup: Boolean;
begin
  Result := AppClosed(SetupMessage(msgSetupAppRunningError));
end;

function InitializeUninstall: Boolean;
begin
  Result := AppClosed(SetupMessage(msgUninstallAppRunningError));
end;

procedure DeinitializeSetup;
var
  Path: String;
  ErrorCode: Integer;
begin
  Path := RestartAppPath;
  { Also when something else stopped the update (the app was started again meanwhile, it just comes forward). }
  if (Path <> '') and FileExists(Path) then
  begin
    Log('Starting the app again: ' + Path);
    ShellExec('', Path, '--after-update', ExtractFileDir(Path), SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;
