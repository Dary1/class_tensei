// Teacher pages: confirmation prompts and print button (no inline scripts: CSP script-src 'self').
document.addEventListener('click', (e) => {
  const b = e.target.closest('[data-confirm]');
  if (b && !window.confirm(b.getAttribute('data-confirm'))) e.preventDefault();
});
const p = document.getElementById('print');
if (p) p.addEventListener('click', () => window.print());
