#requires -Version 5.1
<#
    Spellbreaker uninstaller. Run ELEVATED.

    Note: by design you cannot run this to escape an ACTIVE session from a normal prompt —
    the service ACL requires elevation, and even elevated this removes the tool, it does
    not grant an "early exit" mid-session. Removing it while locked still leaves the
    machine usable; it just stops future enforcement.
#>
# See install.ps1: without [CmdletBinding()] a mistyped "-KeepDatas" would be ignored in
# silence and take the data directory with it.
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\Spellbreaker",
    [switch]$KeepData
)

$ErrorActionPreference = "Continue"
$svc = "Spellbreaker"

$id = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Must run elevated (Run as Administrator)."
}

Write-Host "Removing Spellbreaker..." -ForegroundColor Cyan

if (Get-Service $svc -ErrorAction SilentlyContinue) {
    & sc.exe stop $svc   | Out-Null
    Start-Sleep -Seconds 1
    & sc.exe delete $svc | Out-Null
}

# Stop tray + remove autostart.
Get-Process "Spellbreaker.Tray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Remove-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" -Name $svc -ErrorAction SilentlyContinue

if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue }

$vscodeExtDir = Join-Path $env:USERPROFILE ".vscode\extensions\spellbreaker.guard-0.0.1"
if (Test-Path $vscodeExtDir) { Remove-Item $vscodeExtDir -Recurse -Force -ErrorAction SilentlyContinue }

if (-not $KeepData) {
    Remove-Item "C:\ProgramData\Spellbreaker" -Recurse -Force -ErrorAction SilentlyContinue
    # Guard heartbeats live in the user profile, not ProgramData — the in-session guards
    # run unelevated and can't write to the SYSTEM-owned data dir.
    Remove-Item (Join-Path $env:LOCALAPPDATA "Spellbreaker") -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Uninstalled." -ForegroundColor Green
