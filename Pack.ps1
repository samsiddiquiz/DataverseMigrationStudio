# Builds the plugin and the runner, runs the offline checks and creates the NuGet package for the XrmToolBox Tool Library.
# Usage (PowerShell, from this folder):   .\Pack.ps1
# Output: artifacts\SamSiddiqui.Xrm.DataverseMigrationStudio.<version>.nupkg and artifacts\DmsRunner-<version>.zip
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

# The Tool Library requires the package version to equal the plugin assembly version.
$assembly = [regex]::Match((Get-Content Plugin.cs -Raw), 'AssemblyVersion\("([^"]+)"\)').Groups[1].Value
$package = ([xml](Get-Content Studio.nuspec -Raw)).package.metadata.version
if ($assembly -ne $package) { throw "Version mismatch: Plugin.cs has $assembly, Studio.nuspec has $package. Make them equal." }

dotnet build DataverseMigrationStudio.sln -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed. Fix the first error above.' }
dotnet Tests/bin/Release/net8.0/Checks.dll
if ($LASTEXITCODE -ne 0) { throw 'Offline checks failed.' }
dotnet build Runner/Runner.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Runner build failed.' }

New-Item -ItemType Directory -Force artifacts | Out-Null
dotnet pack DataverseMigrationStudio.csproj -c Release --no-build -o artifacts -p:NuspecFile=Studio.nuspec -p:NuspecBasePath=$PSScriptRoot
if ($LASTEXITCODE -ne 0) { throw 'Packing failed.' }

$runner = Join-Path $PSScriptRoot "artifacts\DmsRunner-$package.zip"
if (Test-Path $runner) { Remove-Item $runner }
Compress-Archive -Path 'Runner\bin\Release\net48\*' -DestinationPath $runner

# Check the package layout the Tool Library validates: the DLL must be under a Plugins folder.
$nupkg = Join-Path $PSScriptRoot "artifacts\SamSiddiqui.Xrm.DataverseMigrationStudio.$package.nupkg"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
try {
    $entries = $zip.Entries | ForEach-Object FullName
    if ($entries -notcontains 'lib/net48/Plugins/DataverseMigrationStudio.dll') { throw "The package has no lib/net48/Plugins/DataverseMigrationStudio.dll:`n$($entries -join "`n")" }
} finally { $zip.Dispose() }

Write-Host ""
Write-Host "Package: $nupkg"
Write-Host "Runner:  $runner"
Write-Host ""
Write-Host "To publish, create an API key on nuget.org (scope: Push, glob: SamSiddiqui.*) and run:"
Write-Host "  dotnet nuget push `"$nupkg`" --api-key <your key> --source https://api.nuget.org/v3/index.json"
