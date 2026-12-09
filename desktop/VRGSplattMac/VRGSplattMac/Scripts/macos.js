// VRGSPLATT macOS: injected at document end. Mac-only touches on the unchanged web/ UI:
// disables what a Mac can't do (PC VR, 4DGaussians export / 4D training need CUDA) with a tooltip saying why,
// and uses Mac wording (Finder, Cmd, Ctrl+Cmd+F).
(() => {
  'use strict';
  const WHY = {
    vr: 'PC VR needs SteamVR / OpenXR, which macOS does not have. Use the Windows PC for VR.',
    exp: 'Export frames on the Windows PC (4DGaussians needs an NVIDIA GPU), then copy the viewer folder here.',
    t4d: 'Train 4D on the Windows PC (4DGaussians needs an NVIDIA GPU), then copy the dataset here to watch it.',
  };
  const off = (el, why) => {
    if (!el) return;
    if (!el.disabled) el.disabled = true;           // only on change: the observer below watches "disabled"
    if (el.title !== why) el.title = why;
    el.classList.add('mac-off');
  };
  const retitle = (el) => {
    const t = el.getAttribute('title');
    if (!t) return;
    const n = t.replace(/Show in Explorer/g, 'Show in Finder').replace(/Ctrl\+/g, '⌘+').replace(/\(F11\)/g, '(⌃⌘F)');
    if (n !== t) el.setAttribute('title', n);
  };

  function apply() {
    off(document.getElementById('vrbtn'), WHY.vr);
    document.querySelectorAll('#list [data-act="export"]').forEach((b) => off(b, WHY.exp));
    document.querySelectorAll('#tlist .item').forEach((it) => {
      const badge = it.querySelector('.badge');
      if (!badge || badge.textContent.trim() !== '4D') return;
      off(it.querySelector('[data-act="train"]'), WHY.t4d);
      const tick = it.querySelector('.tick');
      if (tick) { off(tick.querySelector('input'), WHY.t4d); if (tick.title !== WHY.t4d) tick.title = WHY.t4d; }
    });
    off(document.getElementById('trig'), WHY.t4d);
    const empty = document.querySelector('#list .empty');
    if (empty && empty.innerHTML.includes('\\')) empty.innerHTML = empty.innerHTML.replace(/\\/g, '/');
    document.querySelectorAll('#list [title], #tlist [title]').forEach(retitle);
  }
  document.querySelectorAll('[title]').forEach(retitle);   // static titles in index.html
  document.querySelectorAll('.sub, .tagline').forEach((el) => { el.textContent = el.textContent.replace(/^WINDOWS\b/, 'MACOS'); });

  const style = document.createElement('style');
  style.textContent = '.btn.mac-off, .mac-off { opacity: .35; cursor: not-allowed; }';
  document.head.appendChild(style);

  // no browser context menu outside text fields (WebView2 had them disabled)
  document.addEventListener('contextmenu', (e) => {
    if (!(e.target.closest && e.target.closest('input, textarea, [contenteditable="true"]'))) e.preventDefault();
  });

  apply();
  // only the parts the page re-renders (not the whole body: the timeline updates every frame)
  const obs = new MutationObserver(apply);
  for (const id of ['list', 'tlist', 'trig', 'vrbtn']) {
    const el = document.getElementById(id);
    if (el) obs.observe(el, { subtree: true, childList: true, attributes: true, attributeFilter: ['disabled'] });
  }
})();
