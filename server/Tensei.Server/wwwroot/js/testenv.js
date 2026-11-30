// /test (placement grid, run requests) and /test/runs/{id} (canvas replay of the fallback frames). No inline script (CSP).
(() => {
  const $ = (id) => document.getElementById(id);
  const CODES = { '#': 'c-wall', '~': 'c-ring', '=': 'c-path', 'E': 'c-entrance', 'T': 'c-temple' };

  // ---------------- request form
  const form = $('tf');
  if (form) {
    const maps = JSON.parse(form.dataset.maps || '{}');
    let me = null, allies = [], mode = 'me';
    const checkedAllies = () => [...document.querySelectorAll('#t-allies input:checked')].map(i => i.value);
    function draw() {
      const rows = maps[$('t-map').value] || [], g = $('t-grid');
      g.textContent = '';
      for (let r = 0; r < 18; r++) for (let c = 0; c < 18; c++) {
        const ch = (rows[r] || '')[c] || '.';
        const b = document.createElement('button'); b.type = 'button';
        b.className = CODES[ch] || '';
        if (me && me.x === c + 0.5 && me.y === r + 0.5) { b.className = 'me'; b.textContent = '私'; }
        const ai = allies.findIndex(a => a.x === c + 0.5 && a.y === r + 0.5);
        if (ai >= 0) { b.className = 'ally'; b.textContent = String(ai + 1); }
        b.setAttribute('aria-label', (c + 1) + '列' + (r + 1) + '行');
        b.addEventListener('click', () => {
          const p = { x: c + 0.5, y: r + 0.5 };
          const want = checkedAllies();
          if (mode === 'me') me = p; else allies.push(p);
          if (allies.length > want.length) allies = allies.slice(0, want.length);
          mode = allies.length < want.length && me ? 'ally' : 'me';
          $('t-mode').textContent = mode === 'me' ? '自分' : '味方' + (allies.length + 1);
          draw();
        });
        g.appendChild(b);
      }
    }
    $('t-map').addEventListener('change', () => { me = null; allies = []; mode = 'me'; draw(); });
    document.querySelectorAll('#t-allies input').forEach(i => i.addEventListener('change', () => { allies = allies.slice(0, checkedAllies().length); mode = me && allies.length < checkedAllies().length ? 'ally' : 'me'; $('t-mode').textContent = mode === 'me' ? '自分' : '味方' + (allies.length + 1); draw(); }));
    draw();
    const msg = (ok, t) => { const m = $('t-msg'); m.hidden = false; m.className = 'flash ' + (ok ? 'ok' : 'err'); m.textContent = t; };
    async function send(kind) {
      const src = $('t-source').value;
      const want = checkedAllies();
      if (kind === 'wave' && !me) { msg(false, '先に盤をタップして自分の場所を決めてください'); return; }
      if (kind === 'wave' && allies.length < want.length) { msg(false, '選んだ味方の場所もタップしてください'); return; }
      const body = {
        kind, source: src.startsWith('branch:') ? 'branch' : src, ref: src.startsWith('branch:') ? src.slice(7) : null,
        map: $('t-map').value, wave: $('t-wave').value, me: me ? { x: me.x, y: me.y, facing: +$('t-facing').value } : { x: 0.5, y: 0.5, facing: 0 },
        items: [...document.querySelectorAll('#t-items input:checked')].map(i => i.value), allies: want, allies_at: allies,
      };
      const token = document.querySelector('#tf input[name="__RequestVerificationToken"]').value;
      const r = await fetch('/api/test/runs', { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token }, body: JSON.stringify(body) });
      let j = {}; try { j = await r.json(); } catch { }
      if (r.ok && j.id) location.href = '/test/runs/' + j.id; else msg(false, j.message || 'うまくいきませんでした');
    }
    $('t-run').addEventListener('click', () => send('wave'));
    $('t-tests').addEventListener('click', () => send('tests'));
  }

  // ---------------- result page: wait, then replay
  const wait = $('tr-wait');
  if (wait) setInterval(async () => {
    const r = await fetch('/api/test/runs/' + wait.dataset.run, { credentials: 'same-origin' });
    if (r.ok) { const j = await r.json(); if (j.status === 'done' || j.status === 'error') location.reload(); }
  }, 1500);

  const cv = $('tr-canvas');
  if (cv) {
    const ctx = cv.getContext('2d'), S = cv.width / 18000;
    const rows = (JSON.parse(cv.dataset.map || '{}').rows) || [];
    const COL = { '#': '#6d6a5e', '~': '#3c3a33', '=': '#d7c08d', 'E': '#b04040', 'T': '#e6c34a', '.': '#9bc48a' };
    let doc = null, i = 0, timer = null;
    function frame(k) {
      ctx.clearRect(0, 0, cv.width, cv.height);
      const cs = cv.width / 18;
      for (let r = 0; r < 18; r++) for (let c = 0; c < 18; c++) { ctx.fillStyle = COL[(rows[r] || '')[c]] || COL['.']; ctx.fillRect(c * cs, r * cs, cs - 1, cs - 1); }
      if (!doc) return;
      const f = doc.frames[k];
      f.u.forEach((u, s) => {
        ctx.beginPath(); ctx.arc(u[0] * S, u[1] * S, 14, 0, 7);
        ctx.fillStyle = u[5] ? '#888' : (doc.units[s] && doc.units[s].id.startsWith('zz_') ? '#3a6fd8' : '#1d2340'); ctx.fill();
        ctx.fillStyle = '#2f8f5b'; ctx.fillRect(u[0] * S - 16, u[1] * S + 17, 32 * (u[2] / Math.max(1, u[3])), 4);
      });
      f.e.forEach(e => { ctx.beginPath(); ctx.arc(e[2] * S, e[3] * S, e[6] ? 12 : 7, 0, 7); ctx.fillStyle = '#c0453b'; ctx.fill(); });
      ctx.fillStyle = '#fff'; ctx.font = '20px sans-serif'; ctx.fillText('神殿 ' + f.temple, 10, 26);
      $('tr-seek').value = String(k); $('tr-time').textContent = (f.t / 20).toFixed(1) + '秒';
    }
    frame(0);
    fetch(cv.dataset.frames, { credentials: 'same-origin' }).then(r => r.ok ? r.json() : null).then(d => {
      if (!d) return; doc = d; $('tr-seek').max = String(d.frames.length - 1); frame(0);
    });
    $('tr-play').addEventListener('click', () => {
      if (!doc) return;
      if (timer) { clearInterval(timer); timer = null; $('tr-play').textContent = '再生'; return; }
      $('tr-play').textContent = '停止';
      timer = setInterval(() => { i = Math.min(i + 1, doc.frames.length - 1); frame(i); if (i >= doc.frames.length - 1) { clearInterval(timer); timer = null; $('tr-play').textContent = '再生'; } }, 100);
    });
    $('tr-seek').addEventListener('input', (e) => { i = +e.target.value; frame(i); });
  }
})();
