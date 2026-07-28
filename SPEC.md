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

- **Start:** user requests a session of N minutes. **N must satisfy
  `1 <= N <= MAX_SESSION_MINUTES` (currently `360`).** A request above the cap is
  rejected, not clamped — so a fat-fingered `6000` fails loudly rather than locking
  you in. Service records `endTime = now + N`, snapshots (freezes) the current
  denylist + settings, transitions to LOCKED.
- **Deliberate entry:** the duration must be entered explicitly each time — no
  one-click "start" with a remembered default, no scroll-wheel that can overshoot.
  Type the number, see it echoed back, then confirm. Entry is deliberate by design.
- **Locked:** denylist enforced; config frozen; **no early-exit path exists in the
  software.** No pause, no password, no "are you sure" override.
- **Expire:** when `now >= endTime`, service unfreezes config, returns to IDLE,
  fires a "session complete" notification.
- **Reboot/logout during lock:** session persists (end-time is wall-clock absolute);
  service resumes enforcement on next start.

### 4.1 Scheduled nightly windows

In addition to manual start, the service enforces a **recurring nightly window** (default
**17:00–05:00 local**, enabled by default). The window *arms* an ordinary session — it is
not a separate enforcement path:

- Each tick, if the wall clock is inside the active window and nothing is already locked,
  the service **arms a session** whose `endTime` is the window's concrete end (an absolute
  UTC instant) and freezes the denylist at that moment. From there it is indistinguishable
  from a manual lock: **no early exit, frozen config, reboot-resume.** Disabling the
  schedule mid-window therefore cannot cut the night short.
- If a manual session is already running when the window opens, the window only **extends**
  its end-time to cover the window — it never shortens a lock.
- The window is expressed in **local** time and may **wrap midnight**; because it exceeds
  the manual `MAX_SESSION_MINUTES` cap (8h > 6h), the scheduler writes state directly
  rather than going through the capped manual-start path. The cap still guards *typed*
  entry — it is a fat-finger guard, not a ceiling on deliberate schedules.

**Anti-impulse change control (mirrors the lock itself).** The schedule lives in the
SYSTEM-owned, ACL-locked data dir (`schedule.json`, Users read-only), so the interactive
user cannot edit it directly. Changes go through the service, which applies one rule:
*you can add enforcement now, but only remove it on a delay.*

- **Enabling** a disabled schedule takes effect **immediately** (strictly more enforcement).
- **Disabling, narrowing, or shifting** an enabled schedule is **staged** and only takes
  effect after `SCHEDULE_CHANGE_DELAY_HOURS` (currently **24h**) — and never affects a
  window already armed for that night. So you cannot switch the block off at 21:59 to dodge
  tonight; the earliest a disable can bite is the *next* night, decided a day ahead.
- Residual escapes are unchanged from §6 (elevated edit of the SYSTEM-owned file, Safe Mode,
  second admin account) — deliberately high-friction.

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
- Safe Mode boot (services don't run) — accepted; it's slow and deliberate.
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
├─ install/
│  ├─ install.ps1                # register service, set recovery + ACLs, autostart tray
│  └─ uninstall.ps1
└─ SPEC.md
```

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
6. **M6 — Polish.** Duration presets, scheduled blocks (future), optional block log.

---

## 10. Open questions for later

- Add the **block log** after all? It's the cheapest path to a good denylist and you
  declined it; reconsider if gaps annoy you.
- ~~Should there be **scheduled recurring blocks** in addition to manual start?~~
  **Done** — see §4.1. Ships as a nightly window (default 17:00–05:00, enabled), armed by
  the service as an ordinary no-early-exit session, with a 24h anti-impulse delay on any
  change that would weaken it. Remaining polish: an in-tray schedule *editor* (today the
  schedule is viewable in the tray and settable via the `SCHED` pipe command).
- **Max session cap is `360` minutes (6 hours)** (`MAX_SESSION_MINUTES = 360`), raised
  in source now that the tool is trusted. Requests above the cap are *rejected*, not
  clamped. Duration entry is deliberate (typed + confirmed, no remembered default).
  This is settled, not open.
```
