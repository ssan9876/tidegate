<# Builds installable packages into dist\. Run on Windows with the .NET 10 SDK.
   .\build.ps1            both platforms, x64
   .\build.ps1 -Arch arm64 #>
param([ValidateSet('x64', 'arm64')][string]$Arch = 'x64')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location $PSScriptRoot
$dist = Join-Path $PSScriptRoot 'dist'

$win = Join-Path $dist "tidegate-windows-$Arch"
$linux = Join-Path $dist "tidegate-linux-$Arch"
foreach ($d in $win, $linux) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }

dotnet publish src/Tidegate.Server -c Release -r "win-$Arch" --self-contained -o "$win/server"
dotnet publish src/Tidegate.Desktop -c Release -r "win-$Arch" --self-contained -o "$win/console"
Copy-Item install/install-windows.ps1, install/uninstall-windows.ps1, LICENSE, PRIVACY.md, THIRD-PARTY.md $win
Compress-Archive "$win/*" "$win.zip" -Force

dotnet publish src/Tidegate.Server -c Release -r "linux-$Arch" --self-contained -o "$linux/server"
Copy-Item install/install-linux.sh, install/uninstall-linux.sh, install/tidegate.service, LICENSE, PRIVACY.md, THIRD-PARTY.md $linux
& "$env:SystemRoot\System32\tar.exe" -czf "$linux.tar.gz" -C $dist "tidegate-linux-$Arch"
Get-ChildItem $dist -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
