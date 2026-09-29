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
- ✅ **Three modes** — `folder` (one folder), `none` (nothing at all: no folder, **no
  terminal**, no VS Code), and `undecided` (an unfinished plan row that enforces nothing). A
  lock only ever tightens.
- ✅ **Weekly plan** (default: every night 17:00–05:00 in `none` mode, on): any number of
  windows per weekday, **each with its own mode and its own folder**; edited in the tray;
  tightening applies immediately, anything that weakens it waits 24h and never cuts the current
  night short
- ✅ **No allowed folder by default** for manual sessions, exactly one at a time, cleared at the
  end of every session — so a folder-mode session can't start until you deliberately pick one
- ✅ **Per-folder exe blocklists**: executables killed while a given folder is the allowed one,
  so one project's built binary can't be run while you're supposed to be in another's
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

The service seeds the default weekly plan the moment it starts — every night 19:00–05:00 in
`none` mode — and arms it on the first poll, so an install run at 22:00 blacks the machine out
seconds later. To avoid that, install with the plan switched off:

```powershell
./install/install.ps1 -NoPlan
```

That seeds the same seven rows with **Plan enabled** unticked; nothing arms until you tick it in
the tray, and ticking it is a tightening, so it takes effect immediately (no 24h wait). `-NoPlan`
only applies to a *fresh* install — an existing `plan.json` is left exactly as it is, so the
installer can never become a delay-free way to switch a live plan off.

To remove (elevated): `./install/uninstall.ps1`

## The three modes

| | `folder` | `none` | `undecided` |
|---|---|---|---|
| Folders | the folder that window (or your pick) names, in VS Code and Explorer | **none** — every Explorer window closes | — |
| Terminal | allowed (PowerShell, cmd, Git Bash, integrated) | **killed** — Windows Terminal, cmd, PowerShell, Git Bash, WSL, ConEmu/Alacritty/WezTerm/… | — |
| VS Code | confined to the folder, per window and per tab | **killed outright** | — |
| Denylist | enforced | enforced | — |
| Blocked exes | the folder's list is enforced | n/a (nothing runs anyway) | — |

A lock only ever **tightens**: a `none` window opening over a running `folder` session revokes
the folder and extends the deadline; nothing goes the other way before expiry.

`undecided` is a plan row you haven't finished — it arms nothing, warns about nothing, and counts
for nothing. It exists because the alternative bit: a row set to `folder` with no folder chosen
used to arm as `none` instead ("don't reward forgetting"), which turned a half-finished Thursday
row into a seven-hour blackout. New rows now start `undecided`, a `folder` row without a folder is
refused by the editor, and the worst an unfinished row can do is fail to lock — which you notice.
Softening a real window to `undecided` is a weakening like any other and waits 24h.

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
a start, an end, a mode, and (for `folder` rows) **its own folder**, picked with the `…` button in
the row. A window whose end is at or before its start wraps past midnight and belongs to the day
it starts on. Overlapping windows resolve to the strictest mode; two overlapping `folder` windows
allow both of their folders for as long as they overlap.

Each row carries its own folder rather than borrowing the tray's manual pick, because that pick is
wiped at the end of every session — so a scheduled `folder` window could essentially never find one
waiting, which is exactly why such windows used to black out instead.

The plan file (`C:\ProgramData\Spellbreaker\plan.json`) is SYSTEM-owned and read-only to you, so
it can't be edited on a whim. The service compares your submitted plan against the active one
**minute by minute across the week**:

- **Tightening applies immediately** — adding a window, starting one earlier, raising `folder`
  to `none`, enabling a disabled plan, **repointing a window at a subfolder of its current one**.
- **Anything that weakens any minute waits 24 hours** — deleting, shortening, shifting later,
  softening to `folder` or `undecided`, disabling, **repointing a window at a sibling, a parent, or
  an unrelated folder**. It never affects a window already armed, so you cannot switch tonight off
  at 16:59.
- A weakening paired with a tightening elsewhere is still staged; one weakened minute anywhere
  stages the whole change.

Folders are part of that comparison for a reason: swapping a window's folder changes what you're
allowed to open while leaving every mode identical, so a mode-only check would have waved through
"repoint Thursday at my games folder at 06:00".

An existing v1 `schedule.json` is migrated automatically to the same window on all seven days.
A plan written before rows had folders has its folderless `folder` rows turned into `undecided`
ones on first start — inert, and visible in the editor as needing a decision.

## Per-folder blocked exes

A folder restriction can't stop a *binary*: a built `.exe` doesn't need its source folder open to
run, so being confined to `rust-training` does nothing to stop you launching
`songbird-tiny\…\release\songbird.exe`. So each folder gets a list of executables that are killed
while **that folder** is the allowed one.

Reach it from **"Blocked exes…"** — in the tray for your current manual pick, or in the plan editor
for the selected row's folder. The list is keyed by folder, so it's written once and every plan row
and manual session pointing at that folder shares it.

Two shapes of entry:

- a **path** — `E:\Programs\songbird-tiny\shell\target\release\songbird.exe` matches that
  executable, or everything beneath it if you point at a directory;
- a **bare name** — `songbird.exe` matches that image wherever it lives.

Stored in `C:\ProgramData\Spellbreaker\blocks.json` (SYSTEM-owned, changed only through the
service). Same asymmetry as everything else: **adding a block applies immediately, removing one
waits 24h** — otherwise the blocks would be the one part of the system you could switch off on an
impulse, since removing one changes no window, mode or folder and the plan's comparison would never
see it.

## Changing the cap, the denylist, or the folder

- **Session cap** is `MaxSessionMinutes` in `src/Spellbreaker.Core/Constants.cs`. It is
  intentionally a source constant with no runtime setting — recompile to change it.
- **Denylist** and the terminal lists live in `C:\ProgramData\Spellbreaker\config.json` and are
  editable **only while idle**; they are frozen for the duration of each session.
- **Allowed folder (manual sessions):** there is **no default**, exactly one is allowed at a
  time, and it is **cleared every time a session ends** — so each manual folder-mode lock needs a
  fresh, deliberate pick, and "Lock in" stays disabled in folder mode until you make one. The
  tray's "Pick folder…" button applies immediately (no anti-impulse delay — this is setup, not
  something to resist). Whole drives are rejected. Under the hood: `ROOT SET <path>` /
  `ROOT CLEAR` over the control pipe, both refused while a session is active.
  *Scheduled* windows do not use this pick at all — each plan row carries its own folder.
- **Blocked exes** live in `C:\ProgramData\Spellbreaker\blocks.json`, edited through the tray
  (`BLOCK GET` / `BLOCK SET <json>` over the control pipe). The whole set is submitted at once, so
  a removal can't slip through as a sequence of individually-innocent steps.

## The honest limits (by design)

Soft-friction model: defeating an active lock requires UAC elevation and ultimately a
Safe Mode boot — deliberately slower than an impulse, not impossible. If you start using
those escapes impulsively, graduate to the stronger models in `SPEC.md` §1/§6.

**Note the sharper edge in `none` mode:** there is no PowerShell, no cmd, no Git Bash and no
VS Code, *even elevated* — the service kills them as SYSTEM. If Spellbreaker itself misbehaves
at 22:00, your only recovery is a Safe Mode reboot. That is accepted deliberately; there is no
break-glass shell, because a remembered exempt path would be a permanent one-click hole in the
night lock.
