// The WebView2 side of the editor bridge, injected before the page's scripts run (see EditorBridge.cs).
//
// Page -> host: the page posts to `window.webkit.messageHandlers.flypad` (editor/src/main.ts), which WebView2 does not
// have; this shim forwards those messages to `chrome.webview.postMessage`.
// Host -> page: the host posts `{type: '__call', id, name, args}`; the shim calls `window.flypad[name](...args)` for
// allow-listed names only, awaits the result and posts `{type: '__reply', id, ok: true, value}` or
// `{type: '__reply', id, ok: false, error}`. No string from the host is ever evaluated.
;(() => {
  'use strict'
  if (window.top !== window || window.__flypadShim) return
  Object.defineProperty(window, '__flypadShim', { value: true })

  const webview = () => window.chrome && window.chrome.webview
  if (!webview()) return

  const webkit = (window.webkit = window.webkit || {})
  const handlers = (webkit.messageHandlers = webkit.messageHandlers || {})
  if (!handlers.flypad) handlers.flypad = { postMessage: (message) => webview().postMessage(message) }

  // debugInsert exists on window.flypad only once an `open` passed `debug` (Debug builds).
  const ALLOWED = new Set([
    'open', 'activate', 'replace', 'setMode', 'setWrap', 'setTheme',
    'flush', 'close', 'focus', 'headings', 'scrollToHeading', 'debugInsert',
  ])

  const reply = (id, ok, payload) =>
    webview().postMessage(ok ? { type: '__reply', id, ok: true, value: payload } : { type: '__reply', id, ok: false, error: payload })

  const run = ({ id, name, args }) => {
    const bridge = window.flypad
    if (!bridge) {
      reply(id, false, 'window.flypad is not loaded')
      return
    }
    if (typeof bridge[name] !== 'function') {
      reply(id, false, `window.flypad.${name} is not available`)
      return
    }
    Promise.resolve()
      .then(() => bridge[name](...args))
      .then(
        (value) => reply(id, true, value),
        (error) => reply(id, false, String(error)),
      )
  }

  // main.ts assigns window.flypad synchronously in editor.js, a classic script at the end of <body>: it exists once
  // the DOM is loaded. Calls that arrive earlier wait for that.
  let waiting = document.readyState === 'loading' ? [] : null
  if (waiting) {
    document.addEventListener('DOMContentLoaded', () => {
      const calls = waiting
      waiting = null
      calls.forEach(run)
    }, { once: true })
  }

  webview().addEventListener('message', (event) => {
    const data = event.data
    if (data == null || typeof data !== 'object' || data.type !== '__call' || !Number.isSafeInteger(data.id)) return
    const call = { id: data.id, name: data.name, args: Array.isArray(data.args) ? data.args : [] }
    if (typeof call.name !== 'string' || !ALLOWED.has(call.name)) {
      reply(call.id, false, `unknown call ${String(call.name)}`)
      return
    }
    if (waiting) waiting.push(call)
    else run(call)
  })
})()
