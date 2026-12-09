// Cloudflare Turnstile runs unseen (data-appearance="interaction-only"): its answer arrives a moment after the page
// loads, in a hidden cf-turnstile-response field. hpTurnstileAnswer(form) waits for it (up to 20 s, longer while
// Cloudflare shows the box for a click) and says whether it came. Pages without a check never call it.
(() => {
  if (window.hpTurnstileAnswer) return;
  const answer = form => form.querySelector('input[name="cf-turnstile-response"]')?.value || '';
  const shown = form => [...form.querySelectorAll('.cf-turnstile')].some(w => w.offsetHeight > 0);
  // Mark a check Cloudflare shows (it lives in a closed shadow root: only its size tells), so the page can give it room.
  // Checked on resize and twice a second as well: the box grows inside its shadow root, which a resize observer of the
  // host does not always report.
  const mark = () => document.querySelectorAll('.cf-turnstile').forEach(w => w.classList.toggle('is-shown', w.offsetHeight > 0));
  const watch = () => {
    document.querySelectorAll('.cf-turnstile').forEach(w => new ResizeObserver(mark).observe(w));
    setInterval(mark, 500);
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', watch); else watch();
  // The check starts when someone starts using the form (focus, typing, or sending), not on page load.
  const start = form => form.querySelectorAll('.cf-turnstile').forEach(w => {
    if (w.dataset.hpStarted || !window.turnstile) return;
    try { window.turnstile.execute(w); w.dataset.hpStarted = '1'; } catch { /* not rendered yet: tried again on the next focus or send */ }
  });
  document.addEventListener('focusin', e => { const f = e.target.closest?.('form'); if (f?.querySelector('.cf-turnstile')) start(f); });
  window.hpTurnstileAnswer = form => new Promise(resolve => {
    if (answer(form)) return resolve(true);
    start(form);
    const started = Date.now();
    const timer = setInterval(() => {
      start(form); // in case Cloudflare's script was still loading
      if (answer(form)) { clearInterval(timer); resolve(true); }
      // A visible box waits for the visitor (2 minutes); an unseen one should be done within 20 seconds.
      else if (Date.now() - started > (shown(form) ? 120000 : 20000)) { clearInterval(timer); resolve(false); }
    }, 200);
  });
  // Plain forms (the admin sign-in): hold the submit until the answer is there.
  document.addEventListener('submit', async e => {
    const form = e.target;
    if (!form.matches?.('form:not([data-hp-form])') || !form.querySelector('.cf-turnstile') || answer(form)) return;
    e.preventDefault();
    const button = form.querySelector('[type="submit"]');
    if (button) button.disabled = true;
    const ok = await window.hpTurnstileAnswer(form);
    if (button) button.disabled = false;
    if (ok) form.requestSubmit ? form.requestSubmit(button) : form.submit();
  });
})();
