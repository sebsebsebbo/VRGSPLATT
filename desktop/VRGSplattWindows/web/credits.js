// VRGSPLATT "LICENSING & CREDITS" pop-up, shared by index.html and vr.html.
// Any element with [data-credits] opens it; Esc, the CLOSE button or a click outside closes it.
// URLs are plain selectable text (no links): in the desktop app a link would navigate the app's own web view away.
(() => {
  const OSS = [
    ['Capture → splat pipeline', [
      ['COLMAP', 'github.com/colmap/colmap', 'BSD-3-Clause', 'Camera poses + sparse points (structure from motion) · installed separately'],
      ['Brush', 'github.com/ArthurBrussee/brush', 'Apache-2.0', '3D Gaussian splat training · bundled in the desktop apps'],
      ['4DGaussians', 'github.com/hustvl/4DGaussians', 'see repository', '4D (moving) splat training'],
      ['3D Gaussian Splatting', 'github.com/graphdeco-inria/gaussian-splatting', 'Inria, non-commercial', 'diff-gaussian-rasterization + simple-knn, used by 4DGaussians'],
      ['Depth Anything V2', 'github.com/DepthAnything/Depth-Anything-V2', 'Apache-2.0 code · CC BY-NC 4.0 Large weights', 'AI depth priors for older clips'],
    ]],
    ['Python libraries', [
      ['PyTorch', 'github.com/pytorch/pytorch', 'BSD-3-Clause', ''],
      ['Transformers', 'github.com/huggingface/transformers', 'Apache-2.0', 'loads Depth Anything V2'],
      ['NumPy', 'github.com/numpy/numpy', 'BSD-3-Clause', ''],
      ['Pillow', 'github.com/python-pillow/Pillow', 'MIT-CMU', ''],
      ['plyfile', 'github.com/dranjan/python-plyfile', 'GPL-3.0', ''],
      ['MMEngine', 'github.com/open-mmlab/mmengine', 'Apache-2.0', 'config loader for 4DGaussians'],
    ]],
    ['Desktop app', [
      ['.NET', 'github.com/dotnet/runtime', 'MIT', ''],
      ['SkiaSharp', 'github.com/mono/SkiaSharp', 'MIT', 'thumbnails'],
      ['Microsoft.Data.Sqlite', 'github.com/dotnet/efcore', 'MIT', ''],
      ['SQLitePCLRaw', 'github.com/ericsink/SQLitePCL.raw', 'Apache-2.0', 'used by Microsoft.Data.Sqlite'],
      ['SQLite', 'sqlite.org', 'Public domain', 'used by Microsoft.Data.Sqlite'],
      ['WebView2', 'github.com/MicrosoftEdge/WebView2Feedback', 'Microsoft WebView2 SDK licence', 'Windows UI host'],
      ['Montserrat font', 'github.com/JulietaUla/Montserrat', 'SIL OFL 1.1', ''],
    ]],
  ];
  const PLATFORMS = 'Unity · PICO Unity Integration SDK + PICO Camera Pack · Meta XR Core SDK + MR Utility Kit · PICO CLI · Apple AppKit + WebKit (macOS)';

  const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const el = document.createElement('div');
  el.id = 'credits';
  el.hidden = true;
  el.innerHTML = `
  <div class="cr-box" role="dialog" aria-modal="true" aria-label="Licensing and credits">
    <div class="cr-h">LICENSING &amp; CREDITS</div>
    <div class="cr-sub">VRGSPLATT${window.VRGSPLATT_VERSION ? ` · VERSION ${esc(window.VRGSPLATT_VERSION)}` : ''}${window.VRGSPLATT_BUILT ? ` · BUILD ${esc(window.VRGSPLATT_BUILT)}` : ''}</div>
    <div class="cr-who">
      <div><span>CREATED BY</span><b>NeuroxCGI</b></div>
      <div><span>BUILT WITH</span><b>Claude</b> <i>(Anthropic) · AI pair programmer, via Claude Code</i></div>
    </div>
    <div class="cr-scroll">
      ${OSS.map(([title, rows]) => `
        <div class="cr-sec">${esc(title.toUpperCase())}</div>
        ${rows.map(([n, url, lic, what]) => `
          <div class="cr-row"><b>${esc(n)}</b><span class="cr-lic">${esc(lic)}</span>
            <div class="cr-url">${esc(url)}${what ? ` <i>· ${esc(what)}</i>` : ''}</div></div>`).join('')}`).join('')}
      <div class="cr-sec">PLATFORMS &amp; SDKS</div>
      <div class="cr-note">${esc(PLATFORMS)}</div>
      <div class="cr-note">Each project above keeps its own licence and copyright; see its repository for the full text.
        Parts marked non-commercial (Inria rasterizer, Depth Anything V2 Large weights) are for research use only.</div>
    </div>
    <div class="cr-foot"><span>© 2026 NeuroxCGI. All rights reserved.</span><button type="button" id="crclose">CLOSE</button></div>
  </div>`;
  document.body.appendChild(el);

  const open = () => { el.hidden = false; };
  const close = () => { el.hidden = true; };
  window.creditsOpen = () => !el.hidden;
  document.addEventListener('click', (e) => { if (e.target.closest('[data-credits]')) { e.preventDefault(); open(); } });
  el.addEventListener('click', (e) => { if (e.target === el || e.target.id === 'crclose') close(); });
  // capture phase: runs before the viewer's own key handler, so Esc doesn't also toggle the library
  window.addEventListener('keydown', (e) => {
    if (el.hidden) return;
    if (e.key === 'Escape') close();
    if (e.key !== 'F11') { e.stopImmediatePropagation(); }
  }, true);
})();
