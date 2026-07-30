# Spellbreaker

A Windows 11 focus lock. Start a fixed-length session and distracting apps (browsers,
game launchers, chat) are killed on sight and cannot relaunch until the timer expires.
**There is no early exit** — modeled on a locked chest with a timer.

See [`SPEC.md`](SPEC.md) for the full design and the decisions behind it.

## Status: v1 (M1–M7 implemented)

- ✅ Enforcer kill-loop (terminates denylisted processes every 0.5s)
- ✅ Windows Service (LocalSystem, auto-start, restart-on-fail, resumes after reboot)
- ✅ Fixed-timer sessions, **capped at 6 hours**, reject-don't-clamp, no early exit
- ✅ Denylist frozen at session start (editing config mid-session does nothing)
- ✅ Countdown tray UI with deliberate typed-duration entry
- ✅ Tamper hardening: data-dir ACL, service-control ACL, never-kill guard
- ✅ **Two modes** — `folder` (one picked folder) and `none` (nothing at all: no folder, **no
  terminal**, no VS Code). A lock only ever tightens.
- ✅ **Weekly plan** (default: every night 17:00–05:00 in `none` mode, on): any number of
  windows per weekday, each with a mode; edited in the tray; tightening applies immediately,
  anything that weakens it waits 24h and never cuts the current night short
- ✅ **No allowed folder by default**, exactly one at a time, cleared at the end of every
  session — so a folder-mode session can't start until you deliberately pick one
- ✅ 5-minute balloon warning before a scheduled window opens
- ⏳ Optional later: block log

## Layout

```
src/Spellbreaker.Core/     shared: constants, modes, session model, weekly plan, guards
src/Spellbreaker.Service/  LocalSystem Windows Service (enforcer + control pipe)
src/Spellbreaker.Tray/     WPF countdown overlay, folder picker, weekly-plan editor
vscode-extension/          per-window/per-tab folder enforcement inside VS Code
install/                   install.ps1 / uninstall.ps1
```

## Build

```powershell
dotnet build Spellbreaker.sln -c Release
```

## Try it WITHOUT installing the service (safe console mode)

The service exe runs as a plain console app when launched directly — this is the M1 harness.

> **Read this before running it.** The weekly plan is **on by default and armed for tonight**,
> so between 17:00 and 05:00 the harness will arm a real `none` lock: it kills your terminals
> (including the one you launched it from) and VS Code, with **no early exit** until 05:00.
> Seed a disabled plan and a harmless denylist *first*, and note that the seeds below only work
> before you have installed for real — once installed, `C:\ProgramData\Spellbreaker` is
> read-only to you by design.

```powershell
# 1. disable the weekly plan, so nothing arms itself while you experiment
'{ "Active": { "Enabled": false, "Entries": [] } }' | Out-File C:\ProgramData\Spellbreaker\plan.json -Encoding utf8
# 2. seed a safe denylist, and empty the terminal/editor lists so none mode can't bite
'{ "Denylist": [ "notepad.exe" ], "TerminalGuiDenylist": [], "TerminalShellDenylist": [], "NoneModeDenylist": [] }' | Out-File C:\ProgramData\Spellbreaker\config.json -Encoding utf8
# 3. run the enforcer in a console
dotnet src\Spellbreaker.Service\bin\Release\net8.0-windows\Spellbreaker.Service.dll
# 4. in another window run the tray, pick a folder, type a number, click "Lock in", launch notepad.
dotnet src\Spellbreaker.Tray\bin\Release\net8.0-windows\Spellbreaker.Tray.dll
```

## Install for real (elevated)

```powershell
# from an Administrator PowerShell:
./install/install.ps1
```

This publishes to `C:\Program Files\Spellbreaker`, registers the hardened service, locks
`C:\ProgramData\Spellbreaker`, and adds the tray to logon autostart.

To remove (elevated): `./install/uninstall.ps1`

## The two modes

| | `folder` | `none` |
|---|---|---|
| Folders | the one folder you picked, in VS Code and Explorer | **none** — every Explorer window closes |
| Terminal | allowed (PowerShell, cmd, Git Bash, integrated) | **killed** — Windows Terminal, cmd, PowerShell, Git Bash, WSL, ConEmu/Alacritty/WezTerm/… |
| VS Code | confined to the folder, per window and per tab | **killed outright** |
| Denylist | enforced | enforced |

A lock only ever **tightens**: a `none` window opening over a running `folder` session revokes
the folder and extends the deadline; nothing goes the other way before expiry.

Terminal blocking spares background automation on purpose. Scheduled tasks, installers and
Windows maintenance all run PowerShell headlessly, so terminal *emulators* are killed by name
while bare *shells* are killed only with evidence they own a visible window. See
`src/Spellbreaker.Core/TerminalGuard.cs` before touching any of it — the Windows 11 behaviour
there is measured, and the obvious "improvement" kills your scheduled tasks.

## The weekly plan

A recurring lock runs automatically — no manual launch. **Default: every night 17:00–05:00 in
`none` mode, enabled.** Each night the service arms an ordinary no-early-exit session for the
window, so it behaves exactly like a manual lock (frozen config, survives reboot, no stop).

Edit it from the tray: **"Weekly plan…"** opens a 7-day editor — one row per window, with a day,
a start, an end, and a mode. A window whose end is at or before its start wraps past midnight
and belongs to the day it starts on. Overlapping windows resolve to the strictest mode.

The plan file (`C:\ProgramData\Spellbreaker\plan.json`) is SYSTEM-owned and read-only to you, so
it can't be edited on a whim. The service compares your submitted plan against the active one
**minute by minute across the week**:

- **Tightening applies immediately** — adding a window, starting one earlier, raising `folder`
  to `none`, enabling a disabled plan.
- **Anything that weakens any minute waits 24 hours** — deleting, shortening, shifting later,
  softening to `folder`, disabling. It never affects a window already armed, so you cannot
  switch tonight off at 16:59.
- A weakening paired with a tightening elsewhere is still staged; one weakened minute anywhere
  stages the whole change.

An existing v1 `schedule.json` is migrated automatically to the same window on all seven days.

## Changing the cap, the denylist, or the folder

- **Session cap** is `MaxSessionMinutes` in `src/Spellbreaker.Core/Constants.cs`. It is
  intentionally a source constant with no runtime setting — recompile to change it.
- **Denylist** and the terminal lists live in `C:\ProgramData\Spellbreaker\config.json` and are
  editable **only while idle**; they are frozen for the duration of each session.
- **Allowed folder:** there is **no default**, exactly one is allowed at a time, and it is
  **cleared every time a session ends** — so each folder-mode lock needs a fresh, deliberate
  pick, and "Lock in" stays disabled in folder mode until you make one. The tray's "Pick
  folder…" button applies immediately (no anti-impulse delay — this is setup, not something to
  resist). Whole drives are rejected. Under the hood: `ROOT SET <path>` / `ROOT CLEAR` over the
  control pipe, both refused while a session is active.

## The honest limits (by design)

Soft-friction model: defeating an active lock requires UAC elevation and ultimately a
Safe Mode boot — deliberately slower than an impulse, not impossible. If you start using
those escapes impulsively, graduate to the stronger models in `SPEC.md` §1/§6.

**Note the sharper edge in `none` mode:** there is no PowerShell, no cmd, no Git Bash and no
VS Code, *even elevated* — the service kills them as SYSTEM. If Spellbreaker itself misbehaves
at 22:00, your only recovery is a Safe Mode reboot. That is accepted deliberately; there is no
break-glass shell, because a remembered exempt path would be a permanent one-click hole in the
night lock.
