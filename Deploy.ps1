# Builds the solution, runs the offline checks and copies the new plugin DLL into XrmToolBox.
# Usage (PowerShell, from this folder):   .\Deploy.ps1
# Custom XrmToolBox storage:              .\Deploy.ps1 -PluginDir "D:\XrmToolBox\Plugins"
param([string]$PluginDir = (Join-Path $env:APPDATA 'MscrmTools\XrmToolBox\Plugins'))
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (Get-Process XrmToolBox -ErrorAction SilentlyContinue) { throw 'Close XrmToolBox first, then run this script again.' }
if (-not (Test-Path $PluginDir)) { throw "Plugins folder not found: $PluginDir. Pass -PluginDir with your XrmToolBox storage path." }

dotnet build DataverseMigrationStudio.sln -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed. Fix the first error above.' }

dotnet Tests/bin/Release/net8.0/Checks.dll
if ($LASTEXITCODE -ne 0) { throw 'Offline checks failed.' }

$dll = Join-Path $PSScriptRoot 'bin\Release\net48\DataverseMigrationStudio.dll'
$target = Join-Path $PluginDir 'DataverseMigrationStudio.dll'

if (Test-Path $target) {
    $backupDir = Join-Path $PSScriptRoot 'Backup'
    New-Item -ItemType Directory -Force $backupDir | Out-Null
    $backup = Join-Path $backupDir ('DataverseMigrationStudio-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.dll')
    Copy-Item $target $backup
    Write-Host "Previous DLL backed up to $backup"
}

Copy-Item $dll $target -Force
if ((Get-FileHash $dll).Hash -ne (Get-FileHash $target).Hash) { throw 'Copied DLL does not match the build output.' }

$others = Get-ChildItem (Split-Path $PluginDir) -Recurse -Filter 'DataverseMigrationStudio.dll' -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -ne $target }
if ($others) { Write-Warning ("Other copies found, remove them so XrmToolBox loads only one:`n" + ($others.FullName -join "`n")) }

Write-Host "Deployed $target ($((Get-Item $target).LastWriteTime)). Start XrmToolBox and open Dataverse Migration Studio."
