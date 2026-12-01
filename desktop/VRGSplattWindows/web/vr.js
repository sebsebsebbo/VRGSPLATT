// VRGSPLATT SteamVR: the VRGSPLATT Windows splat player in a PC VR headset through WebXR.
// The Windows app serves this page on http://localhost (a secure context, so WebXR works) and opens it in
// Edge or Chrome, which render through the active OpenXR runtime (SteamVR, Oculus/Meta Link, WMR...).
// Same frame format and shaders as viewer.js; per eye the WebXR projection/view are converted to the
// renderer's OpenCV-style camera (x right, y down, z forward).
'use strict';
const $ = (s) => document.querySelector(s);
const canvas = $('#gl');
const gl = canvas.getContext('webgl2', { antialias: false, premultipliedAlpha: true, alpha: true, xrCompatible: true });

// ------------------------------------------------------------------ shaders (as viewer.js)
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
  cov2d[0][0] += 1.2; cov2d[1][1] += 1.2;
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

let prog, uProj, uView, uFocal, uViewport, tex, indexBuf, vao;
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
  uProj = gl.getUniformLocation(prog, 'projection');
  uView = gl.getUniformLocation(prog, 'view');
  uFocal = gl.getUniformLocation(prog, 'focal');
  uViewport = gl.getUniformLocation(prog, 'viewport');
  vao = gl.createVertexArray();
  gl.bindVertexArray(vao);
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
  indexBuf = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, indexBuf);
  const aIdx = gl.getAttribLocation(prog, 'index');
  gl.enableVertexAttribArray(aIdx);
  gl.vertexAttribIPointer(aIdx, 1, gl.INT, 0, 0);
  gl.vertexAttribDivisor(aIdx, 1);
  gl.bindVertexArray(null);
}

// ------------------------------------------------------------------ math (column-major 4x4)
const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const mul = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const norm = (a) => mul(a, 1 / (Math.hypot(a[0], a[1], a[2]) || 1));
function mat4mul(a, b) {
  const o = new Float32Array(16);
  for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) {
    let s = 0; for (let k = 0; k < 4; k++) s += a[k * 4 + r] * b[c * 4 + k];
    o[c * 4 + r] = s;
  }
  return o;
}
const FLIP = new Float32Array([1, 0, 0, 0, 0, -1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1]); // OpenGL eye <-> OpenCV camera

// ------------------------------------------------------------------ placement: scene -> XR 'local' space
// p_xr = s * R (p - eye) + offset : R turns the capture's up to +Y and its view direction to -Z, so you start
// standing where the headset recorded, at life size (headset clips are metric).
const place = { R: null, eye: [0, 0, 0], s: 1, off: [0, 0, 0] };
let camViews = [], camIndex = 0;
function placeFromView(c) {
  const up = norm(c.up), f = sub(c.target, c.eye);
  let h = sub(f, mul(up, dot(f, up)));
  if (Math.hypot(...h) < 1e-6) h = Math.abs(up[0]) < 0.9 ? cross(up, [1, 0, 0]) : cross(up, [0, 1, 0]);
  h = norm(h);
  // rows: x = h x up, y = up, z = -h
  place.R = [cross(h, up), up, mul(h, -1)];
  place.eye = c.eye.slice();
  place.s = 1;
  place.off = headPos ? headPos.slice() : [0, 0, 0];
}
function sceneToXR() {
  const [x, y, z] = place.R, s = place.s, e = place.eye;
  const t = [0, 1, 2].map((i) => place.off[i] - s * dot(place.R[i], e));
  return new Float32Array([s * x[0], s * y[0], s * z[0], 0, s * x[1], s * y[1], s * z[1], 0,
    s * x[2], s * y[2], s * z[2], 0, t[0], t[1], t[2], 1]);
}
/** Scale the scene by k about XR point c (keeps what is at c in place). */
function scaleAbout(k, c) {
  place.s *= k;
  place.off = [0, 1, 2].map((i) => c[i] + (place.off[i] - c[i]) * k);
}

// ------------------------------------------------------------------ model
let meta = null, frames = [], loaded = 0, t = 0, shownData = -1, playing = true, shuttle = 0;
let sortIdx, sizeList, counts = new Uint32Array(65536), starts = new Uint32Array(65536), sortDir = null, needSort = false;
const nTL = () => meta.static ? meta.timeline : meta.frames;
const dataIdx = (fi) => meta.static ? 0 : fi;
const curFrame = () => Math.min(nTL() - 1, Math.max(0, Math.floor(t)));

function sortFrame(fr, dir) {
  const n = meta.count, f = new Float32Array(fr.buffer, fr.byteOffset, fr.length);
  const [v2, v6, v10] = dir;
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
  for (let i = 0; i < n; i++) sortIdx[starts[sizeList[i]]++] = i;
  gl.bindBuffer(gl.ARRAY_BUFFER, indexBuf);
  gl.bufferData(gl.ARRAY_BUFFER, sortIdx, gl.DYNAMIC_DRAW);
  sortDir = dir;
}
function uploadFrame(d) {
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, meta.texWidth, meta.texHeight, gl.RGBA_INTEGER, gl.UNSIGNED_INT, frames[d]);
  shownData = d; needSort = true;
}

async function loadModel() {
  const nonce = Date.now();
  try { meta = await (await fetch(`data/meta.json?v=${nonce}`)).json(); }
  catch { setStatus('NO MODEL OPEN', 'Open a model in VRGSPLATT Windows first, then press VR there again.'); return; }
  $('#name').textContent = (meta.name || '').toUpperCase();
  $('#count').textContent = meta.count.toLocaleString() + ' SPLATS' + (meta.static ? ' · 3D' : ` · ${meta.frames} FRAMES`);
  frames = new Array(meta.frames);
  sortIdx = new Uint32Array(meta.count); sizeList = new Int32Array(meta.count);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA32UI, meta.texWidth, meta.texHeight, 0, gl.RGBA_INTEGER, gl.UNSIGNED_INT, null);
  camViews = (meta.cameras && meta.cameras.length) ? meta.cameras : [{ name: 'start', ...meta.camera }];
  placeFromView(camViews[0]);
  let next = 0;
  const worker = async () => {
    while (next < meta.frames) {
      const k = next++;
      try { frames[k] = new Uint32Array(await (await fetch(`data/f${String(k).padStart(5, '0')}.bin?v=${nonce}`)).arrayBuffer()); } catch { }
      loaded++;
      $('#bar').style.width = (100 * loaded / meta.frames) + '%';
      $('#pct').textContent = Math.round(100 * loaded / meta.frames) + '%';
    }
  };
  setStatus('LOADING FRAMES', '');
  await Promise.all([worker(), worker(), worker(), worker()]);
  setStatus('READY', '');
  $('#enter').disabled = !xrSupported;
}
function setStatus(a, b) { $('#status').textContent = a; $('#hint').textContent = b; }

// ------------------------------------------------------------------ WebXR
let xrSupported = false, session = null, refSpace = null, headPos = null;
const pads = { left: null, right: null };
const prevBtn = { left: [], right: [] };
const grip = { left: null, right: null };   // controller position when the grip went down

async function checkXR() {
  if (!navigator.xr) { setStatus('NO WEBXR', 'Open this page in Microsoft Edge or Google Chrome.'); return; }
  xrSupported = await navigator.xr.isSessionSupported('immersive-vr').catch(() => false);
  if (!xrSupported) setStatus('NO VR HEADSET', 'Start SteamVR (set it as the OpenXR runtime) and reload this page.');
}

async function enterVR() {
  if (session) { session.end(); return; }
  session = await navigator.xr.requestSession('immersive-vr', { optionalFeatures: ['local-floor'] });
  await gl.makeXRCompatible();
  session.updateRenderState({ baseLayer: new XRWebGLLayer(session, gl, { antialias: false, alpha: true }), depthNear: 0.02, depthFar: 1000 });
  refSpace = await session.requestReferenceSpace('local');
  session.addEventListener('end', () => { session = null; $('#enter').textContent = 'ENTER VR'; });
  $('#enter').textContent = 'EXIT VR';
  headPos = null;
  lastT = performance.now();
  session.requestAnimationFrame(onXRFrame);
}

let lastT = 0;
function onXRFrame(now, frame) {
  const s = frame.session;
  s.requestAnimationFrame(onXRFrame);
  const dt = Math.min(0.1, (now - lastT) / 1000); lastT = now;
  const pose = frame.getViewerPose(refSpace);
  if (!pose) return;
  const hp = pose.transform.position;
  if (!headPos) { headPos = [hp.x, hp.y, hp.z]; if (meta) placeFromView(camViews[camIndex]); }
  headPos = [hp.x, hp.y, hp.z];
  handleInput(frame, pose, dt);

  if (meta) {
    const dir = shuttle || (playing ? 1 : 0);
    if (dir && !meta.static) {
      const N = nTL(), prev = t;
      t = (((t + dir * dt * meta.fps) % N) + N) % N;
      if (!frames[dataIdx(curFrame())]) t = prev;
    }
    const d = dataIdx(curFrame());
    if (d !== shownData && frames[d]) uploadFrame(d);
  }

  const layer = s.renderState.baseLayer;
  renderPose(pose, layer.framebuffer, (v) => layer.getViewport(v));
}

function renderPose(pose, fb, getViewport) {
  gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
  gl.clearColor(0.027, 0.043, 0.118, 0);   // VRGSPLATT navy
  gl.clear(gl.COLOR_BUFFER_BIT);
  if (!meta || shownData < 0) return;

  const W = sceneToXR();
  // sort once per frame for the head direction (both eyes look almost the same way)
  const headView = mat4mul(FLIP, mat4mul(pose.transform.inverse.matrix, W));
  const l = Math.hypot(headView[2], headView[6], headView[10]) || 1;
  const hd = [headView[2] / l, headView[6] / l, headView[10] / l];
  if (needSort || !sortDir || dot(sortDir, hd) < 0.9995) { sortFrame(frames[shownData], hd); needSort = false; }

  gl.useProgram(prog);
  gl.bindVertexArray(vao);
  gl.uniform1i(gl.getUniformLocation(prog, 'u_tex'), 0);
  gl.activeTexture(gl.TEXTURE0);
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.disable(gl.DEPTH_TEST);
  gl.enable(gl.BLEND);
  gl.blendFuncSeparate(gl.ONE_MINUS_DST_ALPHA, gl.ONE, gl.ONE_MINUS_DST_ALPHA, gl.ONE);
  gl.blendEquationSeparate(gl.FUNC_ADD, gl.FUNC_ADD);
  for (const view of pose.views) {
    const vp = getViewport(view);
    gl.viewport(vp.x, vp.y, vp.width, vp.height);
    const P = view.projectionMatrix;
    gl.uniformMatrix4fv(uProj, false, mat4mul(P, FLIP));
    gl.uniformMatrix4fv(uView, false, mat4mul(FLIP, mat4mul(view.transform.inverse.matrix, W)));
    gl.uniform2f(uFocal, P[0] * vp.width / 2, P[5] * vp.height / 2);
    gl.uniform2f(uViewport, vp.width, vp.height);
    gl.drawArraysInstanced(gl.TRIANGLE_FAN, 0, 4, meta.count);
  }
  gl.bindVertexArray(null);
}

// Controls (either hand where it makes sense):
//   right trigger      play / pause            right stick left/right  scrub (hold)
//   right stick up/dn  scale the world          left stick             walk (head direction)
//   grip (hold)        grab and move the world  A / X                  reset to the capture view
//   B / Y              next headset camera view
function handleInput(frame, pose, dt) {
  const q = pose.transform.orientation;
  // head yaw forward on the floor plane
  const fwd = [-(2 * (q.x * q.z + q.w * q.y)), 0, -(1 - 2 * (q.x * q.x + q.y * q.y))];
  const f = norm(fwd), r = [-f[2], 0, f[0]];
  shuttle = 0;
  for (const src of frame.session.inputSources) {
    const hand = src.handedness === 'left' ? 'left' : 'right';
    const gp = src.gamepad;
    if (!gp) continue;
    const b = gp.buttons.map((x) => x.pressed);
    const was = prevBtn[hand];
    const pressed = (i) => b[i] && !was[i];
    const sx = gp.axes[2] || 0, sy = gp.axes[3] || 0;
    const dz = (v) => Math.abs(v) > 0.2 ? v : 0;
    if (hand === 'right') {
      if (pressed(0)) playing = !playing;
      if (dz(sx)) shuttle = Math.sign(sx) * (Math.abs(sx) > 0.8 ? 2 : 0.5);
      if (dz(sy) && headPos) scaleAbout(Math.exp(-sy * dt * 0.8), headPos);
    } else {
      const speed = 1.2 * dt;
      // moving the viewer forward = moving the world backward
      place.off = [0, 1, 2].map((i) => place.off[i] - (f[i] * -dz(sy) + r[i] * dz(sx)) * speed);
    }
    if (pressed(4) && meta) placeFromView(camViews[camIndex]);
    if (pressed(5) && meta) { camIndex = (camIndex + 1) % camViews.length; placeFromView(camViews[camIndex]); }
    // grip: drag the world with the controller
    const gpose = src.gripSpace && frame.getPose(src.gripSpace, refSpace);
    if (b[1] && gpose) {
      const p = gpose.transform.position, cur = [p.x, p.y, p.z];
      if (grip[hand]) place.off = [0, 1, 2].map((i) => place.off[i] + cur[i] - grip[hand][i]);
      grip[hand] = cur;
    } else grip[hand] = null;
    prevBtn[hand] = b;
  }
}

// ------------------------------------------------------------------ desktop preview (?preview): one fake eye at the
// XR origin looking down -Z, to check placement and the eye conversion without a headset
function previewLoop() {
  canvas.style.cssText = 'display:block;position:fixed;inset:0;width:100%;height:100%';
  document.querySelector('.neon').style.display = 'none';
  const w = canvas.width = canvas.clientWidth, h = canvas.height = canvas.clientHeight;
  const f = 1 / Math.tan(Math.PI / 4), n = 0.02, fa = 1000;
  const P = new Float32Array([f * h / w, 0, 0, 0, 0, f, 0, 0, 0, 0, (fa + n) / (n - fa), -1, 0, 0, 2 * fa * n / (n - fa), 0]);
  const I = new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
  const view = { projectionMatrix: P, transform: { inverse: { matrix: I } } };
  const pose = { transform: { inverse: { matrix: I } }, views: [view] };
  const step = () => {
    if (meta) { const d = dataIdx(curFrame()); if (d !== shownData && frames[d]) uploadFrame(d); }
    renderPose(pose, null, () => ({ x: 0, y: 0, width: w, height: h }));
    requestAnimationFrame(step);
  };
  step();
}

// ------------------------------------------------------------------ boot
initGL();
$('#enter').onclick = () => enterVR().catch((e) => setStatus('COULD NOT START VR', String(e.message || e)));
if (location.search.includes('preview')) { headPos = [0, 0, 0]; loadModel().then(previewLoop); }
else (async () => { await checkXR(); await loadModel(); if (!xrSupported) $('#enter').disabled = true; })();
