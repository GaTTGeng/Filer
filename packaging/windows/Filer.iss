; Inno Setup 6 script for Filer (Windows x64)
; Build via:
;   ISCC.exe /DMyAppVersion=1.0.0 /DPublishDir=..\..\artifacts\publish\win-x64 /DOutputDir=..\..\artifacts\release packaging\windows\Filer.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\..\artifacts\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\artifacts\release"
#endif

#define MyAppName "Filer"
#define MyAppPublisher "Filer Contributors"
#define MyAppURL "https://github.com/GaTTGeng/Filer"
#define MyAppExeName "Filer.Desktop.exe"
#define MyAppMutex "Filer.Desktop.Running"

[Setup]
AppId={{8E9A7B2C-4D5F-4E1A-9B3C-6F2A1D8E5C70}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoDescription=Filer Setup (restart-v1)
VersionInfoOriginalFileName=Filer-setup-background-update-v1.exe
VersionInfoProductTextVersion={#MyAppVersion}
Uninstallable=not IsRestartSlot
CreateUninstallRegKey=not IsRestartSlot
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=Filer-{#MyAppVersion}-win-x64-setup
SetupIconFile=..\..\backend\src\Filer.Desktop\Assets\filer.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
AppMutex={#MyAppMutex}
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no
MinVersion=10.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef MachineUpdaterDir
Source: "{#MachineUpdaterDir}\*"; DestDir: "{app}\machine-updater"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsManagedMachineInstall
#endif

[Icons]
Check: not IsRestartSlot; Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Check: not IsRestartSlot; Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Check: not IsRestartSlot; Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait postinstall; Check: ShouldLaunchAfterSilentUpdate

[UninstallDelete]
Type: filesandordirs; Name: "{app}\.filer-versions"
Type: files; Name: "{app}\restart-layout.txt"
Type: filesandordirs; Name: "{app}\dist"
Type: files; Name: "{app}\install-scope.txt"
#ifdef MachineUpdaterDir
Type: filesandordirs; Name: "{app}\machine-updater"; Check: IsDefaultMachineRoot
#endif

[Code]
const
  WebView2ClientGuid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2DownloadUrl = 'https://developer.microsoft.com/microsoft-edge/webview2/';

function IsMachineSlot(): Boolean;
begin
  Result := ExpandConstant('{param:FILER_MACHINE_SLOT|}') <> '';
end;

function IsRestartSlot(): Boolean;
begin
  Result := IsMachineSlot or (ExpandConstant('{param:FILER_SLOT|}') <> '');
end;

function IsDefaultMachineRoot(): Boolean;
begin
  Result := CompareText(ExpandConstant('{app}'), ExpandConstant('{commonpf64}\Filer')) = 0;
end;

function IsManagedMachineInstall(): Boolean;
begin
#ifdef MachineUpdaterDir
  Result := IsAdminInstallMode and IsDefaultMachineRoot and (not IsRestartSlot);
#else
  Result := False;
#endif
end;

function TrustedMachineDirectories(var ExitCode: Integer): Boolean;
var
  Script: String;
  Output: TExecOutput;
  I: Integer;
begin
  { Validate ACLs before launching any installed service executable. Do not use user profiles,
    environment-supplied commands or user-selected paths in an elevated PowerShell invocation. }
  Script :=
    '$ErrorActionPreference=''Stop''; $env:PSModulePath=Join-Path $PSHOME ''Modules''; ' +
    '$admins=@(''S-1-5-18'',''S-1-5-32-544'',''S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464''); ' +
    '$pf=[Environment]::GetFolderPath(''ProgramFiles''); $root=Join-Path $pf ''Filer''; ' +
    'function TestProtected($p) { ' +
      '$i=Get-Item -LiteralPath $p -Force; if($i.Attributes -band [IO.FileAttributes]::ReparsePoint){throw (''Reparse point: ''+$p)}; ' +
      '$a=Get-Acl -LiteralPath $p; $sid=[Security.Principal.SecurityIdentifier]; ' +
      'if($a.GetOwner($sid).Value -notin $admins){throw (''Untrusted owner: ''+$p+'' ''+$a.GetOwner($sid).Value)}; ' +
      'foreach($r in $a.GetAccessRules($true,$true,$sid)){ ' +
        'if($r.AccessControlType -eq ''Allow'' -and -not ($r.PropagationFlags -band 2) -and ' +
          '($r.FileSystemRights -band 0x400d0156) -and $r.IdentityReference.Value -notin $admins){throw (''Untrusted write access: ''+$p+'' ''+$r.IdentityReference.Value)} ' +
      '} ' +
    '}; TestProtected $pf; if(Test-Path -LiteralPath $root){ TestProtected $root }; ' +
    '$up=Join-Path $root ''machine-updater''; if(Test-Path -LiteralPath $up){ ' +
      '$dirs=[System.Collections.Generic.Stack[string]]::new(); $dirs.Push($up); ' +
      'while($dirs.Count){$d=$dirs.Pop(); TestProtected $d; ' +
        'foreach($f in Get-ChildItem -LiteralPath $d -Force){ TestProtected $f.FullName; if($f.PSIsContainer){$dirs.Push($f.FullName)} } ' +
      '} ' +
    '}; exit 0';
  Result := ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoLogo -NoProfile -NonInteractive -Command "' + Script + '"', '',
    SW_HIDE, ewWaitUntilTerminated, ExitCode, Output);
  if Result then
  begin
    for I := 0 to GetArrayLength(Output.StdErr) - 1 do
      Log('Machine setup protection check: ' + Output.StdErr[I]);
    Result := not Output.Error and (ExitCode = 0);
  end
  else
    Log('Machine setup protection check could not start: ' + IntToStr(ExitCode));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Slot, Target, Root, Registered, Worker: String;
  I, ExitCode: Integer;
begin
  Result := '';
  if not IsRestartSlot then
  begin
    if IsManagedMachineInstall then
    begin
      if not TrustedMachineDirectories(ExitCode) then
      begin
        Result := 'The system update directory is not protected. Installation has stopped.';
        Exit;
      end;
      Worker := ExpandConstant('{app}\machine-updater\Filer.MachineUpdater.exe');
      if FileExists(Worker) and
        ((not Exec(Worker, '--stop', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or (ExitCode <> 0)) then
        Result := 'Could not stop the Filer system update service.';
    end;
    Exit;
  end;

  { A slot is a new isolated payload directory, never an in-place install. }
  Result := 'Filer restart target is invalid.';
  if IsMachineSlot then
    Slot := ExpandConstant('{param:FILER_MACHINE_SLOT|}')
  else
    Slot := ExpandConstant('{param:FILER_SLOT|}');
  if (Length(Slot) <> 32) or (not WizardSilent) or (IsMachineSlot <> IsAdminInstallMode) then
    Exit;
  for I := 1 to Length(Slot) do
    if Pos(Copy(Slot, I, 1), '0123456789abcdef') = 0 then
      Exit;

  Target := ExpandConstant('{app}');
  Root := ExtractFileDir(ExtractFileDir(Target));
  if IsMachineSlot then
  begin
    if (CompareText(Root, ExpandConstant('{commonpf64}\Filer')) <> 0) or
       (not FileExists(Root + '\machine-updater\machine-update-public.pem')) or
       (not RegQueryStringValue(HKLM64,
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9A7B2C-4D5F-4E1A-9B3C-6F2A1D8E5C70}_is1',
        'InstallLocation', Registered)) then
      Exit;
  end
  else if not RegQueryStringValue(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9A7B2C-4D5F-4E1A-9B3C-6F2A1D8E5C70}_is1',
    'InstallLocation', Registered) then
    Exit;
  if (CompareText(Root, RemoveBackslashUnlessRoot(Registered)) <> 0) or
      (CompareText(Target, Root + '\.filer-versions\' + Slot) <> 0) or
      (not FileExists(Root + '\restart-layout.txt')) or DirExists(Target) then
    Exit;
  Result := '';
end;

function ShouldLaunchAfterSilentUpdate(): Boolean;
var
  I: Integer;
begin
  Result := False;
  if (not WizardSilent) or IsRestartSlot then
    Exit;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), '/FILER_AUTOSTART') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function HasWebView2Key(RootKey: Integer; const SubKey: string): Boolean;
var
  Version: string;
begin
  Result := RegQueryStringValue(RootKey, SubKey, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0');
end;

function IsWebView2RuntimeInstalled(): Boolean;
begin
  Result :=
    HasWebView2Key(HKLM64, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\' + WebView2ClientGuid) or
    HasWebView2Key(HKLM32, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2ClientGuid) or
    HasWebView2Key(HKCU, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2ClientGuid);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorCode: Integer;
  ScopeValue: AnsiString;
begin
  if CurStep = ssPostInstall then
  begin
    if IsRestartSlot then
      Exit;
    { A completed manual installation supersedes any previously activated slot. }
    DeleteFile(ExpandConstant('{app}\.filer-versions\active.json'));
    DeleteFile(ExpandConstant('{app}\.filer-versions\pending.json'));
    SaveStringToFile(ExpandConstant('{app}\restart-layout.txt'), 'restart-v1', False);
    if IsAdminInstallMode then
      ScopeValue := 'machine'
    else
      ScopeValue := 'user';
    SaveStringToFile(ExpandConstant('{app}\install-scope.txt'), ScopeValue, False);

    if IsManagedMachineInstall and
      ((not Exec(ExpandConstant('{app}\machine-updater\Filer.MachineUpdater.exe'),
        '--register', '', SW_HIDE, ewWaitUntilTerminated, ErrorCode)) or (ErrorCode <> 0)) then
      RaiseException('Could not register the Filer system update service.');


    if (not WizardSilent) and (not IsWebView2RuntimeInstalled()) then
    begin
      if MsgBox(
        'Filer requires Microsoft Edge WebView2 Runtime, which was not detected on this machine.' + #13#10 + #13#10 +
        'Would you like to open the official Microsoft WebView2 Runtime download page now?',
        mbConfirmation, MB_YESNO) = IDYES then
      begin
        ShellExec('open', WebView2DownloadUrl, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
      end;
    end;
  end;
end;


procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Worker: String;
  ExitCode: Integer;
begin
  if (CurUninstallStep = usUninstall) and IsDefaultMachineRoot then
  begin
    Worker := ExpandConstant('{app}\machine-updater\Filer.MachineUpdater.exe');
    if FileExists(Worker) then
    begin
      if (not TrustedMachineDirectories(ExitCode)) or
         (not Exec(Worker, '--remove', '', SW_HIDE, ewWaitUntilTerminated, ExitCode)) or
         (ExitCode <> 0) then
        RaiseException('Could not safely remove the Filer system update service.');
    end;
  end;
end;
