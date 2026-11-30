// /admin/prism (REQ-0018): live sheet count while typing ids / ticking units; broken thumbnails hidden.
// No inline scripts (CSP script-src 'self').
(() => {
  const form = document.getElementById('prism-form');
  if (!form) return;
  document.querySelectorAll('img.thumb').forEach((img) => {
    img.addEventListener('error', () => { img.style.visibility = 'hidden'; });
    if (img.complete && img.naturalWidth === 0) img.style.visibility = 'hidden';
  });
  const out = document.getElementById('plan-live');
  let timer = null, seq = 0;
  const ids = () => {
    const parts = [form.elements['ids'].value.trim()];
    form.querySelectorAll('input[name=pick]:checked').forEach((c) => parts.push(c.value));
    return parts.filter((s) => s).join(',');
  };
  const run = async () => {
    const q = ids();
    if (!q) { out.textContent = ''; return; }
    const p = new URLSearchParams({
      ids: q, margin: form.elements['margin'].value, gap: form.elements['gap'].value, paper: form.elements['paper'].value,
      guide: form.elements['guide'].checked ? 'on' : 'off', share: form.elements['share'].checked ? 'on' : 'off',
    });
    const my = ++seq;
    out.textContent = '計算中…';
    try {
      const r = await fetch('/admin/prism/plan?' + p.toString(), { credentials: 'same-origin' });
      const j = await r.json();
      if (my !== seq) return;
      if (j.ok) {
        const pl = j.plan;
        const guide = pl.guide === 'last_sheet' ? 'ガイドは最後の紙の空き' : pl.guide === 'own_page' ? 'ガイドは1ページ追加' : 'ガイドなし';
        out.textContent = `${pl.pieces}個 → A4 ${pl.sheets}枚（1枚に${pl.per_sheet}個、${pl.orientation === 'landscape' ? '横' : '縦'}）・${guide}・合計 ${pl.pages}ページ`;
        out.className = 'flash ok';
      } else {
        out.textContent = (j.errors || []).join(' ');
        out.className = 'flash err';
      }
    } catch (e) { if (my === seq) { out.textContent = ''; } }
  };
  const later = () => { clearTimeout(timer); timer = setTimeout(run, 350); };
  form.addEventListener('input', later);
  form.addEventListener('change', later);
})();
