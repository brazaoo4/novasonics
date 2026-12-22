#ifndef MyAppVersion
#define MyAppVersion "1.2.3"
#endif

[Setup]
AppId={{9F6C8A42-5D12-4B7E-971E-A37F55CE8D92}
AppName=NovaSonics
AppVersion={#MyAppVersion}
AppVerName=NovaSonics v{#MyAppVersion}
AppPublisher=NovaSonics Open Source
AppPublisherURL=https://github.com/brazaoo4/novasonics
AppSupportURL=https://github.com/brazaoo4/novasonics/issues
AppUpdatesURL=https://github.com/brazaoo4/novasonics/releases
DefaultDirName={autopf}\NovaSonics
DefaultGroupName=NovaSonics
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\NovaSonics.exe
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=..\dist
OutputBaseFilename=NovaSonics-Setup-v{#MyAppVersion}
SetupIconFile=..\NovaSonics\Resources\app.ico
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=force
RestartApplications=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "startupentry"; Description: "Start NovaSonics automatically with Windows (Minimized to Tray)"; GroupDescription: "Startup options:"

[InstallDelete]
; Prune obsolete v1.1.x dependencies removed in v1.2.0 (.NET 10 / NAudio.Wasapi 3.3 / native tray toasts)
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"
Type: files; Name: "{app}\WinRT.Runtime.dll"
Type: files; Name: "{app}\Microsoft.Toolkit.Uwp.Notifications.dll"
Type: files; Name: "{app}\NAudio.dll"
Type: files; Name: "{app}\NAudio.Asio.dll"
Type: files; Name: "{app}\NAudio.Midi.dll"
Type: files; Name: "{app}\NAudio.WinForms.dll"
Type: files; Name: "{app}\NAudio.WinMM.dll"
Type: files; Name: "{app}\update.ps1"

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\NovaSonics"; Filename: "{app}\NovaSonics.exe"; IconFilename: "{app}\NovaSonics.exe"
Name: "{group}\{cm:UninstallProgram,NovaSonics}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\NovaSonics"; Filename: "{app}\NovaSonics.exe"; Tasks: desktopicon

[Registry]
; Autorun entry when startup task is selected
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "NovaSonics"; ValueData: """{app}\NovaSonics.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: startupentry

[Run]
Filename: "{app}\NovaSonics.exe"; Description: "Launch NovaSonics"; Flags: nowait postinstall skipifsilent

[Code]
// Helper function to kill running instances before install or uninstall so locked binaries never block updates
procedure StopNovaSonicsProcess();
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /IM NovaSonics.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

// Check whether .NET 10.0 Desktop Runtime (x64) is installed (system-wide or user-local .dotnet)
function HasDotNet10DesktopInDir(const BaseDir: string): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if BaseDir = '' then Exit;
  if FindFirst(AddBackslash(BaseDir) + 'shared\Microsoft.WindowsDesktop.App\10.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function HasDotNet10InRegistry(const RootKey: Integer): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(RootKey, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App', Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Pos('10.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function IsDotNet10DesktopInstalled(): Boolean;
var
  InstallLoc: string;
begin
  Result := False;

  // Microsoft's .NET x64 installer writes sharedfx entries under WOW6432Node (HKLM32)
  if HasDotNet10InRegistry(HKLM32) or HasDotNet10InRegistry(HKLM64) then
  begin
    Result := True;
    Exit;
  end;

  if RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', InstallLoc) and
     HasDotNet10DesktopInDir(InstallLoc) then
  begin
    Result := True;
    Exit;
  end;

  if HasDotNet10DesktopInDir(ExpandConstant('{commonpf64}\dotnet')) then
  begin
    Result := True;
    Exit;
  end;

  if HasDotNet10DesktopInDir(GetEnv('DOTNET_ROOT')) or
     HasDotNet10DesktopInDir(AddBackslash(GetEnv('USERPROFILE')) + '.dotnet') then
  begin
    Result := True;
    Exit;
  end;
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  if not IsDotNet10DesktopInstalled() then
  begin
    // In silent/in-app upgrades (e.g. v1.1.x -> v1.2.x), abort cleanly before stopping the running app
    // so a working older installation is never overwritten with an unrunnable binary.
    if WizardSilent() then
    begin
      Result := False;
      Exit;
    end;

    if MsgBox(
      'NovaSonics requires the .NET 10.0 Desktop Runtime (x64), which was not detected on this PC.' + #13#10 + #13#10 +
      'Click Yes to open the official Microsoft download page now (recommended), or No to continue installing anyway.',
      mbConfirmation, MB_YESNO) = IDYES then
    begin
      ShellExec('open', 'https://dotnet.microsoft.com/en-us/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
      Result := False;
      Exit;
    end;
  end;

  StopNovaSonicsProcess();
  Result := True;
end;

function InitializeUninstall(): Boolean;
begin
  StopNovaSonicsProcess();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Clean up autorun registry entry on uninstall if it exists
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'NovaSonics');
  end;
end;
