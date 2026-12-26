; Rewind's installer. release.ps1 builds it after publishing; by hand, from the windows folder:
;   ISCC.exe /DAppVersion=1.3.0 /DArch=x64 /DBinDir=dist\win-x64 installer\Rewind.iss

#ifndef AppVersion
  #error Pass the version, e.g. /DAppVersion=1.3.0
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef BinDir
  #define BinDir "..\dist\win-" + Arch
#endif

[Setup]
AppId={{5C82EE1B-8C86-4157-966F-0F973D4C317F}
AppName=Rewind
AppVersion={#AppVersion}
AppVerName=Rewind {#AppVersion}
AppPublisher=Rewind
AppPublisherURL=https://github.com/browneie/Rewind
AppSupportURL=https://github.com/browneie/Rewind/issues
AppUpdatesURL=https://github.com/browneie/Rewind/releases
VersionInfoVersion={#AppVersion}
; Installs for the current user (no admin prompt); /ALLUSERS installs to Program Files instead.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
DefaultDirName={autopf}\Rewind
; One page before installing: the welcome page, with the options on it. /DIR= still picks another folder.
DisableWelcomePage=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=Rewind-{#AppVersion}-Windows-{#Arch}-Setup
SetupIconFile=..\Assets\Rewind.ico
UninstallDisplayIcon={app}\Rewind.exe
UninstallDisplayName=Rewind
WizardStyle=modern dark
WizardBackColor=#121216
WizardImageFile=..\Assets\Setup.png
WizardSmallImageFile=..\..\docs\icon.png
WizardSmallImageBackColor=none
Compression=lzma2/max
SolidCompression=yes
; Rewind is closed by the code below, which lets a recording in progress finish saving.
CloseApplications=no

[Messages]
SetupWindowTitle=%1 Setup
WelcomeLabel1=Install Rewind
FinishedHeadingLabel=You're ready
FinishedLabel=Press Alt+Z in a game to open Rewind.
ClickFinish=Updates are offered when it starts.

[Files]
Source: "{#BinDir}\Rewind.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Rewind"; Filename: "{app}\Rewind.exe"
Name: "{autodesktop}\Rewind"; Filename: "{app}\Rewind.exe"; Check: WantsDesktopShortcut

[Run]
Filename: "{app}\Rewind.exe"; Description: "Open Rewind now"; Flags: nowait postinstall skipifsilent
; Rewind's updater runs Setup silently with /RELAUNCH=1 to get the new version opened afterwards.
Filename: "{app}\Rewind.exe"; Flags: nowait runasoriginaluser; Check: Relaunch

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  StartupBox, DesktopBox: TNewCheckBox;

function Relaunch(): Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function RunningFrom(const Exe: String): Boolean;
var
  Locator, Service, Procs, Path: Variant;
  I: Integer;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Procs := Service.ExecQuery('SELECT ExecutablePath FROM Win32_Process WHERE Name = ''Rewind.exe''');
    for I := 0 to Procs.Count - 1 do
    begin
      Path := Procs.ItemIndex(I).ExecutablePath;
      if not VarIsNull(Path) and (CompareText(Path, Exe) = 0) then
        Result := True;
    end;
  except
  end;
end;

{ Asks the Rewind installed at Exe to quit, like Quit in its tray menu, and waits for it. Copies of Rewind
  elsewhere are left alone. }
function CloseRewind(const Exe: String): Boolean;
var
  Code, I: Integer;
begin
  Result := True;
  if not RunningFrom(Exe) then
    Exit;
  Exec(Exe, '--action quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  for I := 1 to 80 do
  begin
    if not RunningFrom(Exe) then
      Exit;
    Sleep(250);
  end;
  Result := False;
end;

function StartsWithWindows(const Exe: String): Boolean;
var
  Value: String;
begin
  Result := RegQueryStringValue(HKCU, RunKey, 'Rewind', Value) and (Pos(Uppercase(Exe), Uppercase(Value)) > 0);
end;

function WantsDesktopShortcut(): Boolean;
begin
  Result := DesktopBox.Checked;
end;

function AddOption(const Caption: String; Top: Integer; Checked: Boolean): TNewCheckBox;
begin
  Result := TNewCheckBox.Create(WizardForm);
  Result.Parent := WizardForm.WelcomePage;
  Result.Left := WizardForm.WelcomeLabel2.Left;
  Result.Top := Top;
  Result.Width := WizardForm.WelcomeLabel2.Width;
  Result.Height := ScaleY(22);
  Result.Caption := Caption;
  Result.Checked := Checked;
end;

{ The boxes start as things are now, not as they were ticked last time: "start with Windows" can also be changed in
  Rewind, and a silent update has to leave both alone. }
procedure InitializeWizard();
var
  Intro: TNewStaticText;
  Top: Integer;
begin
  Intro := WizardForm.WelcomeLabel2;
  Intro.Caption := 'Save the last moments of any game.';
  if not IsAdminInstallMode then
    Intro.Caption := Intro.Caption + #13#10 + 'Installs just for you, no admin needed.';
  Intro.AdjustHeight;
  Top := Intro.Top + Intro.Height + ScaleY(16);
  StartupBox := AddOption('&Start with Windows', Top,
    StartsWithWindows(AddBackslash(WizardDirValue) + 'Rewind.exe'));
  { Setup for all users can be running as another account, whose startup list isn't the user's. }
  StartupBox.Enabled := not IsAdminInstallMode;
  DesktopBox := AddOption('&Desktop shortcut', Top + ScaleY(26), FileExists(ExpandConstant('{autodesktop}\Rewind.lnk')));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpWelcome then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Exe: String;
begin
  if CurStep <> ssPostInstall then
    Exit;
  Exe := ExpandConstant('{app}\Rewind.exe');
  if StartupBox.Checked then
    RegWriteStringValue(HKCU, RunKey, 'Rewind', '"' + Exe + '"')
  else if StartsWithWindows(Exe) then
    RegDeleteValue(HKCU, RunKey, 'Rewind');
  if not DesktopBox.Checked then
    DeleteFile(ExpandConstant('{autodesktop}\Rewind.lnk'));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not CloseRewind(ExpandConstant('{app}\Rewind.exe')) then
    Result := 'Rewind is still running. Quit it from its icon in the notification area, then run Setup again.';
end;

function InitializeUninstall(): Boolean;
begin
  Result := CloseRewind(ExpandConstant('{app}\Rewind.exe'));
  if not Result then
    SuppressibleMsgBox('Rewind is still running. Quit it from its icon in the notification area, then try again.',
      mbError, MB_OK, IDOK);
end;

{ Settings and clips stay; only the "start with Windows" entry pointing at this copy goes. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and StartsWithWindows(ExpandConstant('{app}\Rewind.exe')) then
    RegDeleteValue(HKCU, RunKey, 'Rewind');
end;
