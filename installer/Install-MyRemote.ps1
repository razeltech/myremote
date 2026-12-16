param(
    [string]$SourceDir = "$PSScriptRoot\..\release",
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\MyRemote"
)

$ErrorActionPreference = 'Stop'

$sourceExe = Get-ChildItem -Path $SourceDir -Filter "MyRemote*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $sourceExe) {
    throw "Release binary not found in '$SourceDir'."
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Get-ChildItem -Path $InstallDir -Filter "MyRemote*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item -Path $sourceExe.FullName -Destination (Join-Path $InstallDir $sourceExe.Name) -Force

$startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\MyRemote"
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $startMenuDir "MyRemote.lnk"))
$shortcut.TargetPath = Join-Path $InstallDir $sourceExe.Name
$shortcut.WorkingDirectory = $InstallDir
$shortcut.Description = "MyRemote — Consent-First Windows Remote Desktop"
$shortcut.Save()

Write-Host "MyRemote installed to '$InstallDir' and added to Start Menu."
