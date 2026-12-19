// Puente entre noVNC y la app (WebView2).
// Mensajes hacia la app:  ready | connected | name | credentials | securityfailure | disconnected | clipboard | focused
// Mensajes desde la app:  connect | credentials | cad | key | viewOnly | scale | quality | paste | focus | disconnect
import RFB from './novnc/core/rfb.js';

const host = window.chrome.webview;
const post = (msg) => host.postMessage(msg);
const screen = document.getElementById('screen');

let rfb = null;
let scale = 'fit';

// Teclas especiales (keysym X11).
const KEYS = {
  win: 0xffeb,        // Super_L
  tab: 0xff09,
  esc: 0xff1b,
  alt: 0xffe9,
  ctrl: 0xffe3,
  shift: 0xffe1,
  f: (n) => 0xffbe + n - 1,
};

function applyScale() {
  if (!rfb) return;
  rfb.scaleViewport = scale === 'fit';
  rfb.resizeSession = scale === 'remote';
  rfb.clipViewport = false;
  screen.classList.toggle('real', scale === 'real');
}

function connect(m) {
  if (rfb) { try { rfb.disconnect(); } catch { } rfb = null; }
  screen.innerHTML = '';
  window.melonLastError = null;
  scale = m.scale || 'fit';
  const creds = {};
  if (m.username) creds.username = m.username;
  if (m.password != null) creds.password = m.password;
  rfb = new RFB(screen, m.url, { credentials: creds, shared: m.shared !== false });
  rfb.background = '#1e1e1e';
  rfb.viewOnly = !!m.viewOnly;
  rfb.focusOnClick = true;
  if (m.quality != null) rfb.qualityLevel = m.quality;
  if (m.compression != null) rfb.compressionLevel = m.compression;
  applyScale();

  const self = rfb;
  rfb.addEventListener('connect', () => { if (self === rfb) { post({ t: 'connected' }); rfb.focus(); } });
  rfb.addEventListener('disconnect', (e) => { if (self === rfb) { rfb = null; post({ t: 'disconnected', clean: !!e.detail.clean, error: window.melonLastError || '' }); } });
  rfb.addEventListener('credentialsrequired', (e) => post({ t: 'credentials', types: e.detail.types }));
  rfb.addEventListener('securityfailure', (e) => post({ t: 'securityfailure', status: e.detail.status, reason: e.detail.reason || '' }));
  rfb.addEventListener('clipboard', (e) => post({ t: 'clipboard', d: e.detail.text }));
  rfb.addEventListener('desktopname', (e) => post({ t: 'name', d: e.detail.name }));
  // Servidores con cifrado RSA-AES (RealVNC): Melon verifica la huella de la clave como con SSH.
  rfb.addEventListener('serververification', (e) => {
    const key = e.detail.publickey;
    let bin = '';
    for (let i = 0; i < key.length; i++) bin += String.fromCharCode(key[i]);
    post({ t: 'verify', type: String(e.detail.type || 'RSA'), key: btoa(bin) });
  });
}

function sendCombo(keys) {
  if (!rfb) return;
  for (const k of keys) rfb.sendKey(k, null, true);
  for (const k of [...keys].reverse()) rfb.sendKey(k, null, false);
}

host.addEventListener('message', (ev) => {
  const m = ev.data;
  switch (m.t) {
    case 'connect': connect(m); break;
    case 'credentials':
      if (rfb) rfb.sendCredentials({ username: m.username || '', password: m.password || '', target: '' });
      break;
    case 'cad': if (rfb) rfb.sendCtrlAltDel(); break;
    case 'key':
      if (m.d === 'win') sendCombo([KEYS.win]);
      else if (m.d === 'alttab') sendCombo([KEYS.alt, KEYS.tab]);
      else if (m.d === 'ctrlesc') sendCombo([KEYS.ctrl, KEYS.esc]);
      else if (m.d === 'altf4') sendCombo([KEYS.alt, KEYS.f(4)]);
      break;
    case 'viewOnly': if (rfb) rfb.viewOnly = !!m.v; break;
    case 'scale': scale = m.v; applyScale(); break;
    case 'quality': if (rfb) rfb.qualityLevel = m.v; break;
    case 'paste': if (rfb && typeof m.d === 'string') rfb.clipboardPasteFrom(m.d); break;
    case 'focus': if (rfb) rfb.focus(); break;
    case 'disconnect': if (rfb) rfb.disconnect(); break;
    case 'approve': if (rfb) rfb.approveServer(); break;
  }
});

// Panel activo al dividir.
window.addEventListener('focus', () => post({ t: 'focused' }));
document.addEventListener('pointerdown', () => post({ t: 'focused' }), true);
// Sin menú contextual del navegador.
document.addEventListener('contextmenu', (e) => e.preventDefault());

post({ t: 'ready' });
