; =============================================================================
; NCC Backup Orchestrator - Inno Setup Script
; Enterprise Deployment Configuration v1.0.0
; =============================================================================

[Setup]
AppName=NCC Backup Orchestrator
AppVersion=1.0.0
AppPublisher=NCC IT Services
AppPublisherURL=https://ncc.local
DefaultDirName=C:\NCC_Backup
DefaultGroupName=NCC Backup Orchestrator
PrivilegesRequired=admin
OutputDir=.\InnoSetup
OutputBaseFilename=NCC_Backup_Setup
Compression=lzma2/ultra64
SolidCompression=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupLogging=yes
UninstallLogMode=overwrite
CloseApplications=yes
RestartApplications=no
MinVersion=10.0.17763

[Files]
; Published standalone application (self-contained .NET 8)
Source: "bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; Rclone binary — optional, skip if not present in project directory
Source: "rclone.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Dirs]
; Pre-create operational directories with restricted NTFS permissions
Name: "{app}\Logs"
Name: "{app}\Cache"

[Run]
; ---- 1. UNBLOCK BINARIES (Mark of the Web removal for headless Task Scheduler execution) ----
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Get-ChildItem -Path '{app}' -Recurse -Include '*.exe','*.dll' | Unblock-File"""; Flags: runhidden; StatusMsg: "Unblocking application binaries..."

; ---- 2. NTFS ACL LOCKDOWN (Least-privilege: SYSTEM + Administrators only) ----
Filename: "icacls.exe"; Parameters: """{app}"" /inheritance:r /grant:r ""NT AUTHORITY\SYSTEM"":(OI)(CI)F /grant:r ""BUILTIN\Administrators"":(OI)(CI)F"; Flags: runhidden; StatusMsg: "Configuring NTFS ACLs..."

; ---- 3. WINDOWS DEFENDER EXCLUSIONS (Prevent VSS IOPS interference) ----
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Add-MpPreference -ExclusionPath '{app}'; Add-MpPreference -ExclusionProcess '{app}\NCC_Backup_Orchestrator.exe'"""; Flags: runhidden; StatusMsg: "Adding Windows Defender exclusions..."

; ---- 4. LAUNCH APPLICATION POST-INSTALL (optional) ----
Filename: "{app}\NCC_Backup_Orchestrator.exe"; Description: "Launch NCC Backup Orchestrator"; Flags: nowait postinstall skipifsilent shellexec

[Icons]
; Start Menu shortcut
Name: "{group}\NCC Backup Orchestrator"; Filename: "{app}\NCC_Backup_Orchestrator.exe"; WorkingDir: "{app}"
Name: "{group}\Uninstall NCC Backup Orchestrator"; Filename: "{uninstallexe}"

; Desktop shortcut
Name: "{commondesktop}\NCC Backup Orchestrator"; Filename: "{app}\NCC_Backup_Orchestrator.exe"; WorkingDir: "{app}"

[UninstallRun]
; ---- 1. REMOVE ALL REGISTERED SCHEDULED TASKS ----
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""NCC_Backup_Daily"" /F"; Flags: runhidden
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""NCC_Backup_Boot"" /F"; Flags: runhidden

; ---- 2. REMOVE WINDOWS DEFENDER EXCLUSIONS ----
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Remove-MpPreference -ExclusionPath '{app}'; Remove-MpPreference -ExclusionProcess '{app}\NCC_Backup_Orchestrator.exe'"""; Flags: runhidden

; ---- 3. TERMINATE ANY RUNNING INSTANCES ----
Filename: "taskkill.exe"; Parameters: "/F /IM NCC_Backup_Orchestrator.exe"; Flags: runhidden

[UninstallDelete]
; Scorched Earth: Recursively wipe the {app} directory removing logs, settings, cache, and all artifacts
Type: filesandordirs; Name: "{app}"
