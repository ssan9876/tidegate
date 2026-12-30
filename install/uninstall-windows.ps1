#Requires -RunAsAdministrator
<# Removes the service and program files. The data folder is kept. #>
$ErrorActionPreference = 'Stop'
# "Stopped" is reported before the process has ended and released its files.
function Stop-Tidegate {
    $id = (Get-CimInstance Win32_Service -Filter "Name='Tidegate'").ProcessId
    $process = if ($id) { Get-Process -Id $id -ErrorAction SilentlyContinue }
    Stop-Service Tidegate
    if ($process -and -not $process.WaitForExit(30000)) { throw 'Tidegate did not stop within 30 seconds.' }
}

if (Get-Service Tidegate -ErrorAction SilentlyContinue) { Stop-Tidegate; & sc.exe delete Tidegate | Out-Null }
foreach ($path in "$env:ProgramFiles\Tidegate", "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Tidegate.lnk") { if (Test-Path $path) { Remove-Item $path -Recurse -Force } }
if ([System.Diagnostics.EventLog]::SourceExists('Tidegate')) { [System.Diagnostics.EventLog]::DeleteEventSource('Tidegate') }
Write-Host "Removed. Your data is still in $env:ProgramData\Tidegate. Delete that folder to remove it. If you opened a firewall port or pointed computers at this server, undo that too."
