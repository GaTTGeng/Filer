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

[Code]
const
  WebView2ClientGuid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2DownloadUrl = 'https://developer.microsoft.com/microsoft-edge/webview2/';

function IsRestartSlot(): Boolean;
begin
  Result := ExpandConstant('{param:FILER_SLOT|}') <> '';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Slot, Target, Root, Registered: String;
  I: Integer;
begin
  Result := '';
  if not IsRestartSlot then
    Exit;

  { A slot is a new payload directory, never an in-place or elevated install. }
  Result := 'Filer restart target is invalid.';
  Slot := ExpandConstant('{param:FILER_SLOT|}');
  if (Length(Slot) <> 32) or IsAdminInstallMode or (not WizardSilent) then
    Exit;
  for I := 1 to Length(Slot) do
    if Pos(Copy(Slot, I, 1), '0123456789abcdef') = 0 then
      Exit;

  Target := ExpandConstant('{app}');
  Root := ExtractFileDir(ExtractFileDir(Target));
  if not RegQueryStringValue(HKCU,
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
