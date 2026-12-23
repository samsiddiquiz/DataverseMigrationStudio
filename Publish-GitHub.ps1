# Creates the public GitHub repository samsiddiquiz/DataverseMigrationStudio and pushes this folder to it.
# Needs Git and the GitHub CLI (winget install GitHub.cli), signed in once with:  gh auth login
# Usage (PowerShell, from this folder):   .\Publish-GitHub.ps1
# Windows PowerShell treats any error text from gh or git as a failure under 'Stop', so exit codes are checked instead.
$ErrorActionPreference = 'Continue'
Set-Location $PSScriptRoot
$repo = 'samsiddiquiz/DataverseMigrationStudio'

if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw 'Install Git first: winget install Git.Git' }
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'Install the GitHub CLI first: winget install GitHub.cli, then run: gh auth login' }
gh auth status | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Sign in first: gh auth login' }

if (-not (Test-Path .git)) { git init -b main | Out-Null }
git add -A
git diff --cached --quiet
if ($LASTEXITCODE -ne 0) { git commit -m "Dataverse Migration Studio 1.2026.12.3" | Out-Null }

$null = cmd /c "gh repo view $repo >nul 2>nul"
if ($LASTEXITCODE -eq 0) {
    if (-not (git remote | Select-String -Quiet '^origin$')) { git remote add origin "https://github.com/$repo.git" }
    git push -u origin main
} else {
    gh repo create $repo --public --source . --remote origin --push --description "XrmToolBox tool: import linked Excel and CSV files into Dataverse without duplicates"
}
if ($LASTEXITCODE -ne 0) { throw 'Push failed.' }
gh repo edit $repo --add-topic xrmtoolbox --add-topic dataverse --add-topic dynamics365 --add-topic data-migration | Out-Null
Write-Host "Done: https://github.com/$repo"
Write-Host "Check that the icon opens: https://raw.githubusercontent.com/$repo/main/Assets/icon-128.png"
