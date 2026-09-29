#requires -Version 5.1
<#
    Spellbreaker installer. Run from an ELEVATED PowerShell prompt.

    Installs the enforcer as a LocalSystem Windows Service (auto-start, restart-on-fail),
    locks the data directory and the service's own controls against the normal interactive
    user, and registers the countdown tray UI to launch at logon.

    This is the "soft friction" model from SPEC.md §6: stopping/removing the lock requires
    UAC elevation (and, ultimately, Safe Mode) — deliberately above the 20-minute impulse,
    not NSA-proof.

    A fresh install arms the default weekly plan (every night 19:00–05:00 in NONE mode) as soon
    as the service starts, so installing during those hours locks the machine on the spot. Pass
    -NoPlan to seed the same schedule with the master switch OFF and turn it on yourself later.

    KEEP THIS FILE SAVED AS UTF-8 *WITH BOM*. Windows PowerShell 5.1 reads a BOM-less .ps1
    as ANSI, which turns the em dashes below into "â€”" — and that trailing byte decodes to
    a curly quote, which PowerShell honours as a string terminator. The Write-Host strings
    in step 8 then end early and the rest of the block leaks out as literal output.
#>
# [CmdletBinding()] is load-bearing, not decoration: without it a plain param() block quietly
# swallows unrecognised arguments into $args, so a mistyped "-NoPlans" would install with the
# plan ARMED and say nothing about it — the exact lockout the flag exists to prevent. With it,
# an unknown parameter is a hard binding error before any of this runs. (Parameter names are
# case-insensitive either way: -NoPlan, -noplan and -NOPLAN are all the same switch.)
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\Spellbreaker",
    [switch]$SkipBuild,
    # Install without arming the weekly plan. See step 9.
    [switch]$NoPlan
)

$ErrorActionPreference = "Stop"
$svc = "Spellbreaker"
$repoRoot = Split-Path -Parent $PSScriptRoot

function Assert-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p  = New-Object Security.Principal.WindowsPrincipal($id)
    if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Must run elevated (Run as Administrator)."
    }
}

Assert-Admin
Write-Host "Spellbreaker install -> $InstallDir" -ForegroundColor Cyan

# 1. Stop & remove any existing service, and close the tray, BEFORE publishing — both
#    lock the DLLs in $InstallDir, so publishing first would fail to overwrite them and
#    leave the old binaries deployed. (Order matters: this must precede the publish.)
if (Get-Service $svc -ErrorAction SilentlyContinue) {
    Write-Host "Existing service found; stopping & removing first." -ForegroundColor Yellow
    & sc.exe stop $svc   | Out-Null
    Start-Sleep -Seconds 1
    & sc.exe delete $svc | Out-Null
    Start-Sleep -Seconds 1
}
Get-Process "Spellbreaker.Tray" -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "Closing running tray (PID $($_.Id))." -ForegroundColor Yellow
    $_ | Stop-Process -Force
}
Start-Sleep -Seconds 1

# 2. Publish (framework-dependent; the .NET 8 Desktop runtime is already present).
if (-not $SkipBuild) {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    $dotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { "C:\Program Files\dotnet\dotnet.exe" }
    Write-Host "Publishing..." -ForegroundColor Cyan
    & $dotnet publish "$repoRoot\src\Spellbreaker.Service\Spellbreaker.Service.csproj" -c Release -o "$InstallDir" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish of Spellbreaker.Service failed (exit $LASTEXITCODE). Aborting so the old binary is not left in place." }
    & $dotnet publish "$repoRoot\src\Spellbreaker.Tray\Spellbreaker.Tray.csproj"       -c Release -o "$InstallDir" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish of Spellbreaker.Tray failed (exit $LASTEXITCODE). Aborting so the old binary is not left in place." }
}

$serviceExe = Join-Path $InstallDir "Spellbreaker.Service.exe"
$trayExe     = Join-Path $InstallDir "Spellbreaker.Tray.exe"
if (-not (Test-Path $serviceExe)) { throw "Service exe not found at $serviceExe (build it first or drop -SkipBuild)." }

# 3. (Re)create the service as LocalSystem, automatic start.
# New-Service hands the binary path to the SCM API directly, so the quotes around the
# "Program Files" space survive cleanly (sc.exe through PowerShell mangles them). Default
# service account is LocalSystem.
New-Service -Name $svc `
            -BinaryPathName "`"$serviceExe`"" `
            -DisplayName "Spellbreaker Focus Lock" `
            -StartupType Automatic `
            -Description "Enforces focus sessions by terminating denylisted apps until the timer expires." | Out-Null

# 4. Recovery: restart on every failure (so taskkill just respawns it).
& sc.exe failure $svc reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null

# 5. Harden the data directory: SYSTEM + Admins write, Users read-only (tray reads state).
$dataDir = "C:\ProgramData\Spellbreaker"
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
& icacls $dataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" | Out-Null

# 6. Deny the interactive user the ability to STOP/START the service; admins (elevated)
#    retain full control so it remains uninstallable. (SDDL: IU/SU get query only.)
$sddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)"
& sc.exe sdset $svc $sddl | Out-Null

# 7. Tray autostart at logon (per-machine Run key, runs in the user's session). This is
#    not just the countdown UI: the tray also hosts the Explorer guard, which cannot live
#    in the service because session 0 has no access to the user's shell. TrayGuardWatchdog
#    relaunches it during a session if it stops pinging.
Set-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" -Name $svc -Value "`"$trayExe`""

# 8. Deploy the VS Code guard extension (per-tab/per-window enforcement of
#    VsCodeAllowedRoots — see EnforcerWorker/VsCodeGuardWatchdog for the service-side
#    heartbeat backstop). Installed for whichever user is running this elevated prompt;
#    on a single-user machine that's the same account that runs VS Code.
$vscodeExtDir = Join-Path $env:USERPROFILE ".vscode\extensions\spellbreaker.guard-0.0.1"
$extSource = Join-Path $repoRoot "vscode-extension\spellbreaker-guard"
if (Test-Path $extSource) {
    New-Item -ItemType Directory -Force -Path $vscodeExtDir | Out-Null
    Copy-Item (Join-Path $extSource "*") $vscodeExtDir -Recurse -Force
    Write-Host "VS Code guard extension installed to $vscodeExtDir — restart/reload VS Code once." -ForegroundColor Green
} else {
    Write-Host "VS Code guard extension source not found at $extSource — skipped." -ForegroundColor Yellow
}

# 9. Seed the weekly plan BEFORE the service can. Left to itself the service materialises the
#    default plan — every night 19:00–05:00 in NONE mode — and arms it on its first poll, so an
#    install that happens to run at 22:00 blacks the machine out seconds later with no chance to
#    look at the schedule first. -NoPlan writes the same seven rows with "Plan enabled" unticked:
#    nothing arms until you tick it in the tray, and ticking it is a tightening, so it applies
#    immediately rather than waiting out the 24h delay.
#
#    The service exe writes the file (--seed-plan-disabled) instead of this script hand-rolling
#    JSON, so the on-disk shape keeps a single definition in Store/PlanState.
$planFile = Join-Path $dataDir "plan.json"
if ($NoPlan) {
    if (Test-Path $planFile) {
        Write-Host "-NoPlan: a plan already exists at $planFile; leaving it exactly as it is." -ForegroundColor Yellow
        Write-Host "  Weakening a live plan is the tray editor's job (24h delay). To start over," -ForegroundColor Yellow
        Write-Host "  delete that file from this elevated prompt and re-run with -NoPlan." -ForegroundColor Yellow
    } else {
        & $serviceExe --seed-plan-disabled
        if ($LASTEXITCODE -ne 0) { throw "Seeding a disabled plan failed (exit $LASTEXITCODE). Aborting rather than starting the service, which would arm the default plan." }
    }
}

# 10. Start it now.
& sc.exe start $svc | Out-Null
Start-Process $trayExe -ErrorAction SilentlyContinue

Write-Host "Done. Service '$svc' is running and set to auto-start." -ForegroundColor Green
Write-Host "Default denylist is created at $dataDir\config.json (editable only while idle)." -ForegroundColor Green
if ($NoPlan) {
    Write-Host "Weekly plan is seeded but OFF (-NoPlan): the usual 19:00-05:00 NONE rows are in" -ForegroundColor Green
    Write-Host "  $dataDir\plan.json and will never arm until you tick 'Plan enabled' in the tray." -ForegroundColor Green
    Write-Host "  Ticking it is a tightening, so it takes effect immediately - choose your moment." -ForegroundColor Green
} else {
    Write-Host "Weekly plan is ON by default: every night 19:00-05:00 in NONE mode ($dataDir\plan.json)." -ForegroundColor Green
    Write-Host "  None mode = no folder allowed, no terminal, no VS Code. Edit it in the tray." -ForegroundColor Green
    Write-Host "  Re-run with -NoPlan on a clean install to start with the plan switched off." -ForegroundColor Green
}
Write-Host "  Tightening applies immediately; anything that weakens the plan waits 24h and never" -ForegroundColor Green
Write-Host "  cuts the current night short. An existing schedule.json is migrated automatically." -ForegroundColor Green
Write-Host "There is NO allowed folder by default for MANUAL sessions, and the pick is cleared when" -ForegroundColor Green
Write-Host "  each session ends, so one cannot start until you choose a folder in the tray." -ForegroundColor Green
Write-Host "Scheduled folder windows carry their OWN folder instead - set it per row in the plan" -ForegroundColor Green
Write-Host "  editor. A row with no folder is 'undecided' and enforces nothing, rather than" -ForegroundColor Green
Write-Host "  blacking out. Folderless folder-rows from an older plan are converted on first start." -ForegroundColor Green
Write-Host "Per-folder blocked exes live in $dataDir\blocks.json (tray: 'Blocked exes...')." -ForegroundColor Green
Write-Host "  Adding a block applies now; removing one waits 24h." -ForegroundColor Green
