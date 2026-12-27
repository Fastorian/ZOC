#define MyAppName "ZOC"
#define MyAppVersion "2.0.0"
#define MyAppPublisher "ZOC"
#define MyAppExeName "ZOC.exe"
#ifdef TestInstall
  ; Отдельный AppId и группа ярлыков, чтобы тестовая сборка не затрагивала реальную установку ZOC.
  #define MyAppId "{{B8E5D2E3-4F60-4B7C-9D0E-1F2A3B4C5D6E}"
  #define MyAppGroup "ZOC Installer Test"
#else
  #define MyAppId "{{A7B4C1D2-3E5F-4A6B-8C9D-0E1F2A3B4C5D}"
  #define MyAppGroup "ZOC"
#endif
#define SourcePath "..\dist\ZOC"

#ifndef OutputBase
  #define OutputBase "ZOC-Setup"
#endif

#ifndef SetupOutputDir
  #define SetupOutputDir "..\publish"
#endif

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppComments=Zapret, WARP и Telegram-прокси в одном приложении
AppReadmeFile={app}\README.md
DefaultGroupName={#MyAppGroup}
DisableDirPage=no
DisableProgramGroupPage=yes
DisableWelcomePage=no
DisableStartupPrompt=yes
AllowNoIcons=yes
AppendDefaultDirName=yes
UsePreviousAppDir=yes
OutputDir={#SetupOutputDir}
#ifdef TestInstall
PrivilegesRequired=lowest
DefaultDirName={tmp}\ZOC
OutputBaseFilename=ZOC-Setup-Test
#else
PrivilegesRequired=admin
DefaultDirName={autopf}\{#MyAppName}
OutputBaseFilename={#OutputBase}
#endif
SetupIconFile=assets\zoc.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic
WizardImageFile=assets\wizard-large-100.bmp,assets\wizard-large-150.bmp,assets\wizard-large-200.bmp
WizardSmallImageFile=assets\wizard-small-100.bmp,assets\wizard-small-150.bmp,assets\wizard-small-200.bmp
WizardImageBackColor=#F2EEE5
WizardImageStretch=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes
RestartApplications=no
; AppMutex не задаём: установщик сам закрывает запущенный ZOC.exe до установки
; (см. KillRunningZoc в секции [Code]), иначе Inno аварийно завершается ещё до
; попытки закрыть приложение.
SetupLogging=yes
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=Установщик ZOC
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
Source: "{#SourcePath}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\Zoc.App\Assets\Fonts\GoogleSans-400.ttf"; DestDir: "{tmp}"; Flags: dontcopy
Source: "..\src\Zoc.App\Assets\Fonts\GoogleSans-500.ttf"; DestDir: "{tmp}"; Flags: dontcopy
Source: "..\src\Zoc.App\Assets\Fonts\GoogleSans-700.ttf"; DestDir: "{tmp}"; Flags: dontcopy

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить {#MyAppName}"; Flags: nowait postinstall skipifsilent

#ifndef TestInstall
[UninstallRun]
Filename: "{cmd}"; Parameters: "/C taskkill /F /IM {#MyAppExeName} >nul 2>&1 & sc stop ZocTelegramProxy >nul 2>&1 & ping -n 3 127.0.0.1 >nul & sc delete ZocTelegramProxy >nul 2>&1 & taskkill /F /IM TgWsProxyConsole.exe >nul 2>&1"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveZocProcesses"
#endif

[Code]
const
  FR_PRIVATE = $10;

function AddFontResourceEx(lpszFilename: String; fl: DWORD; pdv: DWORD): Integer;
  external 'AddFontResourceExW@gdi32.dll stdcall';

procedure LoadGoogleSansFile(const FileName: String);
var
  Loaded: Integer;
begin
  ExtractTemporaryFile(FileName);
  Loaded := AddFontResourceEx(ExpandConstant('{tmp}\' + FileName), FR_PRIVATE, 0);
  if Loaded = 0 then
    Log('ZOC: failed to load font ' + FileName);
end;

procedure ApplyGoogleSans(Control: TControl);
var
  I: Integer;
begin
  if Control = nil then
    Exit;

  if Control is TNewStaticText then
    TNewStaticText(Control).Font.Name := 'Google Sans'
  else if Control is TButton then
    TButton(Control).Font.Name := 'Google Sans'
  else if Control is TCheckBox then
    TCheckBox(Control).Font.Name := 'Google Sans'
  else if Control is TRadioButton then
    TRadioButton(Control).Font.Name := 'Google Sans'
  else if Control is TNewEdit then
    TNewEdit(Control).Font.Name := 'Google Sans'
  else if Control is TPasswordEdit then
    TPasswordEdit(Control).Font.Name := 'Google Sans'
  else if Control is TMemo then
    TMemo(Control).Font.Name := 'Google Sans'
  else if Control is TComboBox then
    TComboBox(Control).Font.Name := 'Google Sans'
  else if Control is TNewCheckListBox then
    TNewCheckListBox(Control).Font.Name := 'Google Sans'
  else if Control is TLinkLabel then
    TLinkLabel(Control).Font.Name := 'Google Sans'
  else if Control is TPanel then
    TPanel(Control).Font.Name := 'Google Sans';

  if Control is TWinControl then
  begin
    for I := 0 to TWinControl(Control).ControlCount - 1 do
      ApplyGoogleSans(TWinControl(Control).Controls[I]);
  end;
end;

function HasDotNet10In(const Root: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(Root + '\10.*', FindRec) then
  begin
    repeat
      if (FindRec.Attributes and $10) <> 0 then
      begin
        Result := True;
        Break;
      end;
    until not FindNext(FindRec);
    FindClose(FindRec);
  end;
end;

function IsDotNet10DesktopInstalled(): Boolean;
begin
  Result :=
    HasDotNet10In(ExpandConstant('{commonpf}\dotnet\shared\Microsoft.WindowsDesktop.App')) or
    HasDotNet10In(ExpandConstant('{localappdata}\Microsoft\dotnet\shared\Microsoft.WindowsDesktop.App')) or
    HasDotNet10In(ExpandConstant('{userprofile}\.dotnet\shared\Microsoft.WindowsDesktop.App'));
end;

function InstallDotNet10(): Boolean;
var
  ScriptPath: String;
  Script: String;
  Code: Integer;
begin
  ScriptPath := ExpandConstant('{tmp}\install-dotnet10.ps1');
  Script :=
    '$ErrorActionPreference = ''Stop''' + #13#10 +
    '$url = ''https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe''' + #13#10 +
    '$out = Join-Path $env:TEMP ''windowsdesktop-runtime-10-win-x64.exe''' + #13#10 +
    'Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $out' + #13#10 +
    '$p = Start-Process -FilePath $out -ArgumentList ''/install'',''/quiet'',''/norestart'' -Wait -PassThru' + #13#10 +
    'exit $p.ExitCode' + #13#10;
  if not SaveStringToFile(ScriptPath, Script, False) then
  begin
    Result := False;
    Exit;
  end;

  Result := Exec(
    'powershell.exe',
    '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code)
    and ((Code = 0) or (Code = 3010));
end;

function KillRunningZoc(): Boolean;
var
  Attempt: Integer;
  Code: Integer;
  WaitIndex: Integer;
  TaskkillPath: String;
begin
  Result := True;
  if not CheckForMutexes('Local\ZOC.CSharp.SingleInstance') then
  begin
    Log('ZOC: запущенный экземпляр не обнаружен.');
    Exit;
  end;

  Log('ZOC: обнаружен запущенный экземпляр — закрываем ZOC.exe автоматически.');
  TaskkillPath := ExpandConstant('{sys}\taskkill.exe');
  if not FileExists(TaskkillPath) then
    TaskkillPath := 'taskkill.exe';

  // Без /T: нельзя случайно задеть процесс автообновления (PowerShell),
  // который запустил установщик и ждёт его завершения.
  for Attempt := 1 to 4 do
  begin
    Exec(TaskkillPath, '/F /IM ZOC.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Log(Format('ZOC: taskkill попытка %d, код %d', [Attempt, Code]));
    for WaitIndex := 1 to 20 do
    begin
      Sleep(150);
      if not CheckForMutexes('Local\ZOC.CSharp.SingleInstance') then
      begin
        Log('ZOC: запущенный экземпляр закрыт автоматически.');
        Exit;
      end;
    end;
  end;

  Log('ZOC: не удалось автоматически закрыть запущенный экземпляр.');
  Result := False;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  // Закрываем работающий ZOC до установки: и в тихом режиме, и при обычном
  // запуске. Проверка выполняется после подтверждения UAC (inner уже с правами
  // администратора), поэтому taskkill может закрыть и elevated-процесс ZOC.exe.
  if not KillRunningZoc() then
  begin
    MsgBox(
      'Не удалось автоматически закрыть запущенный ZOC.' + #13#10 +
      'Закройте его вручную и запустите установку ещё раз.',
      mbError, MB_OK);
    Result := False;
    Exit;
  end;
#ifdef SelfContained
  // Self-contained сборка несёт .NET с собой: проверка рантайма не нужна.
  Exit;
#endif
  if IsDotNet10DesktopInstalled() then
    Exit;

  if MsgBox(
    'Для работы ZOC нужен .NET 10 Desktop Runtime.' + #13#10 + #13#10 +
    'Скачать и установить его сейчас? Потребуется интернет (~60 МБ).',
    mbConfirmation, MB_YESNO) <> IDYES then
  begin
    MsgBox('Без .NET 10 Desktop Runtime ZOC не запустится.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if not InstallDotNet10() then
  begin
    MsgBox(
      'Не удалось установить .NET 10 Desktop Runtime.' + #13#10 +
      'Скачайте вручную: https://dotnet.microsoft.com/download/dotnet/10.0',
      mbError, MB_OK);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  NeedsRestart := False;
  // Повторная проверка перед копированием файлов: пользователь мог запустить
  // ZOC заново, пока открыт мастер (актуально для тестового/интерактивного режима).
  if KillRunningZoc() then
    Result := ''
  else
    Result := 'Не удалось автоматически закрыть запущенный ZOC. ' +
      'Закройте его вручную и повторите установку.';
end;

procedure InitializeWizard();
begin
  LoadGoogleSansFile('GoogleSans-400.ttf');
  LoadGoogleSansFile('GoogleSans-500.ttf');
  LoadGoogleSansFile('GoogleSans-700.ttf');
  WizardForm.Font.Name := 'Google Sans';
  ApplyGoogleSans(WizardForm);
  Log('ZOC: wizard font is ' + WizardForm.PageNameLabel.Font.Name);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Dir: string;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    Dir := WizardForm.DirEdit.Text;
    if Dir <> '' then
    begin
      Dir := RemoveBackslashUnlessRoot(Dir);
      if CompareText(ExtractFileName(Dir), '{#MyAppName}') <> 0 then
      begin
        WizardForm.DirEdit.Text := AddBackslash(Dir) + '{#MyAppName}';
      end;
    end;
  end;
end;

function InitializeUninstall(): Boolean;
var
  Answer: Integer;
begin
  Result := True;
  if CheckForMutexes('Local\ZOC.CSharp.SingleInstance') then
  begin
    Answer := MsgBox(
      'ZOC сейчас запущен. Удаление закроет его.' + #13#10 +
      'Продолжить удаление?',
      mbConfirmation,
      MB_YESNO);
    if Answer = IDNO then
    begin
      Result := False;
    end;
  end;
end;
