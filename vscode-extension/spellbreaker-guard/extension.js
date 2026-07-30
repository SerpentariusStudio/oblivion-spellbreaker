'use strict';

// Enforces, from inside VS Code, that only Spellbreaker.Core's frozen
// VsCodeAllowedRoots are open during an active session: closes the whole window if its
// workspace root is outside those roots, and closes individual tabs (e.g. opened via
// Ctrl+P from elsewhere) that point outside them. Backed by a heartbeat file the
// service-side VsCodeGuardWatchdog watches — if this extension stops pinging, the service
// kills the window as a fallback, so disabling this extension doesn't cleanly escape it.
// The ping runs unconditionally, session or not: it answers "is the guard loaded", not
// "is it busy" — see activate().
//
// Paths and JSON shapes below mirror Spellbreaker.Core.Constants / SessionState.cs —
// keep the two in sync if either changes.

const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

const SESSION_FILE = 'C:\\ProgramData\\Spellbreaker\\session.json';
const HEARTBEAT_DIR = path.join(process.env.LOCALAPPDATA || '', 'Spellbreaker');
const HEARTBEAT_FILE = path.join(HEARTBEAT_DIR, 'vscode-heartbeat.json');
const TICK_MS = 1000;

/** Reads session.json; returns null when idle (missing/unreadable/inactive/expired). */
function readActiveSession() {
  try {
    const state = JSON.parse(fs.readFileSync(SESSION_FILE, 'utf8'));
    if (!state.Active) return null;
    if (state.EndUtc && new Date(state.EndUtc).getTime() <= Date.now()) return null;
    return state;
  } catch {
    return null;
  }
}

/** Mirrors Spellbreaker.Core.PathRules.IsUnder. */
function isUnder(filePath, roots) {
  if (!filePath) return false;
  const normalized = path.normalize(filePath).replace(/[\\/]+$/, '').toLowerCase();
  return roots.some((root) => {
    const r = path.normalize(root).replace(/[\\/]+$/, '').toLowerCase();
    return normalized === r || normalized.startsWith(r + path.sep);
  });
}

function writeHeartbeat() {
  try {
    fs.mkdirSync(HEARTBEAT_DIR, { recursive: true });
    const tmp = `${HEARTBEAT_FILE}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify({ lastSeenUtc: new Date().toISOString() }));
    fs.renameSync(tmp, HEARTBEAT_FILE);
  } catch {
    // Best-effort. If this keeps failing, the service-side watchdog eventually closes
    // VS Code — the intended fallback, not something to work around here.
  }
}

/** Real filesystem path(s) backing a tab, or [] for tabs with no file (e.g. Settings UI). */
function tabFsPaths(tab) {
  const input = tab.input;
  if (input instanceof vscode.TabInputText) return [input.uri.fsPath];
  if (input instanceof vscode.TabInputTextDiff) return [input.original.fsPath, input.modified.fsPath];
  if (input instanceof vscode.TabInputNotebook) return [input.uri.fsPath];
  return [];
}

async function enforce() {
  const session = readActiveSession();
  if (!session) return; // no active session — zero restriction

  // An empty root list is NOT "no restriction" — it is none mode, where nothing is allowed
  // open. (The service also kills Code.exe outright in none mode, so in practice this closes
  // windows during the moment before that lands; the old early-return here would have made the
  // guard silently permissive on exactly the nights it matters most.)
  const roots = session.FrozenVsCodeAllowedRoots || [];
  if (roots.length === 0) {
    // Close unconditionally, not via the checks below: a window with no workspace folder open
    // passes `folders.some(...)` vacuously, so it would otherwise survive none mode indefinitely
    // and remain a usable editor.
    await vscode.commands.executeCommand('workbench.action.closeWindow');
    return;
  }

  const folders = vscode.workspace.workspaceFolders || [];
  const rootOutOfBounds = folders.some((f) => !isUnder(f.uri.fsPath, roots));
  if (rootOutOfBounds) {
    await vscode.commands.executeCommand('workbench.action.closeWindow');
    return;
  }

  for (const group of vscode.window.tabGroups.all) {
    for (const tab of group.tabs) {
      const paths = tabFsPaths(tab);
      if (paths.length > 0 && paths.some((p) => !isUnder(p, roots))) {
        try {
          await vscode.window.tabGroups.close(tab);
        } catch {
          // Already closed by the user in the meantime — fine.
        }
      }
    }
  }
}

function activate(context) {
  // Liveness ping on its own timer, deliberately independent of enforce(). Two reasons, both
  // of which cost VS Code windows before this was split out:
  //   1. enforce() returns early when no session is active, so pinging from inside it let the
  //      heartbeat rot while idle — it was then already stale the moment a session started.
  //   2. enforce() awaits VS Code commands that can take a while; liveness must not queue
  //      behind enforcement work.
  // Mirrors the tray's separate heartbeat thread (Spellbreaker.Tray/GuardLoop.cs).
  const heartbeat = setInterval(writeHeartbeat, TICK_MS);
  context.subscriptions.push({ dispose: () => clearInterval(heartbeat) });
  writeHeartbeat();

  const interval = setInterval(() => {
    enforce().catch(() => {});
  }, TICK_MS);
  context.subscriptions.push({ dispose: () => clearInterval(interval) });
  context.subscriptions.push(vscode.window.tabGroups.onDidChangeTabs(() => enforce().catch(() => {})));

  enforce().catch(() => {});
}

function deactivate() {}

module.exports = { activate, deactivate };
