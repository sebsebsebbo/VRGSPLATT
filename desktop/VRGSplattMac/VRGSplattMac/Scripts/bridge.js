// VRGSPLATT macOS: injected at document start. Gives viewer.js the WebView2 host API it expects
// (window.chrome.webview) on top of WKWebView's script message handler, so web/ runs unchanged.
(() => {
  'use strict';
  const listeners = [];
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    postMessage: (m) => window.webkit.messageHandlers.host.postMessage(JSON.stringify(m)),
    addEventListener: (type, f) => { if (type === 'message') listeners.push(f); },
    removeEventListener: (type, f) => { const i = listeners.indexOf(f); if (i >= 0) listeners.splice(i, 1); },
    // no postMessageWithAdditionalObjects: dropped files are handled natively by the app
  };
  window.__fromHost = (data) => {
    for (const f of listeners.slice()) { try { f({ data }); } catch (e) { console.error(e); } }
  };

  // Cmd works like Ctrl (keyframe jumps Ctrl/Cmd + arrows; Cmd+W/Q don't start WASD/QE movement)
  const ctrl = Object.getOwnPropertyDescriptor(KeyboardEvent.prototype, 'ctrlKey');
  if (ctrl && ctrl.get) {
    Object.defineProperty(KeyboardEvent.prototype, 'ctrlKey', {
      configurable: true, enumerable: true,
      get() { return ctrl.get.call(this) || this.metaKey; },
    });
  }
})();
