<?php
// Página del link "olvidé mi contraseña". La contraseña nueva se procesa en el navegador
// (PBKDF2 con WebCrypto): al servidor sólo le llega la clave de acceso derivada, igual que desde Melon.
header('Content-Type: text/html; charset=utf-8');
header('Referrer-Policy: no-referrer');
header("Content-Security-Policy: default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'");
header('X-Content-Type-Options: nosniff');
?><!doctype html>
<html lang="es">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<title>Melon · Nueva contraseña</title>
<style>
  :root { --bg:#1e1e1e; --panel:#252526; --line:#3f3f46; --fg:#e6e6e6; --dim:#9a9a9a; --accent:#7cc36e; --accentDark:#2f4a2b; --err:#f14c4c; }
  * { box-sizing: border-box; }
  body { margin:0; min-height:100vh; display:grid; place-items:center; background:var(--bg); color:var(--fg);
         font: 15px/1.5 "Segoe UI", system-ui, sans-serif; padding:16px; }
  main { width:100%; max-width:420px; background:var(--panel); border:1px solid var(--line); border-radius:8px; padding:28px; }
  h1 { font-size:20px; margin:0 0 6px; } h1 span { color:var(--accent); }
  p { color:var(--dim); margin:0 0 18px; }
  label { display:block; font-size:13px; color:var(--dim); margin:14px 0 4px; }
  input { width:100%; padding:9px 10px; background:#2d2d30; color:var(--fg); border:1px solid var(--line); border-radius:4px; font:inherit; }
  input:focus { outline:none; border-color:var(--accent); }
  button { margin-top:20px; width:100%; padding:10px; background:var(--accentDark); color:var(--fg); border:1px solid var(--accent);
           border-radius:4px; font:inherit; cursor:pointer; }
  button:disabled { opacity:.5; cursor:default; }
  .msg { margin-top:16px; font-size:14px; } .err { color:var(--err); } .ok { color:var(--accent); }
</style>
</head>
<body>
<main>
  <h1><span>Melon</span> · Nueva contraseña</h1>
  <div id="form">
    <p>Elegí una contraseña nueva para tu cuenta. Tus sesiones siguen guardadas: después abrí Melon en una PC donde ya tengas la cuenta iniciada y te va a pedir esta contraseña nueva.</p>
    <label for="p1">Contraseña nueva (mínimo 10 caracteres)</label>
    <input id="p1" type="password" autocomplete="new-password" autofocus>
    <label for="p2">Repetila</label>
    <input id="p2" type="password" autocomplete="new-password">
    <button id="go">Guardar contraseña</button>
  </div>
  <div id="msg" class="msg"></div>
</main>
<script>
(() => {
  'use strict';
  const ITERATIONS = 600000;
  const $ = (id) => document.getElementById(id);
  const token = location.hash.replace(/^#/, '');
  const show = (text, cls) => { $('msg').textContent = text; $('msg').className = 'msg ' + cls; };
  if (!/^[0-9a-f]{64}$/.test(token)) {
    $('form').hidden = true;
    show('El link no es válido. Pedí uno nuevo desde Melon (Cuenta → Olvidé mi contraseña).', 'err');
    return;
  }
  history.replaceState(null, '', location.pathname); // sacar el token de la barra de direcciones

  const b64 = (buf) => btoa(String.fromCharCode(...new Uint8Array(buf)));
  const enc = new TextEncoder();

  // Mismo esquema que Melon: PBKDF2-SHA256 → clave maestra; HMAC(maestra, "melon-auth-v1") = clave de acceso.
  async function deriveAuth(password, salt, iterations) {
    const base = await crypto.subtle.importKey('raw', enc.encode(password.normalize('NFC')), 'PBKDF2', false, ['deriveBits']);
    const master = await crypto.subtle.deriveBits({ name: 'PBKDF2', hash: 'SHA-256', salt, iterations }, base, 256);
    const hk = await crypto.subtle.importKey('raw', master, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
    return crypto.subtle.sign('HMAC', hk, enc.encode('melon-auth-v1'));
  }

  $('go').addEventListener('click', async () => {
    const p1 = $('p1').value, p2 = $('p2').value;
    if (p1.length < 10) return show('La contraseña tiene que tener al menos 10 caracteres.', 'err');
    if (p1 !== p2) return show('Las dos contraseñas no coinciden.', 'err');
    $('go').disabled = true;
    show('Procesando…', '');
    try {
      const salt = crypto.getRandomValues(new Uint8Array(16));
      const auth = await deriveAuth(p1, salt, ITERATIONS);
      const r = await fetch('api.php?a=reset', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token, auth: b64(auth), salt: b64(salt), iterations: ITERATIONS }),
      });
      const j = await r.json();
      if (!j.ok) { $('go').disabled = false; return show(j.message || 'No se pudo cambiar la contraseña.', 'err'); }
      $('form').hidden = true;
      show('Listo. Abrí Melon en una PC donde tengas la cuenta iniciada: te va a pedir la contraseña nueva y tus sesiones siguen como estaban.', 'ok');
    } catch (e) {
      $('go').disabled = false;
      show('No se pudo conectar con el servidor. Probá de nuevo.', 'err');
    }
  });
})();
</script>
</body>
</html>
