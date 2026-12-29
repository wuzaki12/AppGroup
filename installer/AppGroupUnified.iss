#define MyAppName "AppGroup Fusion"
#define MyAppVersion "2.1.7"
#define MyAppPublisher "wuzaki12"
#define MyAppExeName "AppGroup.exe"
#define MyAppId "{{7C5B6B10-3D45-4B7A-9A2B-2C7F4E8D6A11}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/wuzaki12/AppGroup
AppSupportURL=https://github.com/wuzaki12/AppGroup/issues
DefaultDirName={localappdata}\Programs\AppGroupFusion
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=AppGroup-Setup-v{#MyAppVersion}-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
SetupLogging=yes
CloseApplications=no
RestartApplications=no
InfoBeforeFile=..\licenses\THIRD_PARTY_NOTICES.md

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\dist\AppGroup-Fusion-{#MyAppVersion}-win-x64\*"; DestDir: "{app}"; Excludes: "\config\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  Old64, Old32: Boolean;
  Finished: Boolean;

function StopReason: String;
var
  Locator, Services, Rows: Variant;
  Base, Query: String;
begin
  Result := '';
  try
    // Ask the owner to exit normally, preserving hidden windows and unsaved edits.
    // No image-wide termination. A different, accessible installation is left alone.
    Base := AddBackslash(ExpandConstant('{app}'));
    StringChangeEx(Base, '\', '\\', True);
    Query := 'SELECT Name FROM Win32_Process WHERE ' +
      '(Name="AppGroup.exe" OR Name="RightGravityStrip.exe" OR Name="AppGroupTrayHost64.exe" OR Name="AppGroupTrayHost32.exe") AND ' +
      '(ExecutablePath IS NULL OR ExecutablePath="' + Base + 'AppGroup.exe" OR ' +
      'ExecutablePath="' + Base + 'native\\rightstrip\\RightGravityStrip.exe" OR ' +
      'ExecutablePath="' + Base + 'native\\AppGroupTrayHost64.exe" OR ' +
      'ExecutablePath="' + Base + 'native\\AppGroupTrayHost32.exe")';
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Services := Locator.ConnectServer('.', 'root\CIMV2');
    Rows := Services.ExecQuery(Query);
    if Rows.Count > 0 then
      Result := 'Restore hidden windows and exit AppGroup Fusion and its helpers before continuing.';
  except
    Result := 'Unable to check running AppGroup processes. Check the Windows Management Instrumentation service and retry.';
  end;
end;

function ParkHook(Name: String; var Parked: Boolean): Boolean;
var
  Path: String;
begin
  Result := True;
  Path := ExpandConstant('{app}\native\') + Name;
  if Parked or (not FileExists(Path)) then exit;
  if FileExists(Path + '.old') then begin
    Result := False;
    exit;
  end;
  Parked := RenameFile(Path, Path + '.old');
  Result := Parked;
end;

procedure ResolveHook(Name: String; var Parked: Boolean);
var
  Path: String;
begin
  if not Parked then exit;
  Path := ExpandConstant('{app}\native\') + Name;
  if Finished then begin
    if not DeleteFile(Path + '.old') then Log('Close the old DLL owner before clearing ' + Path + '.old');
  end else if not FileExists(Path) then begin
    if not RenameFile(Path + '.old', Path) then Log('Restore manually from ' + Path + '.old');
  end;
  Parked := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := StopReason;
  if Result <> '' then exit;
  if (not ParkHook('RBHook64.dll', Old64)) or (not ParkHook('RBHook32.dll', Old32)) then begin
    Result := 'Cannot stage an old hook DLL. Close its owners and check native for a prior .old backup.';
    ResolveHook('RBHook64.dll', Old64);
    ResolveHook('RBHook32.dll', Old32);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then Finished := True;
end;

procedure DeinitializeSetup();
begin
  ResolveHook('RBHook64.dll', Old64);
  ResolveHook('RBHook32.dll', Old32);
end;

function InitializeUninstall(): Boolean;
var
  Reason: String;
begin
  Reason := StopReason;
  Result := Reason = '';
  if not Result then SuppressibleMsgBox(Reason, mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Scheduler, Folder, Task, Actions, Action: Variant;
  Name, Target: String;
begin
  if CurUninstallStep <> usUninstall then exit;
  Name := 'AppGroup_TrayHost_Elevated';
  try
    Scheduler := CreateOleObject('Schedule.Service');
    Scheduler.Connect();
    Folder := Scheduler.GetFolder('\');
    Task := Folder.GetTask(Name);
    Actions := Task.Definition.Actions;
    if Actions.Count <> 1 then exit;
    Action := Actions.Item(1);
    Target := Action.Path;
    if CompareText(RemoveQuotes(Target), ExpandConstant('{app}\native\AppGroupTrayHost64.exe')) = 0 then
      Folder.DeleteTask(Name, 0);
  except
    Log('Optional scheduled task absent or unavailable. No other task will be removed.');
  end;
end;
