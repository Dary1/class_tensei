// /vote — polls /api/vote/state every 2 s (40-server §6.2). No inline script (CSP).
(() => {
  const $ = (id) => document.getElementById(id);
  const token = () => document.querySelector('#af input[name="__RequestVerificationToken"]').value;
  let state = null, rendered = '', calSkipped = {};
  try { calSkipped = JSON.parse(localStorage.getItem('tensei-cal-skip') || '{}'); } catch { calSkipped = {}; }

  async function post(url, body) {
    const r = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() }, body: JSON.stringify(body), credentials: 'same-origin' });
    let j = {}; try { j = await r.json(); } catch { }
    return { ok: r.ok, message: j.message || (r.ok ? '' : 'うまくいきませんでした') };
  }

  function levelButtons(container, selected, onPick, labels) {
    container.textContent = '';
    for (let i = 1; i <= 10; i++) {
      const b = document.createElement('button');
      b.type = 'button'; b.textContent = String(i); b.dataset.level = String(i);
      if (selected === i) b.className = 'sel';
      b.addEventListener('click', () => onPick(i));
      container.appendChild(b);
    }
  }

  function renderCalibration(s) {
    const box = $('v-cal'), cards = $('v-cal-cards');
    const need = (s.calibration || []).filter(c => !calSkipped[s.session.id + ':' + c.measure] && c.cards.some(x => x.level == null));
    box.hidden = need.length === 0;
    if (box.hidden) return;
    const key = JSON.stringify(need);
    if (cards.dataset.key === key) return;
    cards.dataset.key = key; cards.textContent = '';
    for (const c of need) {
      for (const card of c.cards) {
        const wrap = document.createElement('div'); wrap.className = 'card';
        const h = document.createElement('h3');
        h.textContent = c.measure_ja + 'の基準カード（' + ({ low: '低', mid: '中', high: '高' })[card.anchor] + '）';
        const g = document.createElement('div'); g.className = 'gcard'; g.innerHTML = card.html;   // server-rendered, escaped card HTML
        const lv = document.createElement('div'); lv.className = 'levels';
        levelButtons(lv, card.level, async (i) => {
          const r = await post('/api/vote/calibration', { session_id: s.session.id, measure: c.measure, anchor: card.anchor, level: i });
          if (r.ok) { card.level = i; poll(); }
        });
        wrap.append(h, g, lv); cards.appendChild(wrap);
      }
    }
    $('v-cal-skip').onclick = () => {
      for (const c of need) calSkipped[s.session.id + ':' + c.measure] = true;
      try { localStorage.setItem('tensei-cal-skip', JSON.stringify(calSkipped)); } catch { }
      box.hidden = true;
    };
  }

  function renderItem(s) {
    const it = s.item, box = $('v-item');
    box.hidden = !it;
    if (!it) return;
    const key = it.id + ':' + it.round + ':' + it.my_level + ':' + it.my_approve + ':' + it.is_author;
    $('v-count').textContent = '投票 ' + it.votes_cast + ' / ' + it.eligible + ' 人' + (it.round > 1 ? '（再投票 ' + it.round + '回目）' : '');
    if (rendered === key) return;
    rendered = key;
    $('v-subject').textContent = it.subject;
    $('v-measure').textContent = it.measure_ja;
    $('v-card').innerHTML = it.card_html;   // server-rendered, escaped card HTML
    $('v-author').hidden = !it.is_author;
    $('v-form').hidden = it.is_author;
    const cd = it.measure === 'cooldown';
    $('v-question').textContent = cd ? 'このスキルのクールダウンは？（強いスキルほど長く）' : 'このアイテムの値段は？';
    const sc = $('v-scale').children; sc[0].textContent = cd ? '1 短い' : '1 安い'; sc[1].textContent = cd ? '長い 10' : '高い 10';
    levelButtons($('v-levels'), it.my_level, async (i) => {
      const r = await post('/api/vote/' + it.id, { level: i, approve: it.needs_approval ? it.my_approve : null });
      showMsg(r); poll();
    });
    $('v-approve-box').hidden = !it.needs_approval;
    for (const b of document.querySelectorAll('#v-approve-box button')) {
      const v = b.dataset.approve === 'true';
      b.classList.toggle('sel', it.my_approve === v);
      b.onclick = async () => {
        if (it.my_level == null) { showMsg({ ok: false, message: '先に1〜10を選んでください' }); return; }
        const r = await post('/api/vote/' + it.id, { level: it.my_level, approve: v });
        showMsg(r); poll();
      };
    }
  }

  function showMsg(r) {
    const m = $('v-msg'); m.hidden = !r.message; m.textContent = r.message || '';
    m.className = 'flash ' + (r.ok ? 'ok' : 'err');
  }

  function renderList(s) {
    $('v-list').hidden = false;
    $('v-title').textContent = s.session.title + (s.session.provisional ? '（仮の値）' : '');
    const ul = $('v-items'); ul.textContent = '';
    for (const i of s.items) {
      const li = document.createElement('li'); li.className = 'spread';
      const a = document.createElement('span'); a.textContent = i.subject + '・' + i.measure_ja + (i.mine ? '（あなた）' : '');
      const b = document.createElement('span'); b.className = 'pill' + (i.status === 'open' ? ' wait' : i.status === 'closed' ? ' win' : '');
      b.textContent = i.status === 'open' ? '投票中' : i.status === 'closed'
        ? (i.result_level == null ? '票不足' : 'Lv.' + i.result_level) + (i.result_approved === 0 ? '・不承認' : i.result_approved === 1 ? '・承認' : '')
        : 'これから';
      li.append(a, b); ul.appendChild(li);
    }
  }

  async function poll() {
    try {
      const r = await fetch('/api/vote/state', { credentials: 'same-origin' });
      if (r.status === 401) { location.href = '/login'; return; }
      state = await r.json();
    } catch { return; }
    $('v-none').hidden = !!state.session;
    if (!state.session) { $('v-item').hidden = true; $('v-cal').hidden = true; $('v-list').hidden = true; return; }
    renderCalibration(state); renderItem(state); renderList(state);
  }
  poll();
  setInterval(poll, 2000);
})();
