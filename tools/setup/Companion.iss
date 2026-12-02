; Machine-wide application install. Per-user audio/settings remain owned by the app.
#ifndef PublishDir
  #error PublishDir must point to a verified InstalledWinX64 publish directory.
#endif
#ifndef PayloadFiles
  #error Build-Setup.ps1 must generate the explicit payload file list.
#endif
#ifndef PayloadChecks
  #error Build-Setup.ps1 must generate the destination checks.
#endif
#ifndef AppVersion
  #error AppVersion is required.
#endif
#ifndef OutputDir
  #define OutputDir "..\..\artifacts\setup"
#endif

[Setup]
AppId={{B86291CF-DB21-4A36-B093-889D2E4761C5}
AppName=Random & Everywhere Companion
AppVersion={#AppVersion}
AppPublisher=Cicers and Andrea Daviero / davierosoft
AppCopyright=Copyright (c) 2026 Cicers and Andrea Daviero.
AppPublisherURL=https://github.com/KeKKERUUU/RandomEverywhereCompanion
AppUpdatesURL=https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases/latest
DefaultDirName={autopf}\Random & Everywhere Companion
DefaultGroupName=Random & Everywhere Companion
DisableDirPage=no
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=RandomEverywhereCompanionSetup
SetupIconFile=..\..\src\RandomEverywhereInstaller.App\Assets\App\app.ico
UninstallDisplayIcon={app}\RandomAndEverywhereCompanion.exe
Compression=lzma2
SolidCompression=yes
LicenseFile={#PublishDir}\LICENSE.txt
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=RandomAndEverywhereCompanion.exe
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
#include PayloadFiles
Source: "..\..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{commonprograms}\Random & Everywhere Companion"; Filename: "{app}\RandomAndEverywhereCompanion.exe"; WorkingDir: "{app}"
Name: "{commondesktop}\Random & Everywhere Companion"; Filename: "{app}\RandomAndEverywhereCompanion.exe"; Tasks: desktopicon; WorkingDir: "{app}"

; No UninstallDelete or wildcard files. User data are removed only by the uninstall question below, never silently.
; The only program started is the Companion itself: at the end of setup, handed to the normal user's Explorer so it is not elevated (a ticked option on the last page),
; and at uninstall with --remove-autostart to take its entry out of EXE.xml.
[Run]
Filename: "{win}\explorer.exe"; Parameters: """{app}\RandomAndEverywhereCompanion.exe"""; Description: "{cm:LaunchProgram,Random & Everywhere Companion}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallRun]
Filename: "{app}\RandomAndEverywhereCompanion.exe"; Parameters: "--remove-autostart"; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "RemoveSimulatorAutostart"; Check: CanRemoveUserState
[CustomMessages]
english.UninstallUserRetained=User data and simulator startup entries are being kept because the desktop user's identity could not be verified. Only the program will be removed.
english.UninstallDataRetained=Some data was kept because its path was linked, inaccessible or could not be removed. See the uninstall log. Do not delete recovery files until recovery is complete.
italian.UninstallUserRetained=I dati utente e le voci di avvio del simulatore vengono conservati perché non è stato possibile verificare l'identità dell'utente del desktop. Verrà rimosso solo il programma.
italian.UninstallDataRetained=Alcuni dati sono stati conservati perché il percorso era collegato, inaccessibile o non eliminabile. Consulta il registro di disinstallazione. Non eliminare i file di recupero prima di aver completato il recupero.
german.UninstallUserRetained=Benutzerdaten und Autostart-Einträge des Simulators bleiben erhalten, da die Identität des Desktopbenutzers nicht bestätigt werden konnte. Nur das Programm wird entfernt.
german.UninstallDataRetained=Einige Daten bleiben erhalten, weil ihr Pfad verknüpft, unzugänglich oder nicht löschbar war. Siehe Deinstallationsprotokoll. Wiederherstellungsdateien erst nach abgeschlossener Wiederherstellung löschen.
french.UninstallUserRetained=Les données utilisateur et les entrées de démarrage du simulateur sont conservées, car l'identité de l'utilisateur du bureau n'a pas pu être vérifiée. Seul le programme sera supprimé.
french.UninstallDataRetained=Certaines données sont conservées car leur chemin était lié, inaccessible ou impossible à supprimer. Consultez le journal de désinstallation. Ne supprimez pas les fichiers de récupération avant la fin de celle-ci.
spanish.UninstallUserRetained=Se conservan los datos del usuario y las entradas de inicio del simulador porque no se ha podido verificar la identidad del usuario del escritorio. Solo se eliminará el programa.
spanish.UninstallDataRetained=Se han conservado algunos datos porque su ruta era un enlace, no era accesible o no se podía eliminar. Consulta el registro de desinstalación. No borres los archivos de recuperación hasta completarla.
english.UninstallData=Do you also want to remove your data (settings, downloaded voices, recordings and logs)?%n%nThey are in:%n%1%n%nChoose Yes to remove everything, No to remove only the program. An audio folder you chose elsewhere and the packages in Community are never touched.
italian.UninstallData=Vuoi rimuovere anche i tuoi dati (impostazioni, voci scaricate, registrazioni e registri)?%n%nSi trovano in:%n%1%n%nScegli Sì per rimuovere tutto, No per togliere solo il programma. Una cartella audio scelta altrove e i pacchetti in Community non vengono mai toccati.
german.UninstallData=Möchtest du auch deine Daten entfernen (Einstellungen, geladene Stimmen, Aufnahmen und Protokolle)?%n%nSie liegen in:%n%1%n%nWähle Ja, um alles zu entfernen, Nein, um nur das Programm zu entfernen. Ein anderswo gewählter Audioordner und die Pakete in Community werden nie angetastet.
french.UninstallData=Voulez-vous aussi supprimer vos données (réglages, voix téléchargées, enregistrements et journaux) ?%n%nElles se trouvent dans :%n%1%n%nChoisissez Oui pour tout supprimer, Non pour ne retirer que le programme. Un dossier audio choisi ailleurs et les paquets de Community ne sont jamais touchés.
spanish.UninstallData=¿Quieres eliminar también tus datos (ajustes, voces descargadas, grabaciones y registros)?%n%nEstán en:%n%1%n%nElige Sí para eliminar todo, No para quitar solo el programa. Una carpeta de audio elegida en otro sitio y los paquetes de Community nunca se tocan.

[Code]
var
  VerifiedUninstallUser: Boolean;

function CanRemoveUserState: Boolean;
begin
  Result := VerifiedUninstallUser;
end;

function InitializeUninstall: Boolean;
var
  Code: Integer;
begin
  VerifiedUninstallUser := False;
  Code := -1;
  if FileExists(ExpandConstant('{app}\RandomAndEverywhereCompanion.exe')) then
    if Exec(ExpandConstant('{app}\RandomAndEverywhereCompanion.exe'), '--verify-user-context', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      VerifiedUninstallUser := Code = 0;
  if not VerifiedUninstallUser then
  begin
    Log('Interactive user verification failed; keeping all per-user data and simulator startup entries.');
    if not UninstallSilent then
      MsgBox(CustomMessage('UninstallUserRetained'), mbInformation, MB_OK);
  end;
  Result := True;
end;

function InitializeSetup: Boolean;
begin
  Result := IsDotNetInstalled(net48, 0);
  if not Result then
    SuppressibleMsgBox(FmtMessage(SetupMessage(msgWinVersionTooLowError), ['.NET Framework', '4.8']), mbCriticalError, MB_OK, IDOK);
end;

function OpenPath(Name: string; Access, Sharing: LongWord; Security: LongWord;
  Creation, Flags: LongWord; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function FinalPath(Handle: THandle; Buffer: string; Capacity, Flags: LongWord): LongWord;
  external 'GetFinalPathNameByHandleW@kernel32.dll stdcall';
function ClosePath(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

// Resolve the nearest existing ancestor so junctions cannot redirect writes into Windows.
function ResolveDestination(Path: string; var Resolved: string): Boolean;
var
  Parent, Suffix, Buffer: string;
  Handle: THandle;
  Count: LongWord;
begin
  Result := False;
  Path := ExpandFileName(Path);
  Suffix := '';
  while not DirExists(Path) and not FileExists(Path) do
  begin
    Parent := ExtractFileDir(Path);
    if (Parent = '') or (CompareText(Parent, Path) = 0) then Exit;
    Suffix := '\' + ExtractFileName(Path) + Suffix;
    Path := Parent;
  end;
  Handle := OpenPath(Path, 0, 7, 0, 3, $02000000, 0);
  if Handle = THandle(-1) then Exit;
  try
    Buffer := StringOfChar(#0, 32768);
    Count := FinalPath(Handle, Buffer, 32768, 0);
    if (Count = 0) or (Count >= 32768) then Exit;
    Resolved := Copy(Buffer, 1, Count) + Suffix;
    Result := True;
  finally
    ClosePath(Handle);
  end;
end;

function DestinationError(Path: string): string;
var
  Destination, WindowsDirectory: string;
begin
  Result := '';
  if not ResolveDestination(Path, Destination) or
     not ResolveDestination(ExpandConstant('{win}'), WindowsDirectory) then
  begin
    Result := 'Unable to verify the destination. Check the path and access permissions: ' + Path;
    Exit;
  end;
  if Pos(Lowercase(AddBackslash(WindowsDirectory)), Lowercase(AddBackslash(Destination))) = 1 then
    Result := 'The Windows folder and its subfolders are protected. Choose another destination.';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := DestinationError(ExpandConstant('{app}'));
  if Result <> '' then Exit;
  // Check each actual file too: existing child links must not bypass Windows protection.
  #include PayloadChecks
  Result := DestinationError(ExpandConstant('{app}\README.md'));
  if Result <> '' then Exit;
  Result := DestinationError(ExpandConstant('{app}\THIRD-PARTY-NOTICES.md'));
end;

// Uninstall asks whether the user data go too; a silent uninstall always keeps them. Only the two exact folders under the
// user's LocalAppData are removed, and only when they are real folders (a link is never followed).
function SafeUserDataTree(Folder: string; Depth: Integer): Boolean;
var
  Entry: TFindRec;
begin
  Result := False;
  if Depth > 64 then Exit;
  if not FindFirst(AddBackslash(Folder) + '*', Entry) then Exit;
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then
      begin
        if (Entry.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then Exit;
        if (Entry.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          if not SafeUserDataTree(AddBackslash(Folder) + Entry.Name, Depth + 1) then Exit;
      end;
    until not FindNext(Entry);
    Result := True;
  finally
    FindClose(Entry);
  end;
end;

function RemoveUserFolder(Base, Name: string): Boolean;
var
  Folder, ResolvedBase, ResolvedFolder: string;
begin
  Result := False;
  Folder := AddBackslash(Base) + Name;
  if not DirExists(Folder) then begin Result := True; Exit; end;
  if not ResolveDestination(Base, ResolvedBase) or not ResolveDestination(Folder, ResolvedFolder) then Exit;
  if CompareText(AddBackslash(ResolvedBase) + Name, ResolvedFolder) <> 0 then Exit;
  if not SafeUserDataTree(Folder, 0) then begin Log('Keeping unsafe/inaccessible user data tree: ' + Folder); Exit; end;
  Result := DelTree(Folder, True, True, True);
  if not Result then Log('User data could not be completely removed: ' + Folder);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Base, Data: string;
  Removed: Boolean;
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then Exit;
  if not VerifiedUninstallUser then Exit;
  Base := ExpandConstant('{localappdata}');
  Data := AddBackslash(Base) + 'RandomAndEverywhereCompanion';
  if not DirExists(Data) and not DirExists(AddBackslash(Base) + 'RandomAndEverywhereInstaller') then Exit;
  if MsgBox(FmtMessage(CustomMessage('UninstallData'), [Data]), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
  Removed := RemoveUserFolder(Base, 'RandomAndEverywhereCompanion');
  if not RemoveUserFolder(Base, 'RandomAndEverywhereInstaller') then Removed := False;
  if not Removed then MsgBox(CustomMessage('UninstallDataRetained'), mbInformation, MB_OK);
end;
