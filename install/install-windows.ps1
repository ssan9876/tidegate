#Requires -RunAsAdministrator
<# Installs or upgrades Tidegate as a Windows service, with the desktop console. Data in C:\ProgramData\Tidegate is kept. #>
param([switch]$Yes)
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:ProgramFiles 'Tidegate'
$data = Join-Path $env:ProgramData 'Tidegate'
$account = 'NT SERVICE\Tidegate'
if (-not (Test-Path "$PSScriptRoot\server\tidegate-server.exe")) { throw 'Run this script from the extracted package.' }

Write-Host @"
This will change this computer:
  - copy program files to $app
  - add the Windows service "Tidegate", which starts with Windows, and an event log source
  - create $data, readable only by administrators and the service
  - add a Start menu shortcut
It does not change the firewall or Windows Update settings.
Privacy: Tidegate contacts Microsoft's update service only when you start a sync or turn on daily sync. See PRIVACY.md.
To undo: run uninstall-windows.ps1.
"@
if (-not $Yes -and (Read-Host 'Continue? (y/n)') -ne 'y') { Write-Host 'Nothing was changed.'; return }

# "Stopped" is reported before the process has ended and released its files.
function Stop-Tidegate {
    $id = (Get-CimInstance Win32_Service -Filter "Name='Tidegate'").ProcessId
    $process = if ($id) { Get-Process -Id $id -ErrorAction SilentlyContinue }
    Stop-Service Tidegate
    if ($process -and -not $process.WaitForExit(30000)) { throw 'Tidegate did not stop within 30 seconds.' }
}

$service = Get-Service Tidegate -ErrorAction SilentlyContinue
if ($service) { Stop-Tidegate }
foreach ($part in 'server', 'console') {
    if (Test-Path "$app\$part") { Remove-Item "$app\$part" -Recurse -Force }
    New-Item -ItemType Directory -Force "$app\$part" | Out-Null
    Copy-Item "$PSScriptRoot\$part\*" "$app\$part" -Recurse -Force
}

if (-not $service) {
    # A virtual account: no password, and no rights beyond its own data folder.
    & sc.exe create Tidegate binPath= "`"$app\server\tidegate-server.exe`"" start= auto obj= $account DisplayName= 'Tidegate update server' | Out-Null
    if ($LASTEXITCODE) { throw "The service could not be created (error $LASTEXITCODE)." }
    & sc.exe failure Tidegate reset= 86400 actions= restart/5000/restart/30000 | Out-Null
}

# The service account may write to the event log, but not register a name for itself there.
if (-not [System.Diagnostics.EventLog]::SourceExists('Tidegate')) { [System.Diagnostics.EventLog]::CreateEventSource('Tidegate', 'Application') }

# Only administrators, the system and the service may read the data folder.
New-Item -ItemType Directory -Force $data | Out-Null
$acl = New-Object System.Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
$acl.SetOwner((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'))
foreach ($who in (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'), (New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'), (New-Object System.Security.Principal.NTAccount $account)) {
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule $who, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
Set-Acl $data $acl
Start-Service Tidegate

Copy-Item "$PSScriptRoot\uninstall-windows.ps1", "$PSScriptRoot\LICENSE", "$PSScriptRoot\PRIVACY.md", "$PSScriptRoot\THIRD-PARTY.md" $app
$link = (New-Object -ComObject WScript.Shell).CreateShortcut("$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Tidegate.lnk")
$link.TargetPath = "$app\console\Tidegate.exe"
$link.Save()

for ($i = 0; $i -lt 20 -and -not (Test-Path "$data\tidegate.db"); $i++) { Start-Sleep -Milliseconds 500 }
Write-Host 'Tidegate is installed. Open "Tidegate" from the Start menu.'
if (Test-Path "$data\initial-password.txt") { Write-Host "The first password is in $data\initial-password.txt. The file is deleted when you change the password." }
