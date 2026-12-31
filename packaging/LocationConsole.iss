; build.ps1 から呼ぶ。AppVersion と Stage は引数で受け取る。
[Setup]
AppId={{81963309-6831-4918-ADD6-92EADB4FF3CA}
AppName=Location Console
AppVersion={#AppVersion}
AppPublisher=fluxrozin
AppPublisherURL=https://github.com/fluxrozin/location-console
DefaultDirName={autopf}\Location Console
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
; 強制終了すると位置の解除を妨げるので、利用者に閉じてもらう。
AppMutex=Local\LocationConsole
CloseApplications=no
OutputBaseFilename=LocationConsole-Setup-{#AppVersion}
SetupIconFile=..\src\LocationConsole\Assets\app.ico
UninstallDisplayIcon={app}\app\LocationConsole.exe
VersionInfoVersion={#AppVersion}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads=4
WizardStyle=modern

[Languages]
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[LangOptions]
; 既定の Segoe UI には日本語の字がなく、フォントを補う設定がない環境では「□」になる。
ja.DialogFontName=Yu Gothic UI
ja.WelcomeFontName=Yu Gothic UI

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[InstallDelete]
; 前の版だけにあったファイルを残さない。
Type: filesandordirs; Name: "{app}\app"
Type: filesandordirs; Name: "{app}\licenses"

[Files]
Source: "{#Stage}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Location Console"; Filename: "{app}\app\LocationConsole.exe"
Name: "{autodesktop}\Location Console"; Filename: "{app}\app\LocationConsole.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\app\LocationConsole.exe"; Description: "{cm:LaunchProgram,Location Console}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\app"

[Code]
const
  Packages = 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages';

{ iTunes はサービスを登録する。Store 版の「Apple デバイス」と iTunes は登録しないので、パッケージで判定する。 }
function HasAppleDriver: Boolean;
var
  Names: TArrayOfString;
  I: Integer;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service');
  if Result or not RegGetSubkeyNames(HKCU, Packages, Names) then
    Exit;
  for I := 0 to GetArrayLength(Names) - 1 do
    if (Pos('AppleInc.AppleDevices_', Names[I]) = 1) or (Pos('AppleInc.iTunes_', Names[I]) = 1) then
      Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not HasAppleDriver then
    SuppressibleMsgBox('iPhone との通信に必要な Apple のソフトが見つかりません。' + #13#10#13#10 +
      'Microsoft Store から「Apple デバイス」を入れて、一度起動してください。Location Console のインストールはこのまま続きます。',
      mbInformation, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  Data := ExpandConstant('{localappdata}\LocationConsole');
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent or not DirExists(Data) then
    Exit;
  if MsgBox('履歴、お気に入り、地図のキャッシュ、位置を解除していない iPhone の記録も削除しますか？' + #13#10#13#10 +
    '元に戻せません。あとで入れ直す場合や、iPhone の位置をまだ解除していない場合は「いいえ」を選んでください。',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    DelTree(Data, True, True, True);
end;
