; Inno Setup script for Ready RTSP Viewer/Recorder.
; Build it with build.ps1 (publishes the app into "stage" first), or compile this file in Inno Setup 6
; after running:  dotnet publish ..\RtspRecorder -c Release -r win-x64 --self-contained true -o stage
;
; Updates: the app downloads this installer from the newest GitHub release and runs it with /UPDATE=auto (nothing
; shown; the app comes back as it was, without taking the focus), /UPDATE=click (its progress shown; the app comes back
; in front, on the Updates card) or /UPDATE=exit (nothing shown, as the app exits; it isn't started again), plus
; /UPDATEPID=<its process ID> (the installer waits for that process to end before it puts anything in) and
; /UPDATEAPP=<its RtspRecorder.exe>. The app is started again whether or not the update went in, and it tells by its
; own version. Versions before 1.10.0 run it with /UPDATEAPP alone; that still works the same way.
;
; /DTestBuild makes an installer for trying updates without touching a real install: another name, ID, folder and
; running-app name (test copies set RTSPRECORDER_APP_MUTEX=RtspRecorder_AppRunning_Test), and no old shortcuts removed.
; /DTestFail (with /DTestBuild) makes one that stops before installing. /DStageDir=<folder> takes the app from there.
;
; /DManifest=<file> (build.ps1 makes it) lists the SHA-256 of every file in the stage folder. With it, an update leaves
; alone the files that are the same already (nearly all of them: the .NET runtime, VLC, the model), so the app is back
; sooner. Without it, every file is put in again.

#ifdef TestBuild
  #define AppName      "Ready RTSP Viewer/Recorder Test"
  #define AppFileName  "Ready RTSP Viewer-Recorder Test"
  #define ViewerName   "Ready RTSP Viewer Test"
#else
  #define AppName      "Ready RTSP Viewer/Recorder"
  ; Windows doesn't allow "/" in folder and shortcut names.
  #define AppFileName  "Ready RTSP Viewer-Recorder"
  ; The "Viewer only" installation's name (shortcuts, Apps list).
  #define ViewerName   "Ready RTSP Viewer"
#endif
; Put next to the app by a "Viewer only" installation; the app then starts as the viewer (ViewerApp.cs).
#define ViewerMarker "viewer-only"
; Only in the full installation: people and vehicle detection (ONNX Runtime, DirectML, the model) and the web
; page (ASP.NET Core). About 108 MB the viewer doesn't need.
#define FullOnlyFiles "Microsoft.AspNetCore.*,Microsoft.Extensions.*,Microsoft.ML.OnnxRuntime.dll,onnxruntime*,DirectML.dll,\Models"
#define AppExeName   "RtspRecorder.exe"
#define AppUrl       "https://github.com/seenixh/ReadyRTSPViewerRecorder"
; Held by every running copy of the app (App.xaml.cs, RunningMutexName).
#ifdef TestBuild
  #define AppMutexName "RtspRecorder_AppRunning_Test"
#else
  #define AppMutexName "RtspRecorder_AppRunning"
#endif
; Held by this Setup and the uninstaller while they're open (App.xaml.cs, SetupMutexName): see OnlySetup in [Code].
#ifdef TestBuild
  #define SetupMutexName "RtspRecorder_SetupRunning_Test"
#else
  #define SetupMutexName "RtspRecorder_SetupRunning"
#endif
#ifndef StageDir
  #define StageDir "stage"
#endif
#if Pos(":", StageDir) > 0
  #define StagePath StageDir
#else
  #define StagePath AddBackslash(SourcePath) + StageDir
#endif
; "1.1.0.0" -> "1.1.0" (taken from the published exe, i.e. <Version> in RtspRecorder.csproj)
#define AppVersion   RemoveFileExt(GetVersionNumbersString(StagePath + "\" + AppExeName))

[Setup]
; Keep AppId the same in every version so upgrades replace the previous install.
#ifdef TestBuild
AppId={{3E9A1C47-6B2D-4F80-A5C3-9D17E2B48F06}
#else
AppId={{57770225-C9A9-49E0-9CF1-93AEF76DC05F}
#endif
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}
; The app's updater checks this name (a test installer has it too).
VersionInfoProductName=Ready RTSP Viewer/Recorder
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
; Windows is asked who uses the app's program only, not every one of its 1,400 files (that took 3 to 11 seconds, with
; the app closed): only the app itself uses those.
CloseApplicationsFilter={#AppExeName}

OutputDir=Output
#ifdef TestBuild
OutputBaseFilename=ReadyRTSPViewerRecorder-{#AppVersion}-Setup-TEST
#else
OutputBaseFilename=ReadyRTSPViewerRecorder-{#AppVersion}-Setup
#endif
SetupIconFile=..\RtspRecorder\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={code:InstalledName}
WizardStyle=modern
#ifdef TestBuild
Compression=lzma2/fast
#else
Compression=lzma2/max
#endif
SolidCompression=yes
LZMANumBlockThreads=4

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start {#AppName} when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked; Check: IsFull
Name: "viewerstartup"; Description: "Start {#ViewerName} when I sign in to Windows"; GroupDescription: "Startup:"; Flags: unchecked; Check: IsViewerOnly
Name: "ffmpeg"; Description: "Install FFmpeg with winget (needed for recording; uses the internet)"; GroupDescription: "FFmpeg was not found on this PC:"; Check: OfferFfmpegInstall

[Files]
; First what changes with every version: everything is packed in one piece, so what comes after the last file an update
; needs isn't even unpacked.
#ifdef Manifest
Source: "{#Manifest}"; DestName: "files.sha256"; Flags: dontcopy
#endif
Source: "{#ViewerMarker}"; DestDir: "{app}"; Flags: ignoreversion; Check: IsViewerOnly
Source: "ThirdPartyNotices.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "licenses\*"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\RtspRecorder.*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion
; The rest: only what's new or different (IsNew)
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,DirectML.Debug.dll,\RtspRecorder.*,{#FullOnlyFiles}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsNew
Source: "{#StageDir}\Microsoft.AspNetCore.*"; DestDir: "{app}"; Flags: ignoreversion; Check: IsFull and IsNew
Source: "{#StageDir}\Microsoft.Extensions.*"; DestDir: "{app}"; Flags: ignoreversion; Check: IsFull and IsNew
Source: "{#StageDir}\Microsoft.ML.OnnxRuntime.dll"; DestDir: "{app}"; Flags: ignoreversion; Check: IsFull and IsNew
Source: "{#StageDir}\onnxruntime*.dll"; DestDir: "{app}"; Flags: ignoreversion; Check: IsFull and IsNew
Source: "{#StageDir}\DirectML.dll"; DestDir: "{app}"; Flags: ignoreversion; Check: IsFull and IsNew
Source: "{#StageDir}\Models\*"; DestDir: "{app}\Models"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsFull and IsNew

[InstallDelete]
#ifndef TestBuild
; Shortcuts from before the app was renamed (the new ones replace them).
Type: files; Name: "{autoprograms}\RTSP Recorder.lnk"
Type: files; Name: "{autodesktop}\RTSP Recorder.lnk"
Type: files; Name: "{userstartup}\RTSP Recorder.lnk"
#endif
; Changing between the full installation and Viewer only.
Type: files; Name: "{app}\{#ViewerMarker}"; Check: IsFull
Type: files; Name: "{autoprograms}\{#ViewerName}.lnk"; Check: IsFull
Type: files; Name: "{autodesktop}\{#ViewerName}.lnk"; Check: IsFull
Type: files; Name: "{userstartup}\{#ViewerName}.lnk"; Check: IsFull
Type: files; Name: "{autoprograms}\{#AppFileName}.lnk"; Check: IsViewerOnly
Type: files; Name: "{autodesktop}\{#AppFileName}.lnk"; Check: IsViewerOnly
Type: files; Name: "{userstartup}\{#AppFileName}.lnk"; Check: IsViewerOnly
Type: files; Name: "{app}\Microsoft.AspNetCore.*"; Check: IsViewerOnly
Type: files; Name: "{app}\Microsoft.Extensions.*"; Check: IsViewerOnly
Type: files; Name: "{app}\Microsoft.ML.OnnxRuntime.dll"; Check: IsViewerOnly
Type: files; Name: "{app}\onnxruntime*"; Check: IsViewerOnly
Type: files; Name: "{app}\DirectML.dll"; Check: IsViewerOnly
Type: filesandordirs; Name: "{app}\Models"; Check: IsViewerOnly

[Icons]
Name: "{autoprograms}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"; Check: IsFull
Name: "{autodesktop}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; Check: IsFull
Name: "{userstartup}\{#AppFileName}"; Filename: "{app}\{#AppExeName}"; Tasks: startup; Check: IsFull
Name: "{autoprograms}\{#ViewerName}"; Filename: "{app}\{#AppExeName}"; Check: IsViewerOnly
Name: "{autodesktop}\{#ViewerName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; Check: IsViewerOnly
Name: "{userstartup}\{#ViewerName}"; Filename: "{app}\{#AppExeName}"; Tasks: viewerstartup; Check: IsViewerOnly

[Run]
Filename: "{code:GetWingetExe}"; \
  Parameters: "install --id Gyan.FFmpeg -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity"; \
  StatusMsg: "Installing FFmpeg with winget. This can take a minute or two..."; \
  Flags: runhidden waituntilterminated; Tasks: ffmpeg; AfterInstall: CheckFfmpegAfterInstall
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: IsFull
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#ViewerName}}"; Flags: nowait postinstall skipifsilent; Check: IsViewerOnly

[Code]
var
  FfmpegChecked: Boolean;
  FfmpegFound: Boolean;
  TypePage: TWizardPage;
  FullRadio, ViewerRadio: TNewRadioButton;
  ViewerOnlyChoice: Boolean;

{ ---------------------------------------------------------------- only the files that are new or different

  The manifest has a line per file of this version, "<path>=<SHA-256>". A file that's there with the very same content
  is left as it is. Only over an installation Setup made before (so the uninstaller knows the file already), and never
  for the app's own files, which always go in. Files are compared by content, not by date or version, so a damaged or
  changed one is replaced. }

var
  Manifest, SameFiles, OtherFiles: TStringList;

procedure LoadManifest;
begin
#ifdef Manifest
  if Manifest <> nil then Exit;
  Manifest := TStringList.Create;
  SameFiles := TStringList.Create;
  OtherFiles := TStringList.Create;
  try
    ExtractTemporaryFile('files.sha256');
    Manifest.LoadFromFile(ExpandConstant('{tmp}\files.sha256'));
  except
    Log('The list of files could not be read, so every file is put in: ' + GetExceptionMessage);
    Manifest.Clear;
  end;
  Manifest.Sorted := True;
  SameFiles.Sorted := True;
  OtherFiles.Sorted := True;
#endif
end;

{ Is the file at Folder\Name the same as this version's? (Looked at once: Setup asks several times.) }
function IsSame(const Folder, Name: String): Boolean;
var
  Path: String;
begin
  Path := AddBackslash(Folder) + Name;
  Result := SameFiles.IndexOf(Path) >= 0;
  if Result or (OtherFiles.IndexOf(Path) >= 0) then Exit;
  try
    Result := FileExists(Path) and (Manifest.IndexOf(Name + '=' + GetSHA256OfFile(Path)) >= 0);
  except
    Result := False;
  end;
  if Result then
    SameFiles.Add(Path)
  else
    OtherFiles.Add(Path);
end;

{ Compares the installed files while the app is still closing for an update, so that doesn't take any time later. }
procedure CompareFiles(const Folder: String);
var
  I: Integer;
  Name: String;
begin
  LoadManifest;
  if (Manifest = nil) or not FileExists(AddBackslash(Folder) + 'unins000.dat') then Exit;
  for I := 0 to Manifest.Count - 1 do
  begin
    Name := Manifest[I];
    IsSame(Folder, Copy(Name, 1, Pos('=', Name) - 1));
  end;
  Log(Format('%d of %d files are the same already.', [SameFiles.Count, Manifest.Count]));
end;

{ Check for a file: it's new, or different from the one that's there. }
function IsNew: Boolean;
var
  Folder, Path: String;
begin
  Result := True;
  LoadManifest;
  if (Manifest = nil) or (Manifest.Count = 0) then Exit;
  try
    Folder := AddBackslash(ExpandConstant('{app}'));
    Path := ExpandConstant(CurrentFileName);
  except
    Exit; { asked before the folder is known }
  end;
  if (CompareText(Copy(Path, 1, Length(Folder)), Folder) = 0) and FileExists(Folder + 'unins000.dat') then
    Result := not IsSame(Folder, Copy(Path, Length(Folder) + 1, Length(Path)));
end;

{ ---------------------------------------------------------------- full installation or viewer only

  Chosen on the "Installation type" page; Full unless this PC has Viewer only already. Silent installs:
  /INSTALLTYPE=full or /INSTALLTYPE=viewer (without it, the same type as before). }

const
  InstallTypeKey = 'InstallType';

function IsViewerOnly: Boolean;
begin
  Result := ViewerOnlyChoice;
end;

function IsFull: Boolean;
begin
  Result := not ViewerOnlyChoice;
end;

function InstalledName(Param: String): String;
begin
  if ViewerOnlyChoice then
    Result := '{#ViewerName}'
  else
    Result := '{#AppName}';
end;

procedure SelectFull(Sender: TObject);
begin
  FullRadio.Checked := True;
end;

procedure SelectViewer(Sender: TObject);
begin
  ViewerRadio.Checked := True;
end;

{ A radio button with a bold caption and a wrapped description under it (clicking the text picks it too). }
function AddChoice(const Caption, Description: String; Top: Integer; OnPick: TNotifyEvent; var Radio: TNewRadioButton): Integer;
var
  Text: TNewStaticText;
begin
  Radio := TNewRadioButton.Create(TypePage);
  Radio.Parent := TypePage.Surface;
  Radio.Left := 0;
  Radio.Top := Top;
  Radio.Width := TypePage.SurfaceWidth;
  Radio.Height := ScaleY(20);
  Radio.Caption := Caption;
  Radio.Font.Style := [fsBold];

  Text := TNewStaticText.Create(TypePage);
  Text.Parent := TypePage.Surface;
  Text.Left := ScaleX(20);
  Text.Top := Radio.Top + Radio.Height + ScaleY(2);
  Text.Width := TypePage.SurfaceWidth - ScaleX(20);
  Text.AutoSize := False;
  Text.WordWrap := True;
  Text.Height := ScaleY(34);
  Text.Caption := Description;
  Text.OnClick := OnPick;
  Result := Text.Top + Text.Height + ScaleY(14);
end;

procedure InitializeWizard;
var
  Choice: String;
  Top: Integer;
  Note: TNewStaticText;
begin
  Choice := Lowercase(ExpandConstant('{param:INSTALLTYPE|}'));
  if (Choice <> 'viewer') and (Choice <> 'full') then
    Choice := GetPreviousData(InstallTypeKey, 'full');
  ViewerOnlyChoice := Choice = 'viewer';

  TypePage := CreateCustomPage(wpWelcome, 'Installation type', 'What should be installed on this PC?');
  Top := AddChoice('Full installation',
    'Records your camera, finds people and vehicles, and includes the viewer and the web page. Install this on the PC that records.',
    0, @SelectFull, FullRadio);
  Top := AddChoice('Viewer only ({#ViewerName})',
    'Watch the live picture and recordings from a PC that runs the full installation, over your home network. Nothing is recorded on this PC.',
    Top, @SelectViewer, ViewerRadio);
  FullRadio.Checked := not ViewerOnlyChoice;
  ViewerRadio.Checked := ViewerOnlyChoice;

  Note := TNewStaticText.Create(TypePage);
  Note.Parent := TypePage.Surface;
  Note.Left := 0;
  Note.Top := Top + ScaleY(4);
  Note.Width := TypePage.SurfaceWidth;
  Note.AutoSize := False;
  Note.WordWrap := True;
  Note.Height := ScaleY(34);
  Note.Caption := 'To watch from a phone or tablet, you don''t need to install anything: turn on the web page on the recording PC (Settings tab, Web access).';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  if CurPageID = TypePage.ID then
    ViewerOnlyChoice := ViewerRadio.Checked;
  Result := True;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  if ViewerOnlyChoice then
    SetPreviousData(PreviousDataKey, InstallTypeKey, 'viewer')
  else
    SetPreviousData(PreviousDataKey, InstallTypeKey, 'full');
end;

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

{ The FFmpeg task is only shown (ticked) when FFmpeg is missing and winget is there to install it (the full
  installation only: the viewer doesn't record). }
function OfferFfmpegInstall: Boolean;
begin
  Result := IsFull and FfmpegMissing and WingetAvailable;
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
  if (CurStep = ssPostInstall) and IsFull and FfmpegMissing and not WingetAvailable then
    ShowManualFfmpegHelp('FFmpeg was not found on this PC, and winget isn''t available to install it.');
end;

{ ---------------------------------------------------------------- the app running, and updates

  The app updates itself by running this Setup with /UPDATE=auto|click|exit /UPDATEPID=<its process ID>
  /UPDATEAPP="<path of RtspRecorder.exe>" (see the top) and then closing. Setup waits for it to close, installs,
  and starts it again (also if the update failed, so the old version carries on), unless it ran as the app
  exited. Versions before 1.10.0 pass /UPDATEAPP alone: Setup waits for the app to close and starts it again. }

var
  UpdateMode: String;  // auto, click or exit; empty for an update from a version before 1.10.0, or a normal install

const
  SYNCHRONIZE = $00100000;
  WAIT_TIMEOUT = $00000102;
  SW_SHOWNOACTIVATE = 4;

function OpenProcess(Access: DWORD; Inherit: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function CreateMutex(Attributes: Integer; InitialOwner: BOOL; Name: String): THandle;
  external 'CreateMutexW@kernel32.dll stdcall';

{ Waits (up to 2 minutes) for the app that started this update to close. }
procedure WaitForUpdatingCopy;
var
  Pid: Integer;
  Handle: THandle;
begin
  Pid := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  if Pid <= 0 then Exit;
  Handle := OpenProcess(SYNCHRONIZE, False, Pid);
  if Handle = 0 then Exit;
  try
    WaitForSingleObject(Handle, 120000);
    Log('The app has closed for the update.');
  finally
    CloseHandle(Handle);
  end;
end;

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

{ One Setup or uninstaller at a time: an update can go in as the app exits, just when you're installing a version by
  hand, and two putting files in at once could leave a mix of both. The later one waits for the other to finish: a
  silent one for up to 2 minutes, then it stops without changing anything; otherwise a message says so. An update the
  app comes back from waits only 10 seconds, as nothing is recorded meanwhile (the app also looks before starting one).
  Held until this Setup ends. The app doesn't start an update while it's there (Updater.OtherSetupRunning). }
function OnlySetup(Silent: Boolean): Boolean;
var
  Handle: THandle;
  Wait: DWORD;
begin
  Result := True;
  Handle := CreateMutex(0, False, '{#SetupMutexName}');
  if Handle = 0 then Exit;
  if (UpdateMode = 'auto') or (UpdateMode = 'click') then
    Wait := 10000
  else if Silent then
    Wait := 120000
  else
    Wait := 3000;
  while WaitForSingleObject(Handle, Wait) = WAIT_TIMEOUT do
  begin
    Log('Another Setup of the app is still at work.');
    if Silent or (SuppressibleMsgBox('Another Setup of {#AppName} is running. It may be an update that is going in by itself, which takes a few seconds.' + #13#10#13#10 +
        'Wait for it to finish (or close it), then click Retry.', mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY) then
    begin
      CloseHandle(Handle);
      Result := False;
      Exit;
    end;
  end;
end;

{ Like AppMutex: while the app runs, ask to close it (OK) or stop (Cancel). Silent with /SUPPRESSMSGBOXES, it
  stops without changing anything. An update started by the app first gives it up to 2 minutes to close. }
function AppClosed(const RunningMessage: String; Silent: Boolean): Boolean;
var
  Waited: Integer;
begin
  if UpdateMode <> '' then
    WaitForUpdatingCopy
  else if RestartAppPath <> '' then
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

  Result := OnlySetup(Silent);
  if not Result then Exit;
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
  UpdateMode := Lowercase(ExpandConstant('{param:UPDATE|}'));
  if (UpdateMode <> 'auto') and (UpdateMode <> 'click') and (UpdateMode <> 'exit') then
    UpdateMode := '';
  if RestartAppPath <> '' then
    CompareFiles(ExtractFileDir(RestartAppPath));
  Result := AppClosed(SetupMessage(msgSetupAppRunningError), WizardSilent);
end;

#ifdef TestFail
{ A test installer that stops before putting anything in, as a failed update would. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := 'This test installer stops here (/DTestFail).';
end;
#endif

function InitializeUninstall: Boolean;
begin
  Result := AppClosed(SetupMessage(msgUninstallAppRunningError), UninstallSilent);
end;

procedure DeinitializeSetup;
var
  Path: String;
  ErrorCode: Integer;
  Show: Integer;
begin
  Path := RestartAppPath;
  { An update that ran as the app exited: the app isn't started again. }
  if UpdateMode = 'exit' then Exit;
  { Also when something else stopped the update (the app was started again meanwhile, it just comes forward). }
  if (Path <> '') and FileExists(Path) then
  begin
    Log('Starting the app again: ' + Path);
    { One that went in by itself comes back without taking the focus. }
    if UpdateMode = 'auto' then
      Show := SW_SHOWNOACTIVATE
    else
      Show := SW_SHOWNORMAL;
    ShellExec('', Path, '--after-update', ExtractFileDir(Path), Show, ewNoWait, ErrorCode);
  end;
end;
