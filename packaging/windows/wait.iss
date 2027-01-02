; Inno Setup 6 script for WAIT (w8) Windows installer.
; Build via:
;   iscc /DMyAppVersion=1.0.0 /DMyBinaryPath=..\..\out\verify\win-x64\w8.exe /DMyOutputDir=..\..\out\release packaging\windows\wait.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef MyBinaryPath
  #define MyBinaryPath "..\..\out\verify\win-x64\w8.exe"
#endif
#ifndef MyOutputDir
  #define MyOutputDir "..\..\out\release"
#endif

#define MyAppName "WAIT (w8)"
#define MyAppPublisher "WAIT"
#define MyAppURL "https://github.com/wurenrumian/WAIT"
#define MyAppExeName "w8.exe"

[Setup]
AppId={{8F6A5E2C-4B9D-4F17-9E2A-7C3D5E1A9B4F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\WAIT
DefaultGroupName=WAIT
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\..\src\Wait.Cli\Assets\w8.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
ChangesEnvironment=yes
OutputDir={#MyOutputDir}
OutputBaseFilename=wait-setup-v{#MyAppVersion}-win-x64

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "addtopath"; Description: "Add WAIT (w8) to PATH (recommended for Orca and Magpie)"; GroupDescription: "Environment:"

[Files]
Source: "{#MyBinaryPath}"; DestDir: "{app}"; DestName: "{#MyAppExeName}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Code]
const
  UserEnvKey = 'Environment';
  MachineEnvKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';

function GetEnvRootKey: Integer;
begin
  if IsAdminInstallMode then
    Result := HKEY_LOCAL_MACHINE
  else
    Result := HKEY_CURRENT_USER;
end;

function GetEnvSubKey: String;
begin
  if IsAdminInstallMode then
    Result := MachineEnvKey
  else
    Result := UserEnvKey;
end;

function NormalizePathEntry(const S: String): String;
begin
  Result := Trim(S);
  while (Length(Result) > 1) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
end;

function PathContainsDir(const PathValue, Dir: String): Boolean;
var
  NormalizedTarget, Remaining, Segment: String;
  P: Integer;
begin
  Result := False;
  NormalizedTarget := Lowercase(NormalizePathEntry(Dir));
  Remaining := PathValue;
  while Remaining <> '' do
  begin
    P := Pos(';', Remaining);
    if P > 0 then
    begin
      Segment := Copy(Remaining, 1, P - 1);
      Delete(Remaining, 1, P);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;
    if Lowercase(NormalizePathEntry(Segment)) = NormalizedTarget then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure AddDirToPath(const Dir: String);
var
  OldPath, NewPath: String;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', OldPath) then
    OldPath := '';

  if PathContainsDir(OldPath, Dir) then
    Exit;

  if (OldPath = '') or (OldPath[Length(OldPath)] = ';') then
    NewPath := OldPath + Dir
  else
    NewPath := OldPath + ';' + Dir;

  RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', NewPath);
end;

procedure RemoveDirFromPath(const Dir: String);
var
  OldPath, NewPath, Remaining, Segment, NormalizedTarget: String;
  P: Integer;
begin
  if not RegQueryStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', OldPath) then
    Exit;

  NormalizedTarget := Lowercase(NormalizePathEntry(Dir));
  NewPath := '';
  Remaining := OldPath;
  while Remaining <> '' do
  begin
    P := Pos(';', Remaining);
    if P > 0 then
    begin
      Segment := Copy(Remaining, 1, P - 1);
      Delete(Remaining, 1, P);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;

    if (Trim(Segment) <> '') and (Lowercase(NormalizePathEntry(Segment)) <> NormalizedTarget) then
    begin
      if NewPath <> '' then
        NewPath := NewPath + ';';
      NewPath := NewPath + Segment;
    end;
  end;

  if NewPath <> OldPath then
    RegWriteExpandStringValue(GetEnvRootKey, GetEnvSubKey, 'Path', NewPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddDirToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromPath(ExpandConstant('{app}'));
end;
