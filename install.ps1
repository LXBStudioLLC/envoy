# Envoy Windows Installer
# Self-contained installer using PowerShell

param(
    [string]$InstallPath = "$env:LOCALAPPDATA\Envoy",
    [switch]$CreateDesktopShortcut = $true,
    [switch]$CreateStartMenuShortcut = $true,
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"

# Single-source the version from Directory.Build.props (like publish/build-release).
if (-not $Version) {
    $propsPath = Join-Path $PSScriptRoot "Directory.Build.props"
    if (Test-Path $propsPath) { $Version = ([xml](Get-Content $propsPath -Raw)).Project.PropertyGroup.Version }
    if (-not $Version) { $Version = "1.0.0" }
}

Write-Host "Envoy Installer v$Version" -ForegroundColor Cyan
Write-Host ""

# Check if running as admin
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) {
    Write-Host "Running with administrator privileges." -ForegroundColor Yellow
}

# Determine source path
$ScriptPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$SourcePath = Join-Path $ScriptPath "publish"

if (-not (Test-Path $SourcePath)) {
    $ZipPath = Join-Path $ScriptPath "Envoy-v$Version-win-x64.zip"
    if (Test-Path $ZipPath) {
        Write-Host "Extracting ZIP package..." -ForegroundColor Yellow
        $TempExtract = Join-Path $env:TEMP "EnvoyExtract_$([Guid]::NewGuid().ToString())"
        Expand-Archive -Path $ZipPath -DestinationPath $TempExtract -Force
        $SourcePath = Join-Path $TempExtract "publish"
        if (-not (Test-Path $SourcePath)) {
            $SourcePath = $TempExtract
        }
    } else {
        Write-Error "Cannot find publish folder or ZIP package."
        exit 1
    }
}

# Create install directory
# Audit fix (data loss): %LOCALAPPDATA%\Envoy is BOTH the app install dir and
# the app's data dir (settings.json, envoy.db, the answer bank, seed boards,
# logs). The old "Remove-Item -Recurse -Force" before installing destroyed the
# user's ledger, queue, vault, and API keys on every upgrade. This script now
# NEVER deletes anything: the fresh files simply overwrite the old ones.
# Review fix (#10, second pass): the previous backup stored the file PATH and
# then copied ONTO itself (installer aborted under -Stop; data lost). The
# backup now copies CONTENTS to a temp directory before the copy, and the
# restore happens from that temp copy afterwards.
Write-Host "Installing to: $InstallPath" -ForegroundColor Yellow
New-Item -ItemType Directory -Path $InstallPath -Force | Out-Null

$UserDataFileNames = @('seed-boards.json', 'warn-notices.json', 'perm-index.json')
$userDataBackupDir = Join-Path ([System.IO.Path]::GetTempPath()) ("envoy-userdata-" + [guid]::NewGuid().ToString('N'))
foreach ($name in $UserDataFileNames) {
    $p = Join-Path $InstallPath $name
    if (Test-Path $p) {
        New-Item -ItemType Directory -Path $userDataBackupDir -Force | Out-Null
        Copy-Item -LiteralPath $p -Destination (Join-Path $userDataBackupDir $name) -Force
    }
}

# Copy files
Write-Host "Copying files..." -ForegroundColor Yellow
Copy-Item -Path "$SourcePath\*" -Destination $InstallPath -Recurse -Force

# Restore the USER copies of the data files the distribution also ships.
foreach ($name in $UserDataFileNames) {
    $b = Join-Path $userDataBackupDir $name
    if (Test-Path $b) {
        Copy-Item -LiteralPath $b -Destination (Join-Path $InstallPath $name) -Force
        Write-Host "Preserved your $name" -ForegroundColor DarkGray
    }
}
Remove-Item -LiteralPath $userDataBackupDir -Recurse -Force -ErrorAction SilentlyContinue

# Record exactly which files this distribution brought, so the uninstaller can
# remove the app while leaving the user's data (profile, ledger, keys, the
# data files above) alone. The pipeline emits NAME STRINGS at this point, so
# the user-data filter compares the name itself (a .Name member would be
# $null and would filter nothing).
$appFiles = Get-ChildItem -Path $SourcePath -Recurse -File |
    Where-Object { $UserDataFileNames -notcontains $_.Name } |
    ForEach-Object { $_.FullName.Substring($SourcePath.Length + 1) }
$appFiles | Set-Content -Path (Join-Path $InstallPath ".envoy-app-files") -Encoding ascii

# Create shortcuts
if ($CreateDesktopShortcut) {
    Write-Host "Creating desktop shortcut..." -ForegroundColor Yellow
    $WshShell = New-Object -ComObject WScript.Shell
    $Shortcut = $WshShell.CreateShortcut("$env:USERPROFILE\Desktop\Envoy.lnk")
    $Shortcut.TargetPath = "$InstallPath\Envoy.exe"
    $Shortcut.WorkingDirectory = $InstallPath
    $Shortcut.IconLocation = "$InstallPath\Envoy.exe,0"
    $Shortcut.Description = "Envoy - Job Application Agent"
    $Shortcut.Save()
    [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($WshShell)
}

if ($CreateStartMenuShortcut) {
    Write-Host "Creating Start Menu shortcut..." -ForegroundColor Yellow
    $StartMenuPath = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Envoy"
    New-Item -ItemType Directory -Path $StartMenuPath -Force | Out-Null
    
    $WshShell = New-Object -ComObject WScript.Shell
    $Shortcut = $WshShell.CreateShortcut("$StartMenuPath\Envoy.lnk")
    $Shortcut.TargetPath = "$InstallPath\Envoy.exe"
    $Shortcut.WorkingDirectory = $InstallPath
    $Shortcut.IconLocation = "$InstallPath\Envoy.exe,0"
    $Shortcut.Description = "Envoy - Job Application Agent"
    $Shortcut.Save()
    [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($WshShell)
}

# Create uninstall registry entry
Write-Host "Registering uninstall information..." -ForegroundColor Yellow
$UninstallRegPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Envoy"
if (Test-Path $UninstallRegPath) {
    Remove-Item -Path $UninstallRegPath -Recurse -Force
}
New-Item -Path $UninstallRegPath -Force | Out-Null

# Audit fix: the old registration had no UninstallString, so "Uninstall" in
# Apps & Features was a dead end. Write a manifest-based uninstaller next to
# the app and point the registry entry at it.
$UninstallerPath = Join-Path $InstallPath "Uninstall-Envoy.ps1"
$Uninstaller = @"
# Envoy uninstaller: removes the app files recorded by the installer (plus
# shortcuts and the registry entry) and leaves your data (resume/profile
# database, settings, answer bank, and the data files below) in place.
`$ErrorActionPreference = "SilentlyContinue"
`$InstallPath = Split-Path -Parent `$MyInvocation.MyCommand.Path

# User-data files are excluded from the manifest by the installer, and are
# filtered again here in case a manifest was produced without that exclusion.
`$userDataNames = @('seed-boards.json', 'warn-notices.json', 'perm-index.json')

# Remove app files recorded by the installer.
`$manifest = Join-Path `$InstallPath ".envoy-app-files"
if (Test-Path `$manifest) {
    Get-Content `$manifest | ForEach-Object {
        `$rel = `$_
        if (-not `$rel) { return }
        if (`$userDataNames -contains (Split-Path `$rel -Leaf)) { return }
        Remove-Item -LiteralPath (Join-Path `$InstallPath `$rel) -Force
    }
    Remove-Item -LiteralPath `$manifest -Force
} else {
    # No manifest (installed by an older script): remove only the app binaries
    # by name; data files are left untouched either way.
    Remove-Item -LiteralPath (Join-Path `$InstallPath "Envoy.exe") -Force
    Remove-Item -LiteralPath (Join-Path `$InstallPath "docs") -Recurse -Force
    Remove-Item -LiteralPath (Join-Path `$InstallPath "Templates") -Recurse -Force
}

# Shortcuts.
Remove-Item -LiteralPath "`$env:USERPROFILE\Desktop\Envoy.lnk" -Force
Remove-Item -Path "`$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Envoy" -Recurse -Force

# Registry uninstall entry.
Remove-Item -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Envoy" -Recurse -Force

# Review fix (pass 3): the pre-3.0 installer's final line used an unescaped
# scoped-variable reference which the child script could not parse — the
# uninstaller silently never executed. Say where the data lives without a
# variable immediately followed by a colon. (Pass-4 note to the next editor:
# this text lives INSIDE a double-quoted here-string — write any dollar sign
# here escaped, or the PARENT installer script stops parsing entirely.)
Write-Host "Envoy has been uninstalled. Your data (settings.json, envoy.db, resume PDFs) was kept in the install folder."
Read-Host "Press Enter to close"
"@
$Uninstaller | Set-Content -Path $UninstallerPath -Encoding UTF8

Set-ItemProperty -Path $UninstallRegPath -Name "DisplayName" -Value "Envoy"
Set-ItemProperty -Path $UninstallRegPath -Name "DisplayVersion" -Value $Version
Set-ItemProperty -Path $UninstallRegPath -Name "Publisher" -Value "LXB Studio LLC"
Set-ItemProperty -Path $UninstallRegPath -Name "InstallLocation" -Value $InstallPath
Set-ItemProperty -Path $UninstallRegPath -Name "DisplayIcon" -Value "$InstallPath\Envoy.exe,0"
Set-ItemProperty -Path $UninstallRegPath -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$UninstallerPath`""
Set-ItemProperty -Path $UninstallRegPath -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $UninstallRegPath -Name "NoRepair" -Value 1 -Type DWord

# Cleanup — remove only our own extract dir, never its parent (%TEMP%)
if ($TempExtract -and (Test-Path $TempExtract)) {
    Remove-Item -Path $TempExtract -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "Installation complete!" -ForegroundColor Green
Write-Host ""
Write-Host "Envoy has been installed to: $InstallPath" -ForegroundColor Cyan
Write-Host ""
Write-Host "Quick Start:" -ForegroundColor Yellow
Write-Host "  1. Install Ollama (optional, for local models): https://ollama.com/download" -ForegroundColor White
Write-Host "  2. Pull a model: ollama pull qwen2.5-coder:14b" -ForegroundColor White
Write-Host "  3. Launch Envoy from your desktop or Start Menu" -ForegroundColor White
Write-Host ""

# Ask to launch
$launch = Read-Host "Launch Envoy now? (Y/N)"
if ($launch -eq 'Y' -or $launch -eq 'y') {
    Start-Process -FilePath "$InstallPath\Envoy.exe"
}
