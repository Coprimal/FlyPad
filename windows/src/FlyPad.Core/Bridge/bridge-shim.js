// The WebView2 side of the editor bridge, injected before the page's scripts run (see EditorBridge.cs).
//
// Page -> host: the page posts to `window.webkit.messageHandlers.flypad` (editor/src/main.ts), which WebView2 does not
// have; this shim forwards those messages to `chrome.webview.postMessage`.
// Host -> page: the host posts `{type: '__call', id, name, args}`; the shim calls `window.flypad[name](...args)` for
// allow-listed names only, awaits the result and posts `{type: '__reply', id, ok: true, value}` or
// `{type: '__reply', id, ok: false, error}`. No string from the host is ever evaluated.
// Host shortcuts: while WebView2 has the focus, the XAML host never sees its keys. The shim takes exactly Ctrl+T,
// Ctrl+Shift+T, Ctrl+W, Ctrl+S, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1..Ctrl+9, Alt+Z, Ctrl+Shift+E (toggle the sidebar),
// Ctrl+Shift+O (open a folder) and Ctrl+Shift+F (search) in a capture-phase `keydown` (before the editor; not while
// composing, and not the auto-repeats of T, W, S, E, O and F) and posts
// `{type: 'key', key: 't'|'w'|'s'|'tab'|'1'..'9'|'z'|'e'|'o'|'f', ctrl, shift, alt}`. Every other key is left to the
// page (Ctrl+F: its find).
// Letters match by the character typed (`event.key`), as on macOS, so they follow AZERTY, QWERTZ and Dvorak;
// `event.code` stands in only when the key types no Latin letter (Cyrillic, Greek, Hebrew...): a Latin letter outside
// a-z (BÉPO's é on the physical W key) is that letter, never the physical key's. Digits and Tab match by `event.code`
// (AZERTY types its digits with Shift).
;(() => {
  'use strict'
  if (window.top !== window || window.__flypadShim) return
  Object.defineProperty(window, '__flypadShim', { value: true })

  const webview = () => window.chrome && window.chrome.webview
  if (!webview()) return
  window.__flypadCtrlOpensLinks = true // editor/src/main.ts: Ctrl-click opens links (macOS keeps Cmd-click only)

  const webkit = (window.webkit = window.webkit || {})
  const handlers = (webkit.messageHandlers = webkit.messageHandlers || {})
  if (!handlers.flypad) handlers.flypad = { postMessage: (message) => webview().postMessage(message) }

  // The letter a keydown means, lowercase: the one typed, else (no Latin letter) the one on the physical key.
  const letter = ({ key, code }) => {
    if (/^[a-z]$/i.test(key)) return key.toLowerCase()
    if (/^\p{Script=Latin}$/u.test(key)) return null
    const physical = /^Key([A-Z])$/.exec(code)
    return physical ? physical[1].toLowerCase() : null
  }

  // The host shortcut a keydown is, or null. Exact modifier sets: Ctrl+Alt (AltGr) and Meta never match.
  const shortcut = (event) => {
    if (event.metaKey || event.isComposing) return null
    const { code, ctrlKey: ctrl, shiftKey: shift, altKey: alt } = event
    if (code === 'Tab') return ctrl && !alt ? 'tab' : null
    const digit = /^Digit([1-9])$/.exec(code)
    if (digit) return ctrl && !shift && !alt ? digit[1] : null
    const char = letter(event)
    if (char === 't') return ctrl && !alt && !event.repeat ? 't' : null
    if (char === 'w') return ctrl && !shift && !alt && !event.repeat ? 'w' : null
    if (char === 's') return ctrl && !shift && !alt && !event.repeat ? 's' : null
    if (char === 'z') return alt && !ctrl && !shift ? 'z' : null
    if (char === 'e') return ctrl && shift && !alt && !event.repeat ? 'e' : null
    if (char === 'o') return ctrl && shift && !alt && !event.repeat ? 'o' : null
    if (char === 'f') return ctrl && shift && !alt && !event.repeat ? 'f' : null
    return null
  }

  window.addEventListener('keydown', (event) => {
    const key = shortcut(event)
    if (!key) return
    event.preventDefault()
    event.stopPropagation()
    webview().postMessage({ type: 'key', key, ctrl: event.ctrlKey, shift: event.shiftKey, alt: event.altKey })
  }, true)

  // debugInsert exists on window.flypad only once an `open` passed `debug` (Debug builds).
  const ALLOWED = new Set([
    'open', 'activate', 'replace', 'setMode', 'setWrap', 'setTheme',
    'flush', 'close', 'focus', 'headings', 'scrollToHeading', 'revealMatch', 'debugInsert',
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
