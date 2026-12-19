// Puente entre xterm.js y la app (WebView2).
// Mensajes hacia la app:  ready | input | resize | copy | paste | link | cwd | title | focused
// Mensajes desde la app:  data | paste | focus | fontSize | options
(() => {
  'use strict';

  const host = window.chrome.webview;
  const post = (msg) => host.postMessage(msg);

  // Temas de colores (Opciones → Terminal). Los fondos se repiten en TerminalView.cs.
  const THEMES = {
    melon: {
      background: '#1e1e1e', foreground: '#e6e6e6', cursor: '#7cc36e', cursorAccent: '#1e1e1e', selectionBackground: '#3a5a36',
      black: '#1e1e1e', brightBlack: '#666666', red: '#f14c4c', brightRed: '#f66b6b', green: '#7cc36e', brightGreen: '#9be08c',
      yellow: '#e5c07b', brightYellow: '#f0d595', blue: '#569cd6', brightBlue: '#7ab6e8', magenta: '#c678dd', brightMagenta: '#d896ea',
      cyan: '#4ec9b0', brightCyan: '#6fdcc6', white: '#d4d4d4', brightWhite: '#ffffff',
    },
    clasico: {
      background: '#000000', foreground: '#c0c0c0', cursor: '#c0c0c0', cursorAccent: '#000000', selectionBackground: '#44475a',
      black: '#000000', brightBlack: '#808080', red: '#c50f1f', brightRed: '#e74856', green: '#13a10e', brightGreen: '#16c60c',
      yellow: '#c19c00', brightYellow: '#f9f1a5', blue: '#0037da', brightBlue: '#3b78ff', magenta: '#881798', brightMagenta: '#b4009e',
      cyan: '#3a96dd', brightCyan: '#61d6d6', white: '#cccccc', brightWhite: '#f2f2f2',
    },
    solarized: {
      background: '#002b36', foreground: '#93a1a1', cursor: '#93a1a1', cursorAccent: '#002b36', selectionBackground: '#073642',
      black: '#073642', brightBlack: '#586e75', red: '#dc322f', brightRed: '#cb4b16', green: '#859900', brightGreen: '#93a1a1',
      yellow: '#b58900', brightYellow: '#839496', blue: '#268bd2', brightBlue: '#839496', magenta: '#d33682', brightMagenta: '#6c71c4',
      cyan: '#2aa198', brightCyan: '#93a1a1', white: '#eee8d5', brightWhite: '#fdf6e3',
    },
    monokai: {
      background: '#272822', foreground: '#f8f8f2', cursor: '#f8f8f0', cursorAccent: '#272822', selectionBackground: '#49483e',
      black: '#272822', brightBlack: '#75715e', red: '#f92672', brightRed: '#f92672', green: '#a6e22e', brightGreen: '#a6e22e',
      yellow: '#f4bf75', brightYellow: '#e6db74', blue: '#66d9ef', brightBlue: '#66d9ef', magenta: '#ae81ff', brightMagenta: '#ae81ff',
      cyan: '#a1efe4', brightCyan: '#a1efe4', white: '#f8f8f2', brightWhite: '#f9f8f5',
    },
    claro: {
      background: '#fafafa', foreground: '#383a42', cursor: '#526fff', cursorAccent: '#fafafa', selectionBackground: '#d7dfff',
      black: '#383a42', brightBlack: '#a0a1a7', red: '#e45649', brightRed: '#ca1243', green: '#50a14f', brightGreen: '#3f8f3e',
      yellow: '#c18401', brightYellow: '#986801', blue: '#4078f2', brightBlue: '#2c64d6', magenta: '#a626a4', brightMagenta: '#8a1f88',
      cyan: '#0184bc', brightCyan: '#0f7a9e', white: '#e5e5e6', brightWhite: '#ffffff',
    },
  };

  let defaultFont = 14;          // tamaño de Opciones (Ctrl+0 vuelve a éste)
  let fontSize = defaultFont;
  let copyOnSelect = true;
  let rightClickPaste = true;

  const term = new Terminal({
    fontFamily: "'Cascadia Mono', 'Cascadia Code', Consolas, 'Courier New', monospace",
    fontSize,
    cursorBlink: true,
    scrollback: 20000,
    allowProposedApi: true,
    rightClickSelectsWord: false,
    theme: THEMES.melon,
  });

  const fit = new FitAddon.FitAddon();
  const serializer = new SerializeAddon.SerializeAddon();
  term.loadAddon(fit);
  term.loadAddon(serializer);
  // Ctrl+click abre el link en el navegador
  term.loadAddon(new WebLinksAddon.WebLinksAddon((e, uri) => {
    if (e.ctrlKey) post({ t: 'link', d: uri });
  }));

  const el = document.getElementById('term');
  term.open(el);

  const doFit = () => { try { fit.fit(); } catch { /* sin tamaño todavía */ } };
  doFit();
  new ResizeObserver(doFit).observe(el);

  term.onResize(({ cols, rows }) => post({ t: 'resize', cols, rows }));
  term.onData((d) => post({ t: 'input', d }));
  term.onBinary((d) => post({ t: 'input', d, bin: true }));

  // Carpeta actual de la shell, para que el panel de archivos la siga:
  // OSC 7 (file://host/ruta) o el título "usuario@host: ~/ruta" del bash de Debian/Ubuntu.
  term.parser.registerOscHandler(7, (data) => { post({ t: 'cwd', d: data }); return true; });
  term.onTitleChange((title) => post({ t: 'title', d: title }));

  // Avisar a la app qué terminal tiene el foco (pestañas divididas: panel activo).
  const focused = () => post({ t: 'focused' });
  term.textarea.addEventListener('focus', focused);
  window.addEventListener('focus', focused);
  document.addEventListener('pointerdown', focused, true);

  // --- Estilo MobaXterm: seleccionar copia, click derecho pega ---
  const toast = document.getElementById('toast');
  let toastTimer = 0;
  const showToast = (text) => {
    toast.textContent = text;
    toast.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toast.classList.remove('show'), 900);
  };

  const copySelection = () => {
    if (!term.hasSelection()) return;
    const text = term.getSelection();
    if (text) { post({ t: 'copy', d: text }); showToast('Copiado'); }
  };

  // El arrastre empieza en la terminal pero puede terminar afuera (pasarse del borde al subir o bajar):
  // por eso el fin se escucha en toda la ventana y no sólo en la terminal.
  let selecting = false;
  const endSelect = () => {
    if (!selecting) return;
    selecting = false;
    if (copyOnSelect) setTimeout(copySelection, 0); // después de que xterm cierre la selección
  };
  el.addEventListener('mousedown', (e) => { if (e.button === 0) selecting = true; }, true);
  window.addEventListener('mouseup', (e) => { if (e.button === 0) endSelect(); }, true);
  // Si se suelta fuera de la ventana de Melon, el mouseup no llega: se nota al volver sin el botón apretado.
  window.addEventListener('mousemove', (e) => { if (selecting && (e.buttons & 1) === 0) endSelect(); }, true);
  window.addEventListener('blur', endSelect);

  document.addEventListener('contextmenu', (e) => {
    e.preventDefault();
    if (rightClickPaste) post({ t: 'paste' });
  });

  // --- Zoom de fuente ---
  const setFont = (size, silent = false) => {
    fontSize = Math.max(8, Math.min(32, size));
    term.options.fontSize = fontSize;
    doFit();
    if (!silent) showToast(`Fuente ${fontSize}px`);
  };

  el.addEventListener('wheel', (e) => {
    if (!e.ctrlKey) return;
    e.preventDefault();
    setFont(fontSize + (e.deltaY < 0 ? 1 : -1));
  }, { passive: false, capture: true });

  term.attachCustomKeyEventHandler((e) => {
    if (e.type !== 'keydown') return true;
    const k = e.code;
    if (e.ctrlKey && e.shiftKey && k === 'KeyC') { copySelection(); return false; }
    if (e.ctrlKey && e.shiftKey && k === 'Space') { post({ t: 'commands' }); return false; }
    if ((e.ctrlKey && e.shiftKey && k === 'KeyV') || (e.shiftKey && !e.ctrlKey && k === 'Insert')) {
      post({ t: 'paste' });
      return false;
    }
    if (e.ctrlKey && !e.shiftKey && (k === 'Equal' || k === 'NumpadAdd')) { setFont(fontSize + 1); return false; }
    if (e.ctrlKey && !e.shiftKey && (k === 'Minus' || k === 'NumpadSubtract')) { setFont(fontSize - 1); return false; }
    if (e.ctrlKey && !e.shiftKey && (k === 'Digit0' || k === 'Numpad0')) { setFont(defaultFont); return false; }
    return true;
  });

  // --- Mensajes desde la app ---
  host.addEventListener('message', (e) => {
    const m = e.data;
    switch (m.t) {
      case 'data': term.write(m.d); break;
      case 'paste': term.paste(m.d); term.focus(); break;
      case 'focus': term.focus(); break;
      case 'fontSize': setFont(m.d, true); break; // restaurar al mover de ventana: sin aviso
      case 'options': applyOptions(m.d); break;
      case 'highlight': setHighlight(m.d); break;
    }
  });

  // --- Resaltar palabras (Opciones → Terminal) ---
  // Se pinta con decoraciones de xterm.js: lo que manda el servidor no se toca (ni el registro, ni copiar).
  // Sólo se decoran las filas visibles; al cambiar una fila o al desplazarse se vuelven a revisar.
  let hlRules = [];
  const hlLive = new Map();   // marker.id → { marker, text, decos, buffer }
  let hlQueued = false;
  let lightTheme = false;

  function setHighlight(d) {
    hlRules = [];
    if (d && d.on) {
      for (const r of d.rules || []) {
        try {
          const re = new RegExp(r.src, 'g' + (r.flags || ''));
          hlRules.push({ re, color: r.color, bg: !!r.bg });
        } catch { /* expresión que JavaScript no acepta: se ignora */ }
      }
    }
    hlClear();
    hlScan();
  }

  function hlDrop(e) {
    for (const d of e.decos) d.dispose();
    e.marker.dispose();
  }

  function hlClear() {
    for (const e of hlLive.values()) hlDrop(e);
    hlLive.clear();
  }

  // En el tema claro, los colores pensados para fondo oscuro se oscurecen para que se lean.
  function shade(hex) {
    if (!lightTheme) return hex;
    const n = parseInt(hex.slice(1), 16);
    const f = (v) => Math.round(v * 0.6).toString(16).padStart(2, '0');
    return '#' + f(n >> 16) + f((n >> 8) & 255) + f(n & 255);
  }

  // Texto de una fila y la columna de cada carácter (los caracteres anchos ocupan dos columnas).
  function rowText(line) {
    let text = '';
    const start = [], end = [];
    const c = line.getCell(0);
    for (let x = 0; x < line.length; x++) {
      const cl = line.getCell(x, c);
      if (!cl) break;
      const w = cl.getWidth();
      if (w === 0) continue;
      const ch = cl.getChars() || ' ';
      for (let i = 0; i < ch.length; i++) { start.push(x); end.push(x + w); }
      text += ch;
    }
    return { text, start, end };
  }

  function hlMatches(r) {
    const out = [];
    const taken = [];
    for (const rule of hlRules) {
      rule.re.lastIndex = 0;
      let m, guard = 0;
      while ((m = rule.re.exec(r.text)) && guard++ < 200) {
        if (m[0].length === 0) { rule.re.lastIndex++; continue; }
        const a = m.index, b = m.index + m[0].length;
        if (r.text.slice(a, b).trim() === '') continue;
        if (taken.some(([s, t]) => a < t && b > s)) continue; // ya lo pintó una regla anterior
        taken.push([a, b]);
        const x = r.start[a];
        out.push({ x, w: r.end[b - 1] - x, rule });
      }
    }
    return out;
  }

  function hlScan() {
    hlQueued = false;
    const buf = term.buffer.active;
    const top = buf.viewportY, bottom = top + term.rows - 1;
    const byLine = new Map();
    for (const [id, e] of hlLive) {
      const ln = e.marker.line;
      if (e.marker.isDisposed || ln < top || ln > bottom || e.buffer !== buf.type || byLine.has(ln)) {
        hlDrop(e);
        hlLive.delete(id);
      } else byLine.set(ln, e);
    }
    if (hlRules.length === 0) return;
    const cursorAbs = buf.baseY + buf.cursorY;
    for (let y = top; y <= bottom; y++) {
      const line = buf.getLine(y);
      if (!line) continue;
      const r = rowText(line);
      const e = byLine.get(y);
      if (e && e.text === r.text) continue;
      if (e) { hlDrop(e); hlLive.delete(e.marker.id); }
      const found = hlMatches(r);
      if (found.length === 0) continue;
      const marker = term.registerMarker(y - cursorAbs);
      if (!marker) continue;
      const decos = [];
      for (const f of found) {
        const color = shade(f.rule.color);
        const d = term.registerDecoration(f.rule.bg
          ? { marker, x: f.x, width: f.w, backgroundColor: color, foregroundColor: lightTheme ? '#ffffff' : '#1e1e1e', layer: 'bottom' }
          : { marker, x: f.x, width: f.w, foregroundColor: color, layer: 'bottom' });
        if (d) decos.push(d);
      }
      const entry = { marker, text: r.text, decos, buffer: buf.type, words: found.map((f) => lineSlice(line, f)) };
      hlLive.set(marker.id, entry);
      marker.onDispose(() => {
        if (hlLive.get(marker.id) === entry) { for (const d of decos) d.dispose(); hlLive.delete(marker.id); }
      });
    }
  }

  function lineSlice(line, f) { return line.translateToString(false, f.x, f.x + f.w); }

  const hlQueue = () => { if (!hlQueued && hlRules.length) { hlQueued = true; requestAnimationFrame(hlScan); } };
  term.onWriteParsed(() => { if (hlRules.length) hlScan(); });
  term.onRender(hlQueue);
  term.onScroll(hlQueue);

  // Para las pruebas: qué se está resaltando en pantalla.
  window.melonHighlights = () => [...hlLive.values()].flatMap((e) => e.words);

  // Opciones → Terminal (al abrir y cada vez que se cambian).
  function applyOptions(o) {
    const family = (o.font ? `'${o.font}', ` : '') + "'Cascadia Mono', Consolas, 'Courier New', monospace";
    term.options.fontFamily = family;
    term.options.theme = THEMES[o.theme] || THEMES.melon;
    term.options.cursorStyle = o.cursorStyle || 'block';
    term.options.cursorBlink = o.cursorBlink !== false;
    term.options.scrollback = Math.max(500, Math.min(200000, o.scrollback || 20000));
    copyOnSelect = o.copyOnSelect !== false;
    rightClickPaste = o.rightClickPaste !== false;
    document.body.style.background = term.options.theme.background;
    const bgNum = parseInt(term.options.theme.background.slice(1), 16);
    const isLight = ((bgNum >> 16) + ((bgNum >> 8) & 255) + (bgNum & 255)) > 384;
    if (isLight !== lightTheme) { lightTheme = isLight; hlClear(); hlScan(); }
    defaultFont = Math.max(8, Math.min(32, o.fontSize || 14));
    setFont(defaultFont, true);
  }

  // Para mover la terminal a otra ventana sin perder lo que había en pantalla.
  window.melonSerialize = () => serializer.serialize({ scrollback: 5000 });
  window.melonFontSize = () => fontSize;

  post({ t: 'ready', cols: term.cols, rows: term.rows });
  term.focus();
})();
