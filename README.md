# Spellbreaker

A Windows 11 focus lock. Start a fixed-length session and distracting apps (browsers,
game launchers, chat) are killed on sight and cannot relaunch until the timer expires.
**There is no early exit** — modeled on a locked chest with a timer.

See [`SPEC.md`](SPEC.md) for the full design and the decisions behind it.

## Status: v1 (M1–M5 implemented)

- ✅ Enforcer kill-loop (terminates denylisted processes every 0.5s)
- ✅ Windows Service (LocalSystem, auto-start, restart-on-fail, resumes after reboot)
- ✅ Fixed-timer sessions, **capped at 6 hours**, reject-don't-clamp, no early exit
- ✅ Denylist frozen at session start (editing config mid-session does nothing)
- ✅ Countdown tray UI with deliberate typed-duration entry
- ✅ Tamper hardening: data-dir ACL, service-control ACL, never-kill guard
- ✅ **Nightly schedule** (default 17:00–05:00, on): auto-arms an unbreakable session each
  night; weakening it takes 24h and never cuts the current night short (tray shows it; edit
  via the `SCHED` pipe command — in-tray editor still to come)
- ⏳ Optional later: block log, allowlist mode

## Layout

```
src/Spellbreaker.Core/     shared: constants, session model, store, denylist, rules
src/Spellbreaker.Service/  LocalSystem Windows Service (enforcer + control pipe)
src/Spellbreaker.Tray/     WPF countdown overlay + session start
install/                   install.ps1 / uninstall.ps1
```

## Build

```powershell
dotnet build Spellbreaker.sln -c Release
```

## Try it WITHOUT installing the service (safe console mode)

The service exe runs as a plain console app when launched directly — this is the M1
harness. To avoid touching real apps, point the denylist at something harmless first:

```powershell
# 1. seed a safe denylist
'{ "Denylist": [ "notepad.exe" ] }' | Out-File C:\ProgramData\Spellbreaker\config.json -Encoding utf8
# 2. run the enforcer in a console
dotnet src\Spellbreaker.Service\bin\Release\net8.0-windows\Spellbreaker.Service.dll
# 3. in another window, run the tray, type a number 1–10, click "Lock in", launch notepad.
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

## The nightly schedule

A recurring nightly lock runs automatically — no manual launch. **Default: 17:00–05:00,
enabled.** Each night the service arms an ordinary no-early-exit session for the window, so
it behaves exactly like a manual lock (frozen denylist, survives reboot, no stop).

The schedule file (`C:\ProgramData\Spellbreaker\schedule.json`) is SYSTEM-owned and
read-only to you, so it can't be edited on a whim. Change it through the service pipe:

```powershell
# view the active (and any pending) schedule
# on/off + times; enabling is immediate, weakening waits 24h and can't affect tonight
#   SCHED
#   SCHED SET on 17:00 05:00
#   SCHED SET off
```

(These go over the `spellbreaker-control` named pipe — the tray currently *displays* the
schedule; a built-in editor is the one remaining piece.)

## Changing the cap or the denylist

- **Session cap** is `MaxSessionMinutes` in `src/Spellbreaker.Core/Constants.cs`. It is
  intentionally a source constant with no runtime setting — recompile to change it.
- **Denylist** lives in `C:\ProgramData\Spellbreaker\config.json` and is editable **only
  while idle**; it is frozen for the duration of each session.
- **VS Code / Explorer whitelist** defaults to one folder (`songbird-tiny`). The tray's idle
  panel has an "Add folder…" button that opens a folder picker and applies it immediately
  (no anti-impulse delay — this is a one-time setup convenience, not something to resist).
  Picking a new folder replaces the previous extra one; the default folder is always kept.
  Under the hood it sends `ROOT SET <path>` over the control pipe, rejected with an error if
  a session is currently active.

## The honest limits (by design)

Soft-friction model: defeating an active lock requires UAC elevation and ultimately a
Safe Mode boot — deliberately slower than an impulse, not impossible. If you start using
those escapes impulsively, graduate to the stronger models in `SPEC.md` §1/§6.
