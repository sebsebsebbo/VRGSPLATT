// VRGSPLATT: WebGL2 4D Gaussian splat player.
// Each frame file is a ready RGBA32UI texture (8 uint32 per splat: xyz, 3 half2 covariance, rgba8) written by
// export-4d-frames.py. Per frame we upload the texture and depth-sort; splats blend front-to-back.
'use strict';

const $ = (s) => document.querySelector(s);
const host = window.chrome && window.chrome.webview;
const send = (m) => host && host.postMessage(m);

// ------------------------------------------------------------------ WebGL setup
const canvas = $('#gl');
const gl = canvas.getContext('webgl2', { antialias: false, premultipliedAlpha: true, alpha: true, preserveDrawingBuffer: false });

const VS = `#version 300 es
precision highp float; precision highp int;
uniform highp usampler2D u_tex;
uniform mat4 projection, view;
uniform vec2 focal, viewport;
in vec2 position;
in int index;
out vec4 vColor;
out vec2 vPosition;
void main () {
  ivec2 c = ivec2((uint(index) & 0x3ffu) << 1, uint(index) >> 10);
  uvec4 cen = texelFetch(u_tex, c, 0);
  vec4 cam = view * vec4(uintBitsToFloat(cen.xyz), 1.0);
  vec4 pos2d = projection * cam;
  float clip = 1.2 * pos2d.w;
  if (cam.z <= 0.0 || pos2d.x < -clip || pos2d.x > clip || pos2d.y < -clip || pos2d.y > clip) {
    gl_Position = vec4(0.0, 0.0, 2.0, 1.0); return;
  }
  uvec4 cov = texelFetch(u_tex, c + ivec2(1, 0), 0);
  vec2 u1 = unpackHalf2x16(cov.x), u2 = unpackHalf2x16(cov.y), u3 = unpackHalf2x16(cov.z);
  mat3 Vrk = mat3(u1.x, u1.y, u2.x, u1.y, u2.y, u3.x, u2.x, u3.x, u3.y);
  mat3 J = mat3(focal.x / cam.z, 0., -(focal.x * cam.x) / (cam.z * cam.z),
                0., -focal.y / cam.z, (focal.y * cam.y) / (cam.z * cam.z),
                0., 0., 0.);
  mat3 T = transpose(mat3(view)) * J;
  mat3 cov2d = transpose(T) * Vrk * T;
  cov2d[0][0] += 1.2; cov2d[1][1] += 1.2;  // 3DGS 0.3px dilation (covariance is stored x4)
  float mid = (cov2d[0][0] + cov2d[1][1]) / 2.0;
  float radius = length(vec2((cov2d[0][0] - cov2d[1][1]) / 2.0, cov2d[0][1]));
  float lambda1 = mid + radius, lambda2 = mid - radius;
  if (lambda2 < 0.0) { gl_Position = vec4(0.0, 0.0, 2.0, 1.0); return; }
  vec2 diag = normalize(vec2(cov2d[0][1], lambda1 - cov2d[0][0]));
  vec2 major = min(sqrt(2.0 * lambda1), 1024.0) * diag;
  vec2 minor = min(sqrt(2.0 * lambda2), 1024.0) * vec2(diag.y, -diag.x);
  vColor = vec4((cov.w) & 0xffu, (cov.w >> 8) & 0xffu, (cov.w >> 16) & 0xffu, (cov.w >> 24) & 0xffu) / 255.0;
  vPosition = position;
  vec2 center = pos2d.xy / pos2d.w;
  gl_Position = vec4(center + position.x * major / viewport + position.y * minor / viewport, 0.0, 1.0);
}`;
const FS = `#version 300 es
precision highp float;
in vec4 vColor; in vec2 vPosition;
out vec4 fragColor;
void main () {
  float A = -dot(vPosition, vPosition);
  if (A < -4.0) discard;
  float B = exp(A) * vColor.a;
  fragColor = vec4(B * vColor.rgb, B);
}`;

let prog, uProj, uView, uFocal, uViewport, tex, indexBuf;
function initGL() {
  const sh = (type, src) => {
    const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s);
    if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
    return s;
  };
  prog = gl.createProgram();
  gl.attachShader(prog, sh(gl.VERTEX_SHADER, VS));
  gl.attachShader(prog, sh(gl.FRAGMENT_SHADER, FS));
  gl.linkProgram(prog);
  if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(prog));
  gl.useProgram(prog);
  gl.disable(gl.DEPTH_TEST);
  gl.enable(gl.BLEND);
  gl.blendFuncSeparate(gl.ONE_MINUS_DST_ALPHA, gl.ONE, gl.ONE_MINUS_DST_ALPHA, gl.ONE);
  gl.blendEquationSeparate(gl.FUNC_ADD, gl.FUNC_ADD);

  uProj = gl.getUniformLocation(prog, 'projection');
  uView = gl.getUniformLocation(prog, 'view');
  uFocal = gl.getUniformLocation(prog, 'focal');
  uViewport = gl.getUniformLocation(prog, 'viewport');

  const quad = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, quad);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-2, -2, 2, -2, 2, 2, -2, 2]), gl.STATIC_DRAW);
  const aPos = gl.getAttribLocation(prog, 'position');
  gl.enableVertexAttribArray(aPos);
  gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 0, 0);

  tex = gl.createTexture();
  gl.bindTexture(gl.TEXTURE_2D, tex);
  for (const p of [gl.TEXTURE_WRAP_S, gl.TEXTURE_WRAP_T]) gl.texParameteri(gl.TEXTURE_2D, p, gl.CLAMP_TO_EDGE);
  for (const p of [gl.TEXTURE_MIN_FILTER, gl.TEXTURE_MAG_FILTER]) gl.texParameteri(gl.TEXTURE_2D, p, gl.NEAREST);
  gl.uniform1i(gl.getUniformLocation(prog, 'u_tex'), 0);

  indexBuf = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, indexBuf);
  const aIdx = gl.getAttribLocation(prog, 'index');
  gl.enableVertexAttribArray(aIdx);
  gl.vertexAttribIPointer(aIdx, 1, gl.INT, false, 0, 0);
  gl.vertexAttribDivisor(aIdx, 1);
}

// ------------------------------------------------------------------ small vector helpers
const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const mul = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const norm = (a) => mul(a, 1 / (Math.hypot(a[0], a[1], a[2]) || 1));


// ------------------------------------------------------------------ orbit camera (OpenCV-style view: x right, y down, z forward)
const cam = { target: [0, 0, 0], dist: 1, yaw: 0, pitch: 0, up: [0, 1, 0], f0: [0, 0, 1], r0: [1, 0, 0], fovY: 60, home: null };
let camDirty = true;
let upOverride = null;   // world up chosen with U (static scenes have no reliable up)

let camViews = [], camIndex = 0;
function camFromMeta(m) {
  camViews = (m.cameras && m.cameras.length) ? m.cameras : [{ name: 'start', ...m.camera }];
  camIndex = 0;
  camFromView(camViews[0]);
}
function setCamView(i) {
  if (!camViews.length) return;
  camIndex = ((i % camViews.length) + camViews.length) % camViews.length;
  camFromView(camViews[camIndex]);
}
function camFromView(c) {
  $('#cam').textContent = String(c.name || 'CAM').replace(/_/g, ' ').toUpperCase();
  const d = norm(sub(c.target, c.eye));
  camSetPose({ target: c.target, dist: Math.hypot(...sub(c.target, c.eye)), fwd: d, up: upOverride || c.up, fovY: Math.max(40, Math.min(80, c.fovY || 60)) });
  cam.home = { target: cam.target.slice(), dist: cam.dist, pitch: cam.pitch, yaw: 0 };
}
/** Pose = what a keyframe stores: orbit target, distance, view direction, world up, vertical fov. */
function camPose() {
  return { target: cam.target.slice(), dist: cam.dist, fwd: camBasis().f, up: cam.up.slice(), fovY: cam.fovY };
}
function camSetPose(p) {
  const up = norm(p.up), d = norm(p.fwd);
  let f0 = sub(d, mul(up, dot(d, up)));
  if (Math.hypot(...f0) < 1e-4) f0 = Math.abs(up[0]) < 0.9 ? cross(up, [1, 0, 0]) : cross(up, [0, 1, 0]);
  cam.up = up; cam.f0 = norm(f0); cam.r0 = norm(cross(cam.f0, up));
  cam.target = p.target.slice();
  cam.dist = p.dist;
  cam.pitch = Math.asin(Math.max(-1, Math.min(1, -dot(d, up))));
  cam.yaw = 0;
  cam.fovY = p.fovY || 60;
  camDirty = true;
}
function camReset() { if (!cam.home) return; Object.assign(cam, { ...cam.home, target: cam.home.target.slice() }); camDirty = true; }
function camBasis() {
  const h = add(mul(cam.f0, Math.cos(cam.yaw)), mul(cam.r0, Math.sin(cam.yaw)));
  const f = norm(add(mul(h, Math.cos(cam.pitch)), mul(cam.up, -Math.sin(cam.pitch))));
  const r = norm(cross(f, cam.up));
  const d = cross(f, r);
  return { f, r, d, h, eye: sub(cam.target, mul(f, cam.dist)) };
}
function viewMatrix() {
  const { f, r, d, eye } = camBasis();
  return new Float32Array([r[0], d[0], f[0], 0, r[1], d[1], f[1], 0, r[2], d[2], f[2], 0,
    -dot(r, eye), -dot(d, eye), -dot(f, eye), 1]);
}

const UPS = [[0, -1, 0], [0, 1, 0], [0, 0, 1], [0, 0, -1], [1, 0, 0], [-1, 0, 0]], UPN = ['-Y', '+Y', '+Z', '-Z', '+X', '-X'];
function showUp() { const i = UPS.findIndex((u) => dot(u, cam.up) > 0.99); $('#upn').textContent = i >= 0 ? UPN[i] : '~'; }
function cycleUp() {
  const i = UPS.findIndex((u) => dot(u, cam.up) > 0.99);
  const k = (i + 1) % UPS.length;
  upOverride = UPS[k];
  const p = camPose(); p.up = upOverride; camSetPose(p);
  cam.home = { target: cam.target.slice(), dist: cam.dist, pitch: cam.pitch, yaw: 0 };
  localStorage.setItem('vrg.up:' + modelPath, JSON.stringify(upOverride));
  showUp();
  toast('WORLD UP ' + UPN[k] + '  (U to change)', 2000);
}

// ------------------------------------------------------------------ model state
let meta = null, frames = [], loaded = 0, loadToken = 0, modelPath = '';
let t = 0, shownData = -1, playing = false, speed = 1, loop = true, shuttle = 0;
let sortIdx = null, sizeList = null, counts = new Uint32Array(65536), starts = new Uint32Array(65536);
let needSort = false, sortDir = null;
let videoBusy = false;

const nTL = () => meta.static ? meta.timeline : meta.frames;          // timeline length in frames
const dataIdx = (fi) => meta.static ? 0 : fi;                           // timeline frame -> frame file
const curFrame = () => Math.min(nTL() - 1, Math.max(0, Math.floor(t)));

function sortFrame(fr, view) {
  const n = meta.count, f = new Float32Array(fr.buffer, fr.byteOffset, fr.length);
  const v2 = view[2], v6 = view[6], v10 = view[10];
  let lo = Infinity, hi = -Infinity;
  for (let i = 0; i < n; i++) {
    const z = (v2 * f[8 * i] + v6 * f[8 * i + 1] + v10 * f[8 * i + 2]) * 4096 | 0;
    sizeList[i] = z; if (z < lo) lo = z; if (z > hi) hi = z;
  }
  const inv = 65535 / ((hi - lo) || 1);
  counts.fill(0);
  for (let i = 0; i < n; i++) { const k = ((sizeList[i] - lo) * inv) | 0; sizeList[i] = k; counts[k]++; }
  starts[0] = 0;
  for (let i = 1; i < 65536; i++) starts[i] = starts[i - 1] + counts[i - 1];
  for (let i = 0; i < n; i++) sortIdx[starts[sizeList[i]]++] = i;   // near -> far
  gl.bindBuffer(gl.ARRAY_BUFFER, indexBuf);
  gl.bufferData(gl.ARRAY_BUFFER, sortIdx, gl.DYNAMIC_DRAW);
  sortDir = [v2, v6, v10];
}
/** The depth order only depends on the view direction, so panning, zooming and flying never re-sort. */
const sortStale = (view) => !sortDir || sortDir[0] * view[2] + sortDir[1] * view[6] + sortDir[2] * view[10] < 0.999995;

function uploadFrame(d) {
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, meta.texWidth, meta.texHeight, gl.RGBA_INTEGER, gl.UNSIGNED_INT, frames[d]);
  shownData = d; needSort = true;
}

async function openModel(name, nonce, path, headset) {
  const token = ++loadToken;
  hideLibrary();
  let m;
  try { m = await (await fetch(`data/meta.json?v=${nonce}`)).json(); }
  catch (e) { toast('Could not read meta.json'); return; }
  if (token !== loadToken) return;
  if (!videoBusy) $('#vpanel').style.display = 'none';
  meta = m; modelPath = path || name; frames = new Array(m.frames); loaded = 0; t = 0; shownData = -1; sortDir = null;
  setPlaying(false); setShuttle(0);
  sortIdx = new Uint32Array(m.count); sizeList = new Int32Array(m.count);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA32UI, m.texWidth, m.texHeight, 0, gl.RGBA_INTEGER, gl.UNSIGNED_INT, null);
  migrateSaved(modelPath);
  try { upOverride = JSON.parse(localStorage.getItem('vrg.up:' + modelPath) || 'null'); } catch { upOverride = null; }
  camFromMeta(m);
  showUp();
  loadKeys();
  document.body.classList.add('hasmodel');
  setPath(localStorage.getItem('vrg.pathOn:' + modelPath) !== '0');

  $('#iname').textContent = name;
  const tag = m.static ? (m.format || '3D') : name.startsWith('rig_') ? 'RIG' : '';
  $('#itag').hidden = !tag; $('#itag').textContent = tag;
  $('#ihs').hidden = !headset; $('#ihs').textContent = headset || '';
  $('#ihs').style.setProperty('--hc', HS_COLOR[headset] || 'var(--purple)');
  $('#icount').textContent = m.count.toLocaleString();
  $('#iframes').textContent = m.static ? 'STATIC' : m.frames;
  $('#ifps').textContent = m.static ? '—' : m.fps.toFixed(1);
  for (const id of ['#info', '#strip']) $(id).style.display = id === '#strip' ? 'flex' : 'block';
  $('#help').style.display = helpOn ? 'flex' : 'none';
  $('#closelib').hidden = false;
  $('#ltext').textContent = 'LOADING FRAMES';
  $('#loading').style.display = 'block';
  updateLoading();

  let next = 0;
  const worker = async () => {
    while (next < m.frames && token === loadToken) {
      const k = next++;
      try {
        const buf = await (await fetch(`data/f${String(k).padStart(5, '0')}.bin?v=${nonce}`)).arrayBuffer();
        if (token !== loadToken) return;
        frames[k] = new Uint32Array(buf);
      } catch (e) { /* missing frame: playback holds on the previous one */ }
      loaded++; updateLoading();
    }
  };
  await Promise.all([worker(), worker(), worker(), worker()]);
  if (token === loadToken) {
    $('#loading').style.display = 'none';
    if (!playing && !m.static) setPlaying(true);
    if (m.static) toast(`${m.format || 'SPLAT'} · ${m.count.toLocaleString()} SPLATS · U CHANGES WORLD UP`, 3500);
  }
}

function updateLoading() {
  const p = meta ? loaded / meta.frames : 0;
  $('#lpct').textContent = Math.round(p * 100) + '%';
  $('#lbar').style.width = p * 100 + '%';
  $('#buffered').style.width = (meta && meta.static ? 100 : p * 100) + '%';
}

// ------------------------------------------------------------------ render loop
let lastNow = performance.now(), keys = new Set();
function resize() {
  const dpr = Math.min(window.devicePixelRatio || 1, 2);
  const w = Math.round(canvas.clientWidth * dpr), h = Math.round(canvas.clientHeight * dpr);
  if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; camDirty = true; }
}

function drawScene(w, h, view) {
  gl.viewport(0, 0, w, h);
  gl.clearColor(0, 0, 0, 0);
  gl.clear(gl.COLOR_BUFFER_BIT);
  if (shownData < 0) return;
  const fy = h / (2 * Math.tan(cam.fovY * Math.PI / 360)), fx = fy;
  const zn = Math.max(1e-3, cam.dist * 0.01), zf = cam.dist * 1000 + 100;
  gl.uniformMatrix4fv(uProj, false, new Float32Array([
    2 * fx / w, 0, 0, 0, 0, -2 * fy / h, 0, 0,
    0, 0, zf / (zf - zn), 1, 0, 0, -(zf * zn) / (zf - zn), 0]));
  gl.uniformMatrix4fv(uView, false, view);
  gl.uniform2f(uFocal, fx, fy);
  gl.uniform2f(uViewport, w, h);
  gl.drawArraysInstanced(gl.TRIANGLE_FAN, 0, 4, meta.count);
}

function tick(now) {
  const dt = Math.min(0.1, (now - lastNow) / 1000); lastNow = now;
  if (videoBusy) { requestAnimationFrame(tick); return; }
  resize();
  if (meta) {
    fly(dt);
    const dir = shuttle || (playing ? 1 : 0);   // shuttle = a held step button / arrow key
    if (dir) {
      const N = nTL(), prev = t;
      t += dir * dt * meta.fps * speed;
      if (t >= N) { if (loop) t %= N; else { t = N - 1; stopMotion(); } }
      else if (t < 0) { if (loop) t = ((t % N) + N) % N; else { t = 0; stopMotion(); } }
      if (!frames[dataIdx(curFrame())]) t = prev;   // wait for the frame to arrive
    }
    applyPath();
    const d = dataIdx(curFrame());
    if (d !== shownData && frames[d]) uploadFrame(d);
    const view = viewMatrix();
    if (camDirty) { camDirty = false; if (sortStale(view)) needSort = true; }
    if (needSort && shownData >= 0) { sortFrame(frames[shownData], view); needSort = false; }
    drawScene(canvas.width, canvas.height, view);
    updateTimeline();
  } else {
    gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT);
  }
  requestAnimationFrame(tick);
}

let lastCurKey = -2;
function updateTimeline() {
  const n = nTL(), fi = curFrame();
  const p = n > 1 ? fi / (n - 1) : 0;
  $('#fill').style.width = `calc(${p * 100}% - 4px)`;
  $('#thumb').style.left = p * 100 + '%';
  $('#time').textContent = `${(fi / meta.fps).toFixed(2)} / ${((n - 1) / meta.fps).toFixed(2)} s`;
  $('#frame').textContent = `${fi + 1} / ${n}`;
  const ck = pathKeys.findIndex((k) => Math.abs(k.f - t) < 0.5);
  if (ck !== lastCurKey) { lastCurKey = ck; renderKeys(); }
}

// ------------------------------------------------------------------ camera path: keyframes on the timeline, Catmull-Rom between them
let pathKeys = [], pathOn = true, lastPathT = NaN;
const pathStore = () => 'vrg.path:' + modelPath;

// One-time migration for the desktop tool folder rename (desktop\PicoSplat -> desktop\VRGSplatt, 2026-12): what was
// saved under a model's old path (keyframe camera path, up axis, path shown) is copied to its new path, once.
function migrateSaved(p) {
  const old = p.replace(/([\\/])VRGSplatt([\\/]datasets[\\/])/, '$1PicoSplat$2');
  if (old === p) return;
  for (const k of ['vrg.path:', 'vrg.up:', 'vrg.pathOn:']) {
    const v = localStorage.getItem(k + old);
    if (v !== null && localStorage.getItem(k + p) === null) localStorage.setItem(k + p, v);
  }
}

function loadKeys() {
  try { pathKeys = JSON.parse(localStorage.getItem(pathStore()) || '[]'); } catch { pathKeys = []; }
  pathKeys = pathKeys.filter((k) => k && k.f >= 0 && k.f < nTL() && k.target && k.fwd && k.up).sort((a, b) => a.f - b.f);
  lastPathT = NaN; renderKeys();
}
function saveKeys() {
  if (pathKeys.length) localStorage.setItem(pathStore(), JSON.stringify(pathKeys)); else localStorage.removeItem(pathStore());
  lastCurKey = -2; renderKeys();
}
function renderKeys() {
  if (!meta) return;
  const n = nTL();
  $('#keys').innerHTML = pathKeys.map((k, i) => `<i class="${i === lastCurKey ? 'cur' : ''}" style="left:${n > 1 ? k.f / (n - 1) * 100 : 0}%"></i>`).join('');
  $('#keyn').textContent = pathKeys.length;
}
function addKey() {
  const f = Math.min(nTL() - 1, Math.round(t));
  t = f; stopMotion();
  const k = { f, ...camPose() };
  const i = pathKeys.findIndex((q) => Math.abs(q.f - f) < 0.5);
  if (i >= 0) pathKeys[i] = k; else pathKeys.push(k);
  pathKeys.sort((a, b) => a.f - b.f);
  saveKeys();
  lastPathT = t;
  if (!pathOn) setPath(true);
  toast(`${i >= 0 ? 'KEYFRAME REPLACED' : 'KEYFRAME ADDED'} AT ${(f / meta.fps).toFixed(2)} s · ${pathKeys.length} KEYS`, 1800);
}
function deleteKey() {
  let best = -1, bd = 3;
  pathKeys.forEach((k, i) => { const d = Math.abs(k.f - t); if (d < bd) { bd = d; best = i; } });
  if (best < 0) { toast('NO KEYFRAME AT THIS FRAME (MOVE ONTO AN ORANGE MARKER)', 2200); return; }
  pathKeys.splice(best, 1); saveKeys(); lastPathT = NaN;
  toast(`KEYFRAME DELETED · ${pathKeys.length} LEFT`, 1600);
}
function jumpKey(d) {
  if (!pathKeys.length) return;
  const k = d > 0 ? pathKeys.find((q) => q.f > t + 0.01) : [...pathKeys].reverse().find((q) => q.f < t - 0.01);
  if (k) { stopMotion(); t = k.f; }
}
function setPath(on) {
  pathOn = on; lastPathT = NaN;
  $('#pathbtn').classList.toggle('on', on);
  if (modelPath) localStorage.setItem('vrg.pathOn:' + modelPath, on ? '1' : '0');
}
const cr = (p0, p1, p2, p3, u) => 0.5 * (2 * p1 + (p2 - p0) * u + (2 * p0 - 5 * p1 + 4 * p2 - p3) * u * u + (3 * p1 - p0 - 3 * p2 + p3) * u * u * u);
const crv = (a, b, c, d, u) => [0, 1, 2].map((i) => cr(a[i], b[i], c[i], d[i], u));
function pathPose(x) {
  const k = pathKeys;
  if (x <= k[0].f) return k[0];
  if (x >= k[k.length - 1].f) return k[k.length - 1];
  let i = 0; while (k[i + 1].f < x) i++;
  const p1 = k[i], p2 = k[i + 1], p0 = k[i - 1] || p1, p3 = k[i + 2] || p2;
  const u = (x - p1.f) / (p2.f - p1.f);
  return {
    target: crv(p0.target, p1.target, p2.target, p3.target, u),
    dist: Math.exp(cr(Math.log(p0.dist), Math.log(p1.dist), Math.log(p2.dist), Math.log(p3.dist), u)),
    fwd: norm(crv(p0.fwd, p1.fwd, p2.fwd, p3.fwd, u)),
    up: norm(add(mul(p1.up, 1 - u), mul(p2.up, u))),
    fovY: p1.fovY + (p2.fovY - p1.fovY) * u,
  };
}
/** The path drives the camera whenever the time moves (play, hold-step, scrub, step); while paused the camera is free. */
function applyPath() {
  if (!pathOn || !pathKeys.length || t === lastPathT) return;
  lastPathT = t;
  camSetPose(pathPose(t));
}
function userMoved() {
  if (pathOn && pathKeys.length && (playing || shuttle)) { setPath(false); toast('PATH OFF, THE CAMERA IS YOURS · P TURNS IT BACK ON', 2600); }
}

// ------------------------------------------------------------------ input: mouse orbit / pan / zoom, keys fly
let drag = null;
canvas.addEventListener('contextmenu', (e) => e.preventDefault());
canvas.addEventListener('pointerdown', (e) => {
  if (!meta || videoBusy) return;
  canvas.setPointerCapture(e.pointerId);
  drag = { x: e.clientX, y: e.clientY, mode: (e.button === 2 || e.button === 1 || e.shiftKey) ? 'pan' : 'orbit' };
  canvas.classList.add('dragging');
  userMoved();
  fadeHelp();
});
canvas.addEventListener('pointermove', (e) => {
  if (!drag) return;
  const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
  drag.x = e.clientX; drag.y = e.clientY;
  if (drag.mode === 'orbit') {
    cam.yaw += dx * 0.005;
    cam.pitch = Math.max(-1.55, Math.min(1.55, cam.pitch + dy * 0.005));
  } else {
    const { r, d } = camBasis();
    const s = cam.dist * 2 * Math.tan(cam.fovY * Math.PI / 360) / canvas.clientHeight;
    cam.target = add(cam.target, add(mul(r, -dx * s), mul(d, -dy * s)));
  }
  camDirty = true;
});
const endDrag = () => { drag = null; canvas.classList.remove('dragging'); };
canvas.addEventListener('pointerup', endDrag);
canvas.addEventListener('pointercancel', endDrag);
canvas.addEventListener('wheel', (e) => {
  if (!meta || videoBusy) return;
  e.preventDefault();
  userMoved();
  cam.dist = Math.max(0.02, Math.min(500, cam.dist * Math.exp(e.deltaY * (e.ctrlKey ? 0.01 : 0.0012))));
  camDirty = true;
}, { passive: false });
canvas.addEventListener('dblclick', () => camReset());

function fly(dt) {
  if (!keys.size || drag) return;
  const { f, r } = camBasis();
  const sp = cam.dist * 0.8 * dt * (keys.has('shift') ? 3 : 1);
  let m = [0, 0, 0];
  if (keys.has('w')) m = add(m, f); if (keys.has('s')) m = sub(m, f);
  if (keys.has('d')) m = add(m, r); if (keys.has('a')) m = sub(m, r);
  if (keys.has('e')) m = add(m, cam.up); if (keys.has('q')) m = sub(m, cam.up);
  if (m[0] || m[1] || m[2]) { userMoved(); cam.target = add(cam.target, mul(m, sp)); camDirty = true; }
}

window.addEventListener('keydown', (e) => {
  if (e.key === 'F11') { e.preventDefault(); send({ type: 'fullscreen' }); return; }
  if (videoBusy) return;
  if (e.key === 'Escape') {
    if (vpanelOpen()) { closeVideoPanel(); return; }
    if (isFull) { send({ type: 'exitFullscreen' }); return; }
    if (meta) toggleLibrary(); return;
  }
  if (e.key.toLowerCase() === 'm' && !e.ctrlKey && !e.metaKey && !e.altKey && !vpanelOpen()) { setMono(!document.body.classList.contains('mono')); return; }
  if (!meta || !$('#library').classList.contains('hidden') || vpanelOpen()) return;
  const k = e.key.toLowerCase();
  if (k === ' ') { e.preventDefault(); setShuttle(0); setPlaying(!playing); }
  else if (k === 'arrowleft' || k === 'arrowright') {
    e.preventDefault();
    const d = k === 'arrowleft' ? -1 : 1;
    if (e.ctrlKey) jumpKey(d);
    else if (!e.repeat) step(d);
    else setShuttle(d);          // key auto-repeat = the key is held: play in that direction
  }
  else if (k === 'home') { stopMotion(); t = 0; }
  else if (k === 'end') { stopMotion(); t = nTL() - 1; }
  else if (k === 'r') camReset();
  else if (k === 'c') setCamView(camIndex + (e.shiftKey ? -1 : 1));
  else if (k >= '1' && k <= '9') setCamView(+k - 1);
  else if (k === 'l') toggleLoop();
  else if (k === 'b') cycleBg();
  else if (k === 'v') setAdv(!advOpen);
  else if (k === 'k') { setAdv(true); addKey(); }
  else if (k === 'p') { setAdv(true); setPath(!pathOn); }
  else if (k === 'u') cycleUp();
  else if (k === 'delete' || k === 'backspace') { setAdv(true); deleteKey(); }
  else if (k === 'h') { helpOn = !helpOn; $('#help').style.display = helpOn ? 'flex' : 'none'; $('#help').style.opacity = 1; }
  else if (k === '[' || k === '-') setSpeed(-1);
  else if (k === ']' || k === '=' || k === '+') setSpeed(1);
  if (e.shiftKey) keys.add('shift');
  if ('wasdqe'.includes(k) && k.length === 1 && !e.ctrlKey) keys.add(k);
});
window.addEventListener('keyup', (e) => {
  const k = e.key.toLowerCase();
  if ((k === 'arrowleft' && shuttle < 0) || (k === 'arrowright' && shuttle > 0)) setShuttle(0);
  keys.delete(k); if (!e.shiftKey) keys.delete('shift');
});
window.addEventListener('blur', () => { keys.clear(); setShuttle(0); });

// ------------------------------------------------------------------ controls
let helpOn = true, helpTimer = null, isFull = false;
function fadeHelp() { clearTimeout(helpTimer); helpTimer = setTimeout(() => { $('#help').style.opacity = 0.35; }, 6000); }

function setPlaying(p) {
  playing = p;
  $('#playicon').innerHTML = p ? '<path d="M6 4.5h4.5v15H6zM13.5 4.5H18v15h-4.5z"/>' : '<path d="M7 4.5v15l13-7.5z"/>';
}
function setShuttle(d) {
  shuttle = d;
  $('#back').classList.toggle('on', d < 0);
  $('#fwd').classList.toggle('on', d > 0);
}
function stopMotion() { setPlaying(false); setShuttle(0); }
function step(d) {
  setPlaying(false);
  const N = nTL();
  t = (Math.floor(t) + d + N) % N;
}
/** Click = one frame; hold = play in that direction (at the current speed) until released. */
function holdStep(el, dir) {
  let timer = null;
  const stop = () => { clearTimeout(timer); timer = null; if (shuttle === dir) setShuttle(0); };
  el.addEventListener('pointerdown', (e) => {
    if (!meta || videoBusy || e.button !== 0) return;
    el.setPointerCapture(e.pointerId);
    step(dir);
    clearTimeout(timer);
    timer = setTimeout(() => setShuttle(dir), 300);
  });
  el.addEventListener('pointerup', stop);
  el.addEventListener('pointercancel', stop);
  el.addEventListener('lostpointercapture', stop);
}
const SPEEDS = [0.1, 0.25, 0.5, 1, 2, 4];
function setSpeed(d) {
  const i = Math.max(0, Math.min(SPEEDS.length - 1, SPEEDS.indexOf(speed) + d));
  speed = SPEEDS[i]; $('#speed').textContent = speed + '×';
  if (vpanelOpen()) renderVideoPanel();
}
function toggleLoop() { loop = !loop; $('#loop').classList.toggle('on', loop); }
const BGS = ['bg-navy', 'bg-black', 'bg-white'];
const bgIndex = () => Math.max(0, BGS.findIndex((b) => document.body.classList.contains(b)));
function cycleBg() {
  const i = bgIndex();
  document.body.classList.remove(BGS[i]); document.body.classList.add(BGS[(i + 1) % BGS.length]);
}

$('#play').onclick = () => { setShuttle(0); setPlaying(!playing); };
holdStep($('#back'), -1);
holdStep($('#fwd'), 1);
$('#speed').onclick = () => setSpeed(SPEEDS.indexOf(speed) === SPEEDS.length - 1 ? -(SPEEDS.length) : 1);
$('#loop').onclick = toggleLoop;
$('#bg').onclick = cycleBg;
$('#reset').onclick = camReset;
$('#cam').onclick = () => setCamView(camIndex + 1);
$('#keybtn').onclick = () => addKey();
$('#delkey').onclick = () => deleteKey();
$('#kprev').onclick = () => jumpKey(-1);
$('#knext').onclick = () => jumpKey(1);
$('#upbtn').onclick = () => cycleUp();
$('#advbtn').onclick = () => setAdv(!advOpen);
/** Advanced bar: keyframe / path / MP4 tools stay hidden until asked for. */
let advOpen = false;
function setAdv(on) {
  advOpen = on;
  document.body.classList.toggle('advopen', on);
  $('#advbtn').classList.toggle('on', on);
  localStorage.setItem('vrg.adv', on ? '1' : '0');
}
setAdv(localStorage.getItem('vrg.adv') === '1');
$('#pathbtn').onclick = () => setPath(!pathOn);
$('#mp4btn').onclick = () => openVideoPanel();
$('#libbtn').onclick = () => toggleLibrary();
$('#full').onclick = () => send({ type: 'fullscreen' });
$('#vrbtn').onclick = () => send({ type: 'openVR' });
for (const b of document.querySelectorAll('button')) b.addEventListener('mouseup', () => b.blur());

// timeline scrubbing
const tl = $('#timeline');
const tlFrame = (e) => {
  const r = tl.getBoundingClientRect();
  return Math.round(Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * (nTL() - 1));
};
let scrubbing = false, wasPlaying = false;
tl.addEventListener('pointerdown', (e) => {
  if (!meta || videoBusy) return;
  tl.setPointerCapture(e.pointerId); scrubbing = true; wasPlaying = playing; stopMotion(); t = tlFrame(e);
});
tl.addEventListener('pointermove', (e) => {
  if (!meta) return;
  const f = tlFrame(e), r = tl.getBoundingClientRect();
  const hv = $('#thover');
  hv.style.left = (e.clientX - r.left) + 'px';
  const onKey = pathKeys.some((k) => Math.abs(k.f - f) < 0.5);
  hv.textContent = `${(f / meta.fps).toFixed(2)} s · F${f + 1}${onKey ? ' · KEY' : ''}`;
  if (scrubbing) t = f;
});
tl.addEventListener('pointerup', () => { if (scrubbing) { scrubbing = false; if (wasPlaying) setPlaying(true); } });

// ------------------------------------------------------------------ MP4 export: render each frame offscreen at the chosen size; the app encodes (Windows: Media Foundation, macOS: AVFoundation)
const VRES = [[1280, 720, '720P'], [1920, 1080, '1080P'], [2560, 1440, '1440P'], [3840, 2160, '4K'], [1080, 1920, '9:16'], [1440, 1440, '1:1']];
const VFPS = [24, 30, 60];
const VBG = [['NAVY', 'bg-navy'], ['BLACK', 'bg-black'], ['WHITE', 'bg-white']];
const vopt = { res: 1, fps: 30, bg: -1 };
let videoCancel = false, videoWaiter = null, videoStarting = false;
const vpanelOpen = () => $('#vpanel').style.display === 'block';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function videoRange() {
  if (pathKeys.length >= 2) return [pathKeys[0].f, pathKeys[pathKeys.length - 1].f];
  return [0, nTL() - 1];
}
function videoFrames() {
  const [a, b] = videoRange(), stepF = meta.fps * speed / vopt.fps;
  return { a, b, stepF, count: Math.max(1, Math.floor((b - a) / stepF + 1e-6) + 1) };
}
function openVideoPanel() {
  if (!meta || videoBusy) return;
  stopMotion();
  if (vopt.bg < 0) vopt.bg = bgIndex();
  $('#vpanel').style.display = 'block';
  renderVideoPanel();
}
function closeVideoPanel() { if (!videoBusy) $('#vpanel').style.display = 'none'; }
function renderVideoPanel() {
  const grp = (el, items, cur, set) => {
    el.innerHTML = items.map((x, i) => `<button class="btn ${i === cur ? 'magenta on' : 'purple'}" data-i="${i}" ${videoBusy ? 'disabled' : ''}>${x}</button>`).join('');
    el.onclick = (e) => { const b = e.target.closest('button'); if (b) { set(+b.dataset.i); renderVideoPanel(); } };
  };
  grp($('#vres'), VRES.map((r) => r[2]), vopt.res, (i) => { vopt.res = i; });
  grp($('#vfps'), VFPS, VFPS.indexOf(vopt.fps), (i) => { vopt.fps = VFPS[i]; });
  grp($('#vbg'), VBG.map((b) => b[0]), vopt.bg, (i) => { vopt.bg = i; });
  if (videoBusy) return;
  const { a, b, count } = videoFrames();
  const [w, h] = VRES[vopt.res];
  const src = pathKeys.length >= 2 ? `CAMERA PATH <b>${(a / meta.fps).toFixed(2)} – ${(b / meta.fps).toFixed(2)} s</b> (${pathKeys.length} KEYFRAMES)`
    : pathKeys.length === 1 ? 'ONE KEYFRAME: <b>FIXED CAMERA</b> OVER THE WHOLE TIMELINE · ADD MORE WITH K'
    : 'NO KEYFRAMES: <b>CURRENT VIEW</b> OVER THE WHOLE TIMELINE · ADD SOME WITH K';
  $('#vnote').innerHTML = `${src}<br>SPEED <b>${speed}×</b> → <b>${(count / vopt.fps).toFixed(1)} s</b> VIDEO, <b>${count}</b> FRAMES AT <b>${w}×${h}</b>`;
  $('#vgo').textContent = 'RENDER'; $('#vgo').disabled = false;
  $('#vclose').disabled = false; $('#vclear').disabled = !pathKeys.length;
  $('#vprog').style.display = 'none';
}
function makeBackground(w, h, kind) {
  const out = new Uint8Array(w * h * 3);
  if (kind === 1) return out;
  if (kind === 2) { for (let i = 0; i < out.length; i += 3) { out[i] = 242; out[i + 1] = 243; out[i + 2] = 248; } return out; }
  // navy: radial-gradient(ellipse at 50% 40%, #121a3c 0%, #070b1e 70%)
  const cx = w * 0.5, cy = h * 0.4, rx = Math.SQRT2 * w * 0.5, ry = Math.SQRT2 * h * 0.6;
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    const u = Math.min(1, Math.hypot((x - cx) / rx, (y - cy) / ry) / 0.7), o = (y * w + x) * 3;
    out[o] = 18 + (7 - 18) * u; out[o + 1] = 26 + (11 - 26) * u; out[o + 2] = 60 + (30 - 60) * u;
  }
  return out;
}
async function runVideo() {
  if (videoBusy) { videoCancel = true; return; }
  const [w, h] = VRES[vopt.res];
  const max = gl.getParameter(gl.MAX_RENDERBUFFER_SIZE);
  if (w > max || h > max) { toast(`This GPU renders at most ${max}px offscreen.`); return; }
  const { a, b, stepF, count } = videoFrames();
  if (videoStarting) return;   // a second click while the save dialog is open or the encoder is starting
  videoStarting = true;
  let answer;
  try { answer = await new Promise((res) => { videoWaiter = res; send({ type: 'videoStart', width: w, height: h, fps: vopt.fps }); }); }
  finally { videoStarting = false; }
  if (!answer.ok) { if (answer.message) toast(answer.message, 8000); return; }
  // RENDER becomes STOP: drop its keyboard focus, so Enter/Space (e.g. still held from the save dialog) can't press it
  if (document.activeElement && document.activeElement.blur) document.activeElement.blur();

  videoBusy = true; videoCancel = false; stopMotion();
  $('#vgo').textContent = 'STOP'; $('#vclose').disabled = true; $('#vclear').disabled = true;
  renderVideoPanel();
  const prog = $('#vprog'); prog.style.display = 'block';
  const pose0 = camPose(), t0 = t;
  const fbo = gl.createFramebuffer(), rb = gl.createRenderbuffer();
  gl.bindRenderbuffer(gl.RENDERBUFFER, rb);
  gl.renderbufferStorage(gl.RENDERBUFFER, gl.RGBA8, w, h);
  gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
  gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.RENDERBUFFER, rb);
  const px = new Uint8Array(w * h * 4), out = new Uint8ClampedArray(w * h * 3), bg = makeBackground(w, h, vopt.bg);
  let err = '';
  try {
    if (gl.checkFramebufferStatus(gl.FRAMEBUFFER) !== gl.FRAMEBUFFER_COMPLETE) throw new Error('Could not create the offscreen framebuffer.');
    for (let j = 0; j < count && !videoCancel; j++) {
      const x = Math.min(b, a + j * stepF);
      const d = dataIdx(Math.min(nTL() - 1, Math.floor(x)));
      while (!frames[d] && !videoCancel) await sleep(25);
      if (videoCancel) break;
      if (d !== shownData) uploadFrame(d);
      camSetPose(pathKeys.length ? pathPose(x) : pose0);
      const view = viewMatrix();
      sortFrame(frames[d], view);
      gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
      drawScene(w, h, view);
      gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, px);
      gl.bindFramebuffer(gl.FRAMEBUFFER, null);
      // flip rows (GL is bottom-up) and composite the premultiplied splats over the background
      for (let y = 0; y < h; y++) {
        let s = (h - 1 - y) * w * 4, o = y * w * 3;
        for (let i = 0; i < w; i++, s += 4, o += 3) {
          const ia = 255 - px[s + 3];
          out[o] = px[s] + bg[o] * ia / 255; out[o + 1] = px[s + 1] + bg[o + 1] * ia / 255; out[o + 2] = px[s + 2] + bg[o + 2] * ia / 255;
        }
      }
      const r = await fetch('video/frame', { method: 'POST', body: out });
      if (!r.ok) throw new Error((await r.text().catch(() => '')) || 'the video encoder stopped accepting frames.');
      prog.firstElementChild.style.width = ((j + 1) / count * 100) + '%';
      $('#vnote').innerHTML = `RENDERING FRAME <b>${j + 1} / ${count}</b> · ${w}×${h} · ${vopt.fps} FPS`;
    }
  } catch (e) { err = String(e.message || e); }
  gl.bindFramebuffer(gl.FRAMEBUFFER, null);
  gl.deleteFramebuffer(fbo); gl.deleteRenderbuffer(rb);
  videoBusy = false;
  t = t0; camSetPose(pose0); lastPathT = t; sortDir = null; needSort = true;
  if (videoCancel || err) {
    send({ type: 'videoCancel' });
    toast(err ? 'Video export failed: ' + err : 'Video export stopped.', 6000);
    renderVideoPanel();
  } else {
    send({ type: 'videoEnd' });
    $('#vnote').innerHTML = 'FINISHING THE MP4…';
    $('#vgo').disabled = true;
  }
}
// STOP only from a real click: e.detail is 0 when a key (Enter/Space) activates the button
$('#vgo').onclick = (e) => { if (videoBusy && e.detail === 0) return; runVideo(); };
$('#vclose').onclick = () => closeVideoPanel();
$('#vclear').onclick = () => {
  if (!pathKeys.length) return;
  pathKeys = []; saveKeys(); renderVideoPanel(); toast('ALL KEYFRAMES DELETED', 1800);
};

// ------------------------------------------------------------------ library
let library = [], exporting = null;
function hideLibrary() { $('#library').classList.add('hidden'); }
function toggleLibrary() {
  const lib = $('#library');
  if (lib.classList.contains('hidden')) { lib.classList.remove('hidden'); send({ type: 'scan' }); }
  else if (meta) lib.classList.add('hidden');
}
$('#refresh').onclick = () => send({ type: 'scan' });
$('#addfolder').onclick = () => send({ type: 'addFolder' });
$('#openfile').onclick = () => send({ type: 'openFile' });
$('#closelib').onclick = () => hideLibrary();
// MONO: monochrome terminal theme; remembered between runs (index.html applies it before first paint)
function showMonoBtn() {   // the button names the mode it switches TO
  const on = document.body.classList.contains('mono');
  $('#monobtn').textContent = on ? 'COLOUR' : 'MONO';
  $('#monobtn').title = on ? 'Back to the colour neon theme (M)' : 'Monochrome mode: plain grey-on-black, fewer colours (M)';
}
function setMono(on) {
  document.body.classList.toggle('mono', on);
  showMonoBtn();
  try { localStorage.setItem('vrgsplatt.mono', on ? '1' : '0'); } catch (e) { }
}
$('#monobtn').onclick = () => setMono(!document.body.classList.contains('mono'));
showMonoBtn();

// headset that captured a model (host: "QUEST", "PICO" or "")
const HS_COLOR = { QUEST: 'var(--cyan)', PICO: 'var(--teal)' };
const hsTag = (h) => h ? `<span class="tag" style="--c:${HS_COLOR[h] || 'var(--purple)'}" title="Captured with a ${h === 'QUEST' ? 'Meta Quest' : esc(h)} headset">${esc(h)}</span>` : '';
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
// "sort by": trained (newest model first) or recorded (newest capture first; from the yyyyMMdd_HHmmss in the name)
let libSort = localStorage.getItem('vrg.libSort') || 'trained';
const recordedOf = (it) => {
  const m = /(\d{4})(\d\d)(\d\d)_(\d\d)(\d\d)(\d\d)/.exec(it.name);
  return m ? `${m[1]}-${m[2]}-${m[3]} ${m[4]}:${m[5]}` : '';
};
function showSort() { $('#sortbtn').textContent = libSort === 'recorded' ? 'SORT: RECORDED' : 'SORT: TRAINED'; }
$('#sortbtn').onclick = () => {
  libSort = libSort === 'recorded' ? 'trained' : 'recorded';
  localStorage.setItem('vrg.libSort', libSort);
  showSort();
  if (library) renderLibrary({ items: library, roots: lastRoots });
};
showSort();
function renderLibrary(msg) {
  library = msg.items.slice().sort((a, b) => libSort === 'recorded'
    ? (recordedOf(b) || b.trained).localeCompare(recordedOf(a) || a.trained)
    : b.trained.localeCompare(a.trained));
  if (msg.exporting === false) exporting = null;
  $('#roots').textContent = msg.roots.length ? 'SCANNING  ' + msg.roots.join('   ·   ') : 'NO DATASET FOLDERS FOUND, USE ADD FOLDER';
  $('#roots').title = msg.roots.join('\n');
  const list = $('#list');
  if (!library.length) {
    list.innerHTML = '<div class="empty">NO TRAINED MODELS FOUND<br>ADD YOUR VRGSplatt\\datasets FOLDER, OR OPEN / DROP A .PLY SPLAT</div>';
    return;
  }
  list.innerHTML = library.map((it, i) => {
    const splat = it.kind === 'splat';
    const scan = it.kind === 'scan';   // SCAN dataset: its newest export/*.ply (Brush), found in a library folder
    const busy = exporting === it.path;
    const info = scan
      ? `${esc(it.format)}${it.count ? ` · <b>${it.count.toLocaleString()}</b> SPLATS` : ''} · ${esc(it.file)}${recordedOf(it) ? ` · RECORDED ${recordedOf(it)}` : ''} · TRAINED ${esc(it.trained)}`
      : splat
      ? `${esc(it.format)}${it.count ? ` · <b>${it.count.toLocaleString()}</b> SPLATS` : ''} · OPENED ${esc(it.trained)}`
      : it.exported
        ? `<b>${it.frames}</b> FRAMES · <b>${it.count.toLocaleString()}</b> SPLATS · <b>${(it.frames / it.fps).toFixed(1)} s</b>${recordedOf(it) ? ` · RECORDED ${recordedOf(it)}` : ''} · TRAINED ${esc(it.trained)}`
        : `NOT EXPORTED YET · TRAINED ${esc(it.trained)}${it.videos ? ` · ${it.videos} VIDEOS` : ''}`;
    const acts = scan
      ? '<button class="btn magenta" data-act="open">VIEW</button>'
      : splat
      ? `<button class="btn icon purple" data-act="forget" title="Remove from this list (the file stays)"><svg viewBox="0 0 24 24"><path d="M6 6l12 12M18 6L6 18"/></svg></button>
         ${it.exported ? '<button class="btn magenta" data-act="open">VIEW</button>' : ''}`
      : `${busy ? '<button class="btn orange" data-act="cancel">CANCEL</button>'
          : `<button class="btn ${it.exported ? 'purple' : 'orange'}" data-act="export" ${exporting ? 'disabled' : ''}>${it.exported ? 'RE-EXPORT' : 'EXPORT'}</button>`}
         ${it.exported ? '<button class="btn magenta" data-act="open">VIEW</button>' : ''}`;
    return `<div class="item ${it.exported ? 'ready' : ''}" data-i="${i}" title="${esc(it.path)}">
      <div class="badge">${scan ? 'SCAN' : splat ? '3D' : it.rig ? 'RIG' : '4D'}</div>
      <div class="meta"><div class="n">${esc(it.name)}${hsTag(it.headset)}</div><div class="d">${info}</div>
        <div class="prog" style="display:${busy ? 'block' : 'none'}"><i></i></div><div class="log"></div></div>
      <div class="acts">
        <button class="btn icon purple" data-act="reveal" title="Show in Explorer"><svg viewBox="0 0 24 24"><path d="M3 7h6l2 2h10v10H3z"/></svg></button>
        ${acts}
      </div></div>`;
  }).join('');
}
$('#list').addEventListener('click', (e) => {
  const b = e.target.closest('button'); if (!b) return;
  const it = library[+b.closest('.item').dataset.i];
  const act = b.dataset.act;
  if (act === 'open') send({ type: 'open', path: it.path });
  else if (act === 'reveal') send({ type: 'reveal', path: it.path });
  else if (act === 'forget') send({ type: 'forget', path: it.path });
  else if (act === 'cancel') send({ type: 'cancelExport' });
  else if (act === 'export') {
    exporting = it.path; renderLibrary({ items: library, roots: lastRoots });
    send({ type: 'export', path: it.path });
  }
});
$('#list').addEventListener('dblclick', (e) => {
  const el = e.target.closest('.item'); if (!el || e.target.closest('button')) return;
  const it = library[+el.dataset.i]; if (it.exported) send({ type: 'open', path: it.path });
});

function exportRow(path) {
  const i = library.findIndex((it) => it.path === path);
  return i < 0 ? null : document.querySelector(`.item[data-i="${i}"]`);
}

let toastTimer = null;
function toast(msg, ms = 4500) {
  const el = $('#toast'); el.textContent = msg; el.classList.add('show');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove('show'), ms);
}

// drag a .ply / .splat (or a dataset folder) onto the window
let dragDepth = 0;
const hasFiles = (e) => e.dataTransfer && [...e.dataTransfer.types].includes('Files');
window.addEventListener('dragenter', (e) => { if (!hasFiles(e)) return; e.preventDefault(); dragDepth++; document.body.classList.add('dragover'); });
window.addEventListener('dragleave', () => { if (--dragDepth <= 0) { dragDepth = 0; document.body.classList.remove('dragover'); } });
window.addEventListener('dragover', (e) => { if (hasFiles(e)) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } });
window.addEventListener('drop', (e) => {
  e.preventDefault(); dragDepth = 0; document.body.classList.remove('dragover');
  const files = [...((e.dataTransfer && e.dataTransfer.files) || [])];
  if (files.length && host && host.postMessageWithAdditionalObjects) host.postMessageWithAdditionalObjects({ type: 'dropFiles' }, files);
});

// ------------------------------------------------------------------ TRAINING tab: pull + train headset captures
let tsessions = [], tsel = new Set(), tbusy = false;
$('#trainbtn').onclick = () => {
  const on = !$('#panel').classList.contains('train');
  $('#panel').classList.toggle('train', on);
  $('#trainbtn').textContent = on ? 'LIBRARY' : 'TRAINING';
  if (on) send({ type: 'trainingScan' });
};
$('#trefresh').onclick = () => send({ type: 'trainingScan' });
$('#tpull').onclick = () => send({ type: 'pull' });
$('#tcaps').onclick = () => send({ type: 'chooseCaptures' });
$('#tcapsline').onclick = () => send({ type: 'revealCaptures' });
// Wi-Fi: find headsets showing SEND TO COMPUTER, ask for the code on their screen, copy new captures
$('#twifi').onclick = () => {
  if (tbusy) { toast('A job is already running'); return; }
  $('#twifi').disabled = true; $('#twifi').textContent = 'SEARCHING…';
  send({ type: 'wifiFind' });
};
function wifiFound(m) {
  $('#twifi').disabled = false; $('#twifi').textContent = 'WI-FI';
  const hs = m.headsets || [];
  if (!hs.length) {
    const why = m.error ? m.error + '\n\n' : (m.typed ? '' : 'No headset answered on this network.\n\n');
    const addr = prompt(why + 'In the headset, open VRGSPLATT and press GRIP (SEND TO COMPUTER). Both must be on the same Wi-Fi.\n\n' +
      'If it still is not found, type the HEADSET ADDRESS shown there (e.g. 192.168.1.23):', '');
    if (addr && addr.trim()) { $('#twifi').disabled = true; $('#twifi').textContent = 'SEARCHING…'; send({ type: 'wifiFind', address: addr.trim() }); }
    return;
  }
  let h = hs[0];
  if (hs.length > 1) {
    const pick = prompt('Headsets found:\n' + hs.map((x, i) => `${i + 1}.  ${x.name}  (${x.host})`).join('\n') + '\n\nCopy from which one? Type its number:', '1');
    h = hs[(parseInt(pick, 10) || 0) - 1];
    if (!h) return;
  }
  const code = prompt(`${h.name} found at ${h.host}.\n\nType the 4-digit code shown in the headset:`, '');
  if (code && code.trim()) send({ type: 'wifiPull', host: h.host, port: h.port, code: code.trim(), name: h.name });
}
$('#tjcancel').onclick = () => send({ type: 'jobCancel' });
$('#tjshow').onclick = () => {
  const log = $('#tjlog'); log.hidden = !log.hidden;
  $('#tjshow').textContent = log.hidden ? 'SHOW LOG' : 'HIDE LOG';
  if (!log.hidden) log.scrollTop = log.scrollHeight;
};
function hms(s) {
  s = Math.max(0, Math.round(s)); const h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60);
  return h ? `${h} h ${String(m).padStart(2, '0')} min` : m ? `${m} min` : `${s} s`;
}
$('#tjcopy').onclick = () => {
  const text = $('#tjlog').textContent;
  if (!text.trim()) { toast('The log is empty'); return; }
  send({ type: 'copyText', text });
};
$('#trig').onclick = () => {
  // first = reference: the Quest clip if there is one; each clip uses the newest SCAN of its headset before it
  const clips = [...tsel].map((n) => tsessions.find((s) => s.name === n)).filter(Boolean)
    .sort((a, b) => (a.device === 'QUEST' ? -1 : 0) - (b.device === 'QUEST' ? -1 : 0));
  if (clips.length !== 2) return;
  const list = [];
  for (const c of clips) {
    const scan = tsessions.filter((s) => s.device === c.device && s.mode !== '4d' && s.name < c.name).sort((a, b) => b.name.localeCompare(a.name))[0];
    list.push(scan ? scan.name : c.name, c.name);
  }
  send({ type: 'trainRig', sessions: list, depth: $('#tdepth').checked });
};
function renderTraining(m) {
  tsessions = m.sessions || []; tbusy = !!m.busy;
  for (const n of [...tsel]) if (!tsessions.some((s) => s.name === n && s.mode === '4d')) tsel.delete(n);
  const hs = m.headsets || [];
  $('#thead').innerHTML = m.error ? esc(m.error) : 'HEADSETS: ' + [...new Set(['QUEST', 'PICO', ...hs.map((h) => h.model)])].map((k) => `<b class="${hs.some((h) => h.model === k) ? '' : 'off'}">${esc(k)} ${hs.some((h) => h.model === k) ? '●' : '○'}</b>`).join(' &nbsp; ');
  $('#tjcancel').hidden = !tbusy;
  $('#tcapsline').innerHTML = m.captures ? `<b>SAVING CAPTURES TO</b> &nbsp;${esc(m.captures)}` : '';
  if (tbusy && m.jobName) $('#tjname').textContent = m.jobName.toUpperCase();
  const list = $('#tlist');
  if (!tsessions.length) { list.innerHTML = '<div class="empty">NO CAPTURES YET<br>PRESS WI-FI (HEADSET: GRIP › SEND TO COMPUTER), OR PLUG IN A HEADSET AND PRESS PULL FROM HEADSETS</div>'; updateRigBtn(); return; }
  list.innerHTML = tsessions.map((s, i) => {
    const four = s.mode === '4d';
    const d = `${s.name.replace(/^(\d{4})(\d\d)(\d\d)_(\d\d)(\d\d)(\d\d).*$/, '$3/$2/$1 $4:$5')}`;
    const tags = [s.depth ? '<span class="tag" style="--c:var(--teal)">DEPTH</span>' : '', s.clap ? '<span class="tag" style="--c:var(--magenta)">CLAP</span>' : '',
      s.exported ? '<span class="tag" style="--c:var(--green)">IN LIBRARY</span>' : s.trained ? '<span class="tag" style="--c:var(--cyan)">TRAINED</span>' : ''].join('');
    return `<div class="item ${s.exported ? 'ready' : ''}" data-i="${i}" title="${esc(s.path)}">
      <div class="badge">${four ? '4D' : 'SCAN'}</div>
      <div class="meta"><div class="n">${esc(s.name)}${tags}</div>
        <div class="d"><b>${esc(s.device)}</b> · ${d} · <b>${s.images}</b> IMAGES${four ? '' : ' · 3D (BRUSH)'}</div></div>
      <div class="acts">
        ${four ? `<label class="tick" title="Tick two clips (one per headset) for TRAIN RIG"><input type="checkbox" data-act="sel" ${tsel.has(s.name) ? 'checked' : ''}>RIG</label>` : ''}
        <button class="btn icon purple" data-act="reveal" title="Show in Explorer"><svg viewBox="0 0 24 24"><path d="M3 7h6l2 2h10v10H3z"/></svg></button>
        ${s.exported ? '<button class="btn magenta" data-act="view">VIEW</button>' : ''}
        <button class="btn ${s.trained ? 'purple' : 'orange'}" data-act="train" ${tbusy ? 'disabled' : ''}>${s.trained ? 'RETRAIN' : 'TRAIN'}</button>
      </div></div>`;
  }).join('');
  updateRigBtn();
}
function updateRigBtn() {
  $('#trig').disabled = tbusy || tsel.size !== 2;
  $('#trig').textContent = `TRAIN RIG (${tsel.size}/2)`;
}
$('#tlist').addEventListener('click', (e) => {
  const el = e.target.closest('[data-act]'); if (!el) return;
  const s = tsessions[+el.closest('.item').dataset.i];
  const act = el.dataset.act;
  if (act === 'sel') { if (el.checked) tsel.add(s.name); else tsel.delete(s.name); updateRigBtn(); return; }
  if (act === 'reveal') send({ type: 'reveal', path: s.path });
  else if (act === 'view') send({ type: 'open', path: s.dataset });
  else if (act === 'train') {
    if (s.mode === '4d') send({ type: 'train4d', session: s.name, depth: $('#tdepth').checked });
    else send({ type: 'trainScan', session: s.name });
  }
});
function jobLog(line) {
  const el = $('#tjlog');
  el.textContent += line + '\n';
  if (el.textContent.length > 20000) el.textContent = el.textContent.slice(-15000);
  el.scrollTop = el.scrollHeight;
}

// ------------------------------------------------------------------ host messages
let lastRoots = [];
function onHost(m) {
  switch (m.type) {
    case 'library': lastRoots = m.roots; renderLibrary(m); break;
    case 'opened': openModel(m.name, m.nonce, m.path, m.headset); break;
    case 'error': toast(m.message); break;
    case 'training': renderTraining(m); break;
    case 'wifiFound': wifiFound(m); break;
    case 'jobStarted':
      tbusy = true; $('#tjname').textContent = m.name.toUpperCase(); $('#tjstat').textContent = 'RUNNING';
      $('#tjbar').style.width = '0%'; $('#tjlog').textContent = ''; $('#tjcancel').hidden = false;
      $('#tjpct').textContent = '0%'; $('#tjdetail').textContent = ''; $('#tjel').textContent = ''; $('#tjleft').textContent = 'ESTIMATING TIME LEFT';
      document.querySelectorAll('#tlist [data-act="train"]').forEach((b) => b.disabled = true); updateRigBtn();
      break;
    case 'jobLine': jobLog(m.line); break;
    case 'copied': toast(m.ok ? 'Log copied to the clipboard' : 'Could not copy: ' + m.message, 2500); break;
    case 'jobProgress':
      if (!tbusy) break;
      $('#tjbar').style.width = (100 * m.pct) + '%';
      $('#tjpct').textContent = Math.floor(100 * m.pct) + '%';
      $('#tjstat').textContent = `STEP ${m.step} / ${m.steps}  ·  ${m.stage}`;
      $('#tjdetail').textContent = m.detail || '';
      $('#tjel').textContent = hms(m.elapsed) + ' ELAPSED';
      $('#tjleft').textContent = m.left < 60 ? 'ALMOST DONE' : 'ABOUT ' + hms(m.left).toUpperCase() + ' LEFT';
      break;
    case 'jobDone':
      tbusy = false; $('#tjstat').textContent = m.ok ? 'DONE' : 'FAILED'; $('#tjcancel').hidden = true;
      if (m.ok) { $('#tjbar').style.width = '100%'; $('#tjpct').textContent = '100%'; }
      $('#tjleft').textContent = m.ok ? 'FINISHED' : 'STOPPED'; $('#tjdetail').textContent = m.message;
      if (!m.ok && $('#tjlog').hidden) $('#tjshow').click();   // failed: show what went wrong
      jobLog(m.message); toast(m.message, 6000);
      break;
    case 'fullscreen': isFull = m.on; break;
    case 'loadProgress':
      $('#ltext').textContent = 'OPENING ' + m.name.toUpperCase();
      $('#loading').style.display = 'block';
      $('#lpct').textContent = Math.round(m.pct * 100) + '%';
      $('#lbar').style.width = m.pct * 100 + '%';
      break;
    case 'loadFailed': $('#loading').style.display = 'none'; toast(m.message, 10000); break;
    case 'videoReady': if (videoWaiter) { videoWaiter({ ok: true, path: m.path }); videoWaiter = null; } break;
    case 'videoCancelled': if (videoWaiter) { videoWaiter({ ok: false, message: m.message }); videoWaiter = null; } break;
    case 'videoDone':
      renderVideoPanel();
      toast(m.ok ? 'Video saved: ' + m.path : 'Video export failed:\n' + m.message, m.ok ? 7000 : 12000);
      break;
    case 'exportProgress': {
      exporting = m.path;
      const row = exportRow(m.path); if (!row) break;
      const prog = row.querySelector('.prog'), log = row.querySelector('.log');
      prog.style.display = 'block';
      if (m.total > 0) prog.firstElementChild.style.width = (m.done / m.total * 100) + '%';
      log.style.display = 'block';
      log.textContent = m.total > 0 ? `EXPORTING FRAME ${m.done} / ${m.total}` : m.line;
      break;
    }
    case 'exportDone':
      exporting = null;
      toast(m.ok ? 'Export finished. Press VIEW to open it.' : 'Export failed:\n' + m.message, m.ok ? 4000 : 12000);
      break;
  }
}
if (host) host.addEventListener('message', (e) => onHost(e.data));

// ------------------------------------------------------------------ boot
if (!gl) { $('#nogl').style.display = 'grid'; }
else {
  try { initGL(); } catch (e) { $('#nogl').style.display = 'grid'; $('#nogl p').textContent = String(e.message || e); }
  requestAnimationFrame(tick);
  send({ type: 'ready' });
}
