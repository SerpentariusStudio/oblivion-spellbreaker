# Spellbreaker — Focus Lock Specification (v1)

A Windows 11 focus-enforcement tool. Starts a fixed-length "session" during which
distracting applications are killed on sight and cannot be re-launched. Modeled on
the user's physical commitment device (a locked chest with a timer holding the room
key): **once a session starts, it cannot be ended early by any normal means.**

---

## 1. Core design principle

The user is simultaneously the operator, the adversary, and the machine's
administrator. Any control the user can configure, the user can also un-configure —
*unless locking surrenders some power for a fixed window.* Spellbreaker's job is to
raise the cost of giving in **above the cost of the 20-minute impulse**, not to be
NSA-proof.

**Chosen threat model: Soft friction.** The enforcement runs as a `LocalSystem`
Windows Service that auto-starts and restarts on kill. It survives reboot and logout.
It is *deliberately* defeatable only through high-friction paths (Safe Mode boot, a
second admin account, disk-level tampering) that take far longer than an impulse and
require leaving the normal desktop entirely. That friction is the lock.

---

## 2. Decisions locked in (from interview)

| Area            | Decision                                                            |
|-----------------|---------------------------------------------------------------------|
| Threat model    | Soft friction — SYSTEM service, auto-start, restart-on-fail         |
| Block method    | Kill on launch (terminate forbidden processes instantly)            |
| Web policy      | **No web at all** during sessions — all browsers killed             |
| Unlock model    | **Fixed timer, no early exit** — expires automatically              |
| List model      | **Denylist** — kill a maintained set, everything else runs          |
| Config during session | **Frozen** — read once at start, uneditable until expiry       |
| Feedback        | **Countdown timer** (always-visible time remaining)                 |
| Language        | **C# / .NET 8** (Windows Service + WPF/tray for countdown)          |
| Modes           | **Folder** (one picked folder) and **None** (nothing, incl. no terminal) |
| Allowed folder  | **No default**, exactly one, **cleared at the end of every session** |
| Schedule        | **Weekly plan** — per-weekday windows, each with a mode              |

---

## 3. Architecture

Two processes, intentionally split so the enforcer does not depend on the user's
session:

### 3.1 Enforcer — Windows Service (`Spellbreaker.Service`)
- Runs as `LocalSystem`, `Start = Automatic`.
- Recovery actions: **Restart the service** on 1st, 2nd, and subsequent failures,
  reset fail count after 1 day. (`sc failure` / `RecoveryOptions`.)
- Owns all enforcement. The UI cannot enforce anything; if the UI dies, blocking
  continues.
- Holds the **session state** (active? end-time?) in a SYSTEM-owned, ACL-locked file
  so the interactive user cannot edit it (see §6).
- Main loop (poll every ~500 ms — simple and robust for v1; can upgrade to WMI
  `__InstanceCreationEvent` later for instant kills):
  1. If no active session → idle.
  2. If active session and `now >= endTime` → end session, unfreeze config, stop.
  3. Else enumerate running processes; for each whose image name matches the frozen
     denylist → `TerminateProcess`.
- On service start, if a session was active and its end-time has not passed
  (e.g. after a reboot), **resume the session** — reboot must not be an escape.

### 3.2 Countdown UI — tray/overlay app (`Spellbreaker.Tray`)
- Per-user app, auto-started on login.
- Reads session state (read-only) from the service via a local named pipe or by
  reading the state file.
- Shows an always-visible countdown of time remaining. Cannot start, stop, or
  shorten a session — start is allowed, early stop is not.
- "Start session" UI: pick duration (or a preset), confirm, hand off to service.

---

## 4. Session lifecycle

```
            start(duration)
  IDLE ───────────────────────────▶ LOCKED
   ▲                                   │
   │                                   │ now >= endTime
   └───────────────────────────────────┘
            auto-expire (only exit)
```

- **Start:** user requests a session of N minutes **in a mode** (§4.1). **N must satisfy
  `1 <= N <= MAX_SESSION_MINUTES` (currently `360`).** A request above the cap is
  rejected, not clamped — so a fat-fingered `6000` fails loudly rather than locking
  you in. Service records `endTime = now + N`, snapshots (freezes) the current
  denylist + settings, transitions to LOCKED.
- **Deliberate entry:** the duration must be entered explicitly each time — no
  one-click "start" with a remembered default, no scroll-wheel that can overshoot.
  Type the number, see it echoed back, then confirm. Entry is deliberate by design.
- **A Folder-mode start is refused until a folder has been picked.** Since the pick is
  wiped at the end of every session, this is a decision made afresh each time rather than
  a setting that quietly persists. A None-mode start needs nothing and is always available
  — going dark is never gated.
- **Locked:** denylist enforced; config frozen; **no early-exit path exists in the
  software.** No pause, no password, no "are you sure" override.
- **Expire:** when `now >= endTime`, service unfreezes config, **clears the allowed
  folder**, returns to IDLE, fires a "session complete" notification.
- **Reboot/logout during lock:** session persists (end-time is wall-clock absolute);
  service resumes enforcement on next start. A reboot *across* expiry still lands in the
  expiry path, so it cannot be used to preserve the folder pick.

### 4.1 Modes

A lock runs in one of two modes. The numeric ordering is the **strictness ordering** and is
compared directly, since both the overlap rule and the plan's change control are comparisons
on it.

| Mode | Folders | Terminal | VS Code | Denylist |
|------|---------|----------|---------|----------|
| **Folder** | the one picked folder, in VS Code + Explorer | allowed | confined to the folder by the guard extension | enforced |
| **None** | none at all — every Explorer window closes | **killed** | **killed outright** | enforced |

- **A lock only ever tightens.** `Folder → None` can happen mid-lock (a None window opening
  over a running Folder session, or a manual None start); `None → Folder` cannot happen at
  all before expiry. The deadline likewise only ever moves later.
- **Terminal blocking (None only)** is split in two, because `powershell.exe` and `cmd.exe`
  are not only yours — scheduled tasks, installers and Windows maintenance run them
  headlessly all day, and killing those indiscriminately breaks the machine rather than the
  habit:
  - **Terminal emulators** (`WindowsTerminal.exe`, `mintty.exe`, ConEmu, Alacritty, WezTerm,
    Hyper, …) are killed on name alone. **This is the path that does the work.** On Windows 11
    the console window belongs to a long-lived `WindowsTerminal.exe` outside the shell's
    process tree, and killing it tears down the console — which *ends the shell attached to
    it* (verified directly).
  - **Shell binaries** (`powershell`, `pwsh`, `cmd`, `conhost`, `bash`, `wsl`, …) are killed
    only when the tray reports that one owns a visible window, which is the classic-`conhost`
    console case. A Windows Terminal-hosted shell is externally **indistinguishable** from a
    background one (no window, and a byte-identical conhost command line), so it is not
    flagged — it dies with its terminal instead. See `TerminalGuard`'s remarks before
    changing any of this.
- **Split across processes by necessity:** only the tray can see which processes own visible
  windows (`EnumWindows` is per-window-station and the service sits in session 0), and only
  the service can kill an *elevated* shell. So the tray reports candidate pids and the service
  re-validates every one against the frozen shell list before killing it — which is what makes
  a relayed pid list safe to act on, and bounds the damage from pid reuse.
- **Accepted consequence:** during a None window there is no PowerShell, no cmd, no Git Bash
  and no VS Code, even elevated. Recovery from a Spellbreaker problem at 22:00 therefore means
  a **Safe Mode reboot** — consistent with §6, where that is already the documented escape and
  its slowness is the point. There is deliberately no break-glass shell.

### 4.2 The weekly plan

In addition to manual start, the service enforces a **weekly plan**: any number of windows
per weekday, each with a start time, an end time, and a mode. **Default: every night
17:00–05:00 in None mode, enabled.** Daytime is left unlocked — that is what manual Folder
sessions are for.

A window *arms* an ordinary session — it is not a separate enforcement path:

- Each tick, if the wall clock is inside one or more windows and nothing is already locked,
  the service **arms a session** whose `endTime` is the window's concrete end (an absolute
  UTC instant) and freezes the denylist, mode and allowlist at that moment. From there it is
  indistinguishable from a manual lock: **no early exit, frozen config, reboot-resume.**
  Editing the plan mid-window therefore cannot cut the night short.
- **A window belongs to the day it starts on.** A Monday 17:00–05:00 entry runs into Tuesday
  morning and is still Monday's. Times are **local** and may **wrap midnight**; the concrete
  end is converted to absolute UTC at arm time, so a later clock change cannot move it.
- **Overlaps are legal and resolve to the strictest mode, with the latest end.** Taking the
  latest end across *all* covering windows — not just the strictest one — is what makes
  "a lock only tightens" true: once a strict window has engaged, an overlapping looser window
  can only push the deadline out, never hand back the looser mode partway through. A planned
  loosening mid-lock therefore does not happen; that is the chosen semantics, not an oversight.
- If a session is already running when a window opens, the window **tightens the mode** and
  **extends the end-time** — it never shortens or loosens a lock.
- **A Folder window with no folder picked arms as None**, and cannot be rescued mid-window.
  Fail toward enforcement: "Folder mode with nothing allowed" and "None" restrict the same
  folders, so the only difference is whether the terminal survives, and answering that with
  "yes, because you forgot to pick" would reward forgetting.
- Windows exceed the manual `MAX_SESSION_MINUTES` cap, so the scheduler writes state directly
  rather than going through the capped manual-start path. The cap still guards *typed* entry —
  it is a fat-finger guard, not a ceiling on deliberate schedules.
- The tray gives a **balloon warning 5 minutes before** a window opens, naming the mode, since
  a None window is about to close the editor and the terminals.

**Anti-impulse change control (mirrors the lock itself).** The plan lives in the SYSTEM-owned,
ACL-locked data dir (`plan.json`, Users read-only), so the interactive user cannot edit it
directly. Changes go through the service, which applies one rule: *you can add enforcement now,
but only remove it on a delay.*

With per-day windows and two modes, "does this change weaken anything?" is no longer a glance
at a boolean, so it is answered exactly: the current and requested plans are compared **minute
by minute across the whole week** (`PlanMath.IsAtLeastAsStrict`, ranking unlocked < Folder <
None).

- A change that is at least as strict at **every** minute applies **immediately** — tightening
  a window, adding one, raising Folder to None, or enabling a disabled plan.
- Anything else is **staged** and takes effect only after `PLAN_CHANGE_DELAY_HOURS` (currently
  **24h**) — shortening, deleting, shifting, softening to Folder, or disabling. It never affects
  a window already armed, which lives in the frozen session state rather than in the plan.
- A single weakened minute anywhere in the week stages the **whole** change, so a weakening
  cannot be smuggled past the check by pairing it with a tightening elsewhere.
- Applying a tightening change **discards** any staged weakening: it was staged against a plan
  that no longer exists, and applying it later would weaken a plan it was never compared to.
- Residual escapes are unchanged from §6 (elevated edit of the SYSTEM-owned file, Safe Mode,
  second admin account) — deliberately high-friction.

An existing v1 `schedule.json` is **migrated** on first run: its single nightly window becomes
that same window on all seven days, in None mode. Migrating rather than defaulting matters
because the two can differ — a user who had moved the window to 20:00–06:00 would otherwise
silently get 17:00–05:00 back.

### 4.3 The allowed folder

Exactly **one** folder may be allowed, there is **no default**, and the pick is **cleared every
time a session ends**. All three are deliberate: the allowlist is a decision made immediately
before each Folder lock, not a setting that persists and gets reused out of habit.

- Picking is rejected during any active session (the allowlist is frozen at arm time), and in
  None mode no folder can be chosen at all.
- A drive root is rejected — allowing a whole disk is indistinguishable from having no
  restriction, which is the one shape of "allowed folder" that defeats the feature.
- **Empty does not mean unrestricted.** During a session an empty allowlist means *nothing* is
  allowed, and every guard treats it that way. This inverts v1, where an empty list was an
  early-return "no restriction" — getting it backwards would silently disable the folder guards
  on exactly the nights they matter most.

---

## 5. Denylist (kill-on-launch targets)

Stored as a list of process image names (case-insensitive), matched on exact
filename. Ship with sensible defaults; user-editable **only while IDLE**.

Default denylist:
- Browsers: `firefox.exe`, `chrome.exe`, `msedge.exe`, `opera.exe`, `opera_gx.exe`,
  `brave.exe`, `vivaldi.exe`, `iexplore.exe`
- Game platforms: `steam.exe`, `steamwebhelper.exe`, `EpicGamesLauncher.exe`,
  `GalaxyClient.exe` (GOG), `Battle.net.exe`, `Origin.exe`, `EADesktop.exe`,
  `RiotClientServices.exe`, `UbisoftConnect.exe`, `UplayWebCore.exe`
- Chat/feeds (optional, recommend on): `Discord.exe`, `Telegram.exe`, `Slack.exe`

Notes:
- **Web = none** per decision: every browser is on the denylist with no allowlisted
  research browser. Download docs / math videos *before* a session.
- Denylist is a starting set; "Block notifications" / "Session log" were not selected,
  so gaps are found by noticing a distraction stayed open and adding it next IDLE
  window. (Consider adding the log later — it's the cheapest way to tune the list.)
- Guard against killing critical system processes: maintain a hard **never-kill**
  set (`explorer.exe`, `csrss.exe`, `winlogon.exe`, `services.exe`, the Spellbreaker
  binaries themselves, etc.) that overrides any denylist match.

There are three further lists, all frozen at arm time alongside the denylist and all consulted
**only in None mode** (§4.1):

- `TerminalGuiDenylist` — terminal emulators, killed on name alone.
- `TerminalShellDenylist` — shell binaries, killed only with visible-window evidence from the
  tray. `wslservice.exe` is deliberately absent: it is a system service, not something you type
  into, and killing it would break the subsystem itself.
- `NoneModeDenylist` — `Code.exe` by default. VS Code is here rather than on the main denylist
  because it is perfectly fine in Folder mode; in None mode nothing can legitimately be open in
  it, and killing it also closes the integrated-terminal route around the shell block.

---

## 6. Tamper-resistance (matching the chosen "soft friction" level)

In scope for v1:
- **Service self-protection:** set the service's security descriptor (DACL) to deny
  `SERVICE_STOP` / `DELETE` to the Authenticated Users / interactive user, allowing
  only SYSTEM. (`sc sdset`.) Stopping it then requires escalating outside the normal
  session.
- **State + config files** stored under a SYSTEM-owned directory (e.g.
  `C:\ProgramData\Spellbreaker\`) with an ACL granting write only to SYSTEM and
  Administrators-with-elevation — and the frozen snapshot is what's enforced, so even
  editing the live config mid-session does nothing.
- **Auto-restart** recovery so a `taskkill` from an elevated prompt just respawns it.
- **Watchdog (optional):** a second tiny service that restarts the first if it's been
  stopped, and vice-versa — raises friction further. Defer to v1.1 unless wanted.

Explicitly **out of scope** (accepted residual escapes, per soft-friction choice):
- Safe Mode boot (services don't run) — accepted; it's slow and deliberate. Note this is now
  the *only* recovery route during a None window, since even an elevated shell is killed
  (§4.1). Accepted knowingly: there is no break-glass shell, because a remembered exempt path
  is a permanent one-double-click hole in the night lock.
- A second, separate admin account.
- Disk removal / offline edit / OS reinstall.

If any of these residual escapes start getting used impulsively, that's the signal to
graduate to the "give up admin during sessions" or "off-machine unlock" models from
the interview.

---

## 7. Why C# / .NET 8

- First-class Windows Service hosting (`Microsoft.Extensions.Hosting.WindowsServices`).
- Easy process enumeration/termination (`System.Diagnostics.Process`,
  `Process.Kill()`), WMI events later (`System.Management`).
- Service ACLs / recovery via P/Invoke or `sc.exe` shelling.
- WPF or WinForms tray app for the countdown; or WinUI 3 if you want it modern.
- Single self-contained publish (`dotnet publish -r win-x64 --self-contained`) →
  no runtime install needed on the target machine.

Go is a viable alternative (single static binary, `golang.org/x/sys/windows/svc`)
but C# is less friction for the Windows-service + GUI combination.

---

## 8. Suggested project layout

```
oblivion-spellbreaker/
├─ src/
│  ├─ Spellbreaker.Service/      # Windows Service (enforcer)
│  ├─ Spellbreaker.Tray/         # countdown UI / session start
│  └─ Spellbreaker.Core/         # shared: session model, denylist, state I/O
├─ vscode-extension/
│  └─ spellbreaker-guard/        # per-window/per-tab folder enforcement inside VS Code
├─ install/
│  ├─ install.ps1                # register service, set recovery + ACLs, autostart tray
│  └─ uninstall.ps1
└─ SPEC.md
```

State under `C:\ProgramData\Spellbreaker\` (SYSTEM-owned, Users read-only):
`session.json` (the frozen live lock), `config.json` (denylist, terminal lists, allowed folder),
`plan.json` (weekly plan + any staged change), `spellbreaker.log`.

---

## 9. Build order (milestones)

1. **M1 — Core loop, no protection.** Console app that, given a hardcoded denylist
   and a 1-minute timer, kills matching processes until expiry. Proves the mechanism.
2. **M2 — Windows Service.** Move the loop into a LocalSystem service with absolute
   end-time state in `ProgramData`; survives reboot/logout/kill via auto-restart.
3. **M3 — Session control + freeze.** Start-session command; denylist snapshot frozen
   at start; config editable only when IDLE.
4. **M4 — Countdown tray UI.** Always-visible timer; start-session button; no stop.
5. **M5 — Tamper hardening.** Service DACL (`sc sdset`), file ACLs, recovery options,
   never-kill guard list. Optional watchdog.
6. **M6 — Polish.** Duration presets, scheduled blocks, optional block log.
7. **M7 — Modes, weekly plan, terminal block.** `LockMode {Folder, None}`; per-weekday plan
   with the minute-by-minute strictness rule; None-mode terminal + VS Code kill; no default
   allowed folder and clear-on-end; in-tray plan editor; 5-minute advance warning.

---

## 10. Open questions for later

- Add the **block log** after all? It's the cheapest path to a good denylist and you
  declined it; reconsider if gaps annoy you.
- ~~Should there be **scheduled recurring blocks** in addition to manual start?~~
  **Done** — see §4.2. Ships as a full weekly plan (default: every night 17:00–05:00 in None
  mode, enabled), armed by the service as an ordinary no-early-exit session, with a 24h
  anti-impulse delay on any change that weakens any minute of the week. The in-tray editor
  that was the remaining polish item is now built.
- **Max session cap is `360` minutes (6 hours)** (`MAX_SESSION_MINUTES = 360`), raised
  in source now that the tool is trusted. Requests above the cap are *rejected*, not
  clamped. Duration entry is deliberate (typed + confirmed, no remembered default).
  This is settled, not open.
- **A planned mid-lock loosening is not honoured** (§4.2): `None 17:00–22:00` followed by
  `Folder 22:00–02:00` stays None until 02:00, because a lock only tightens. If you find you
  genuinely want staged evenings, that is the one rule to revisit — and it would need a way to
  pick a folder mid-lock, which §4.3 currently forbids.
- **A None-mode-hosted shell on Win11 is caught by killing its terminal, not by name.** If a
  future Windows makes an interactive shell externally distinguishable from a headless one
  (today it is not — see §4.1), the shell rule could catch them directly and would no longer
  depend on the emulator list being complete.
