'use strict';
// EXVS2 Client window for Linux (Electron). Started only by the Client itself (exvs2-client), never by the player:
//   exvs2-client-window --exvs2-url=http://127.0.0.1:PORT/client/shell?to=/ --exvs2-parent=PID --user-data-dir=DIR
// It shows this Client's own loopback web UI and nothing else: every other address opens in the default browser.
// Standard input is a pipe from the Client, one command per line: "show [PATH]" (come forward, go to PATH) and "quit".
// When that pipe closes, or the Client's process is gone, the window quits by itself. Standard output carries
// "nav PATH" lines (the page shown) back to the Client. No Node.js in the page, no preload, no bridges: the web UI talks
// to the Client over plain HTTP, exactly like in a browser.
const { app, BrowserWindow, Menu, shell } = require('electron');
const path = require('path');
const readline = require('readline');

function arg(name) {
  const p = '--' + name + '=';
  const a = process.argv.find((x) => x.startsWith(p));
  return a ? a.slice(p.length) : '';
}

/** The loopback origin of the Client (http://127.0.0.1:PORT or http://localhost:PORT), or null. */
function loopbackOrigin(raw) {
  let u;
  try { u = new URL(raw); } catch (_) { return null; }
  if (u.protocol !== 'http:' || !(u.hostname === '127.0.0.1' || u.hostname === 'localhost') || !u.port) return null;
  return u.origin;
}

const startUrl = arg('exvs2-url');
const origin = loopbackOrigin(startUrl);
const parentPid = parseInt(arg('exvs2-parent'), 10) || 0;

function say(line) { try { process.stdout.write(line + '\n'); } catch (_) { /* the Client is gone */ } }
function warn(line) { try { process.stderr.write(line + '\n'); } catch (_) { } }

if (!origin) {
  warn('exvs2-client-window: started without a loopback --exvs2-url; this window is started by the EXVS2 Client.');
  app.exit(64);
}

/** The path of a page on this Client, or null for anything else. */
function localPath(raw) {
  let u;
  try { u = new URL(raw); } catch (_) { return null; }
  const o = loopbackOrigin(u.href);
  const same = o === origin || (o && new URL(o).port === new URL(origin).port);
  return same ? u.pathname + u.search + u.hash : null;
}

function openOutside(raw) {
  let u;
  try { u = new URL(raw); } catch (_) { return; }
  if (u.protocol === 'http:' || u.protocol === 'https:' || u.protocol === 'mailto:') {
    shell.openExternal(u.href).catch((e) => warn('Could not open the browser: ' + e.message));
  }
}

app.setName('EXVS2 Client');
// One window per profile (the Client starts this with its own profile folder); a second start just brings it forward.
if (origin && !app.requestSingleInstanceLock()) app.exit(0);

let win = null;
let quitting = false;
function quit() { if (quitting) return; quitting = true; app.quit(); }

function show(p) {
  if (!win || win.isDestroyed()) return;
  if (p && p.startsWith('/') && !p.startsWith('//')) {
    const cur = localPath(win.webContents.getURL());
    if (cur !== p) win.loadURL(origin + p);
  }
  if (win.isMinimized()) win.restore();
  win.show();
  win.focus();
}

function createWindow() {
  win = new BrowserWindow({
    title: 'EXVS2 Client',
    width: 1280, height: 860, minWidth: 640, minHeight: 420,
    backgroundColor: '#0b1626',
    show: false,
    autoHideMenuBar: true,
    icon: path.join(__dirname, 'icon.png'),
    webPreferences: {
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: false,
      devTools: process.env.EXVS2_ELECTRON_DEVTOOLS === '1',
    },
  });
  const wc = win.webContents;
  win.once('ready-to-show', () => win.show());
  // Pages of this Client stay here; anything else (help links, GitHub, Discord) goes to the browser.
  wc.on('will-navigate', (e, url) => {
    if (localPath(url) !== null) return;
    e.preventDefault();
    openOutside(url);
  });
  wc.on('will-redirect', (e, url) => {
    if (localPath(url) !== null) return;
    e.preventDefault();
    openOutside(url);
  });
  wc.setWindowOpenHandler(({ url }) => {
    const p = localPath(url);
    if (p !== null) show(p); else openOutside(url);
    return { action: 'deny' };
  });
  const report = (_e, url) => {
    const p = localPath(url);
    if (p && !p.startsWith('/client/shell')) say('nav ' + p);
  };
  wc.on('did-navigate', report);
  wc.on('did-navigate-in-page', report);
  wc.on('page-title-updated', (e) => { e.preventDefault(); win.setTitle('EXVS2 Client'); });
  wc.on('render-process-gone', (_e, d) => {
    warn('The page stopped (' + d.reason + '); reloading.');
    if (!quitting && d.reason !== 'clean-exit') setTimeout(() => { if (win && !win.isDestroyed()) wc.reload(); }, 500);
  });
  wc.on('before-input-event', (e, input) => {
    if (input.type !== 'keyDown') return;
    const ctrl = input.control || input.meta;
    const k = input.key;
    if (k === 'F5' || (ctrl && (k === 'r' || k === 'R'))) { e.preventDefault(); wc.reload(); }
    else if (input.alt && k === 'ArrowLeft' && wc.navigationHistory.canGoBack()) { e.preventDefault(); wc.navigationHistory.goBack(); }
    else if (ctrl && (k === '=' || k === '+')) { e.preventDefault(); wc.setZoomLevel(Math.min(wc.getZoomLevel() + 0.5, 4)); }
    else if (ctrl && k === '-') { e.preventDefault(); wc.setZoomLevel(Math.max(wc.getZoomLevel() - 0.5, -3)); }
    else if (ctrl && k === '0') { e.preventDefault(); wc.setZoomLevel(0); }
    else if (ctrl && input.shift && (k === 'I' || k === 'i') && process.env.EXVS2_ELECTRON_DEVTOOLS === '1') { wc.toggleDevTools(); }
  });
  win.on('closed', () => { win = null; });
  win.loadURL(startUrl);
}

function watchClient() {
  // Commands from the Client; the end of the pipe means the Client is gone (quit, update restart, crash).
  if (!process.stdin.isTTY) {
    const rl = readline.createInterface({ input: process.stdin, terminal: false });
    rl.on('line', (line) => {
      const t = line.trim();
      if (t === 'quit') quit();
      else if (t === 'show') show('');
      else if (t.startsWith('show ')) show(t.slice(5).trim());
    });
    rl.on('close', quit);
    process.stdin.on('error', quit);
  }
  // Second guard: the Client's process id (a pipe can be inherited by a stray child).
  if (parentPid > 1) {
    setInterval(() => {
      try { process.kill(parentPid, 0); } catch (e) { if (e.code === 'ESRCH') quit(); }
    }, 1500).unref();
  }
}

if (origin) {
  Menu.setApplicationMenu(null);
  app.on('second-instance', () => show(''));
  app.on('web-contents-created', (_e, contents) => {
    // No <webview> tags and no extra windows, ever.
    contents.on('will-attach-webview', (e) => e.preventDefault());
  });
  app.whenReady().then(() => {
    const ses = require('electron').session.defaultSession;
    const allowed = new Set(['clipboard-sanitized-write', 'clipboard-read', 'fullscreen']);
    ses.setPermissionRequestHandler((wc, perm, cb, details) => cb(allowed.has(perm) && localPath(details.requestingUrl || wc.getURL()) !== null));
    ses.setPermissionCheckHandler((_wc, perm, reqOrigin) => allowed.has(perm) && localPath(reqOrigin || '') !== null);
    watchClient();
    createWindow();
  });
  app.on('window-all-closed', quit);
  process.on('SIGTERM', quit);
  process.on('SIGINT', quit);
}
