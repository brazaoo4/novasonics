#ifndef MyAppVersion
#define MyAppVersion "2.3.0"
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
AppMutex=Local\NovaSonics_SingleInstance_Mutex
CloseApplications=yes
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
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\WinRT.Runtime.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\Microsoft.Toolkit.Uwp.Notifications.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\NAudio.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\NAudio.Asio.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\NAudio.Midi.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\NAudio.WinForms.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\NAudio.WinMM.dll"; Check: UpgradingNovaSonics
Type: files; Name: "{app}\update.ps1"; Check: IsLegacyUpdater

[Files]
Source: "..\publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\NovaSonics"; Filename: "{app}\NovaSonics.exe"; IconFilename: "{app}\NovaSonics.exe"
Name: "{group}\{cm:UninstallProgram,NovaSonics}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\NovaSonics"; Filename: "{app}\NovaSonics.exe"; Tasks: desktopicon

[Registry]
; Autorun entry when startup task is selected
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "NovaSonics"; ValueData: """{app}\NovaSonics.exe"" --minimized"; Tasks: startupentry

[Run]
Filename: "{app}\NovaSonics.exe"; Description: "Launch NovaSonics"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

function UpgradingNovaSonics(): Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\NovaSonics.exe')) and
            FileExists(ExpandConstant('{app}\unins000.dat'));
end;

// Only the unmodified v1.0.3 through v1.1.4 script (LF or CRLF) belongs to us.
function IsLegacyUpdater(): Boolean;
var
  Path, Hash: string;
begin
  Result := False;
  Path := ExpandConstant('{app}\update.ps1');
  if not UpgradingNovaSonics() or not FileExists(Path) then Exit;
  try
    Hash := Lowercase(GetSHA256OfFile(Path));
    Result := (Hash = 'd795e7e212b60dca79b6dba23b11db0fe53a45a83f115de703b3934e170caeba') or
              (Hash = '4ebbfa58c10fb4238519265375b9bca8dad26864953339a9346005a957acb153');
  except
    Log('Leaving unreadable update.ps1 in place.');
  end;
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

  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: string;
begin
  // A different installation may have taken ownership of the startup entry.
  if (CurUninstallStep = usPostUninstall) and
     RegQueryStringValue(HKCU, RunKey, 'NovaSonics', Value) and
     (CompareText(Value, ExpandConstant('"{app}\NovaSonics.exe" --minimized')) = 0) then
    RegDeleteValue(HKCU, RunKey, 'NovaSonics');
end;
