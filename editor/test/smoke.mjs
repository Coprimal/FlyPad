// Headless contract test of the committed bundle: loads App/EditorWeb/editor.html in Playwright's WebKit (WKWebView,
// macOS) and Chromium (WebView2, Windows). Run with `npm run smoke` (the script sets PLAYWRIGHT_BROWSERS_PATH).
// A case with `engines` runs only in those engines.
// Drives the page through the bridge `window.flypad` (src/main.ts); with no native handler the page
// queues its messages in `window.__flypadOutbox`.
import { chromium, webkit } from 'playwright'
import { statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const webDir = join(here, '../../App/EditorWeb')
const pageURL = pathToFileURL(join(webDir, 'editor.html')).href
const shimPath = join(here, '../../windows/src/FlyPad.Core/Bridge/bridge-shim.js')

// Reset per engine.
let metrics = {}

function assert(condition, message) {
  if (!condition) throw new Error(message)
}

const markdownTab = (text, extra = {}) => ({ text, kind: 'markdown', filename: '', mode: 'wysiwyg', wrap: false, rev: 0, ...extra })
const codeTab = (text, filename, extra = {}) => ({ text, kind: 'code', filename, mode: 'wysiwyg', wrap: false, rev: 0, ...extra })

function open(page, tabId, options) {
  return page.evaluate(([id, o]) => window.flypad.open(id, o), [tabId, options])
}

function flush(page, tabId) {
  return page.evaluate((id) => window.flypad.flush(id ?? undefined), tabId ?? null)
}

function outbox(page, type) {
  return page.evaluate((t) => (window.__flypadOutbox ?? []).filter((m) => t == null || m.type === t), type ?? null)
}

// Per code block: wrap attribute, wrap buttons, CodeMirror wrapping, torn down (placeholder shown).
function blockStates(page) {
  return page.evaluate(() =>
    [...document.querySelectorAll('.milkdown-code-block')].map((block) => ({
      attr: block.getAttribute('data-flypad-wrap'),
      buttons: block.querySelectorAll(':scope > .flypad-wrap-button').length,
      wrapping: block.querySelector('.cm-content.cm-lineWrapping') != null,
      tornDown: block.querySelector('.milkdown-code-block-placeholder') != null,
    })),
  )
}

const longLine = (word) => `${word} ${'long '.repeat(80)}`
const twoBlocks = ['```js', longLine('const a = 1 //'), '```', '', '```', longLine('second'), '```', ''].join('\n')

// Tracks the listeners registered on window and document (page-wide leaks); count: __flypadListeners().
function countPageListeners() {
  const live = new Set()
  const add = EventTarget.prototype.addEventListener
  const remove = EventTarget.prototype.removeEventListener
  const capture = (options) => (typeof options === 'boolean' ? options : Boolean(options?.capture))
  const find = (target, type, listener, options) =>
    [...live].find((e) => e.target === target && e.type === type && e.listener === listener && e.capture === capture(options))
  EventTarget.prototype.addEventListener = function (type, listener, options) {
    if ((this === window || this === document) && listener && !find(this, type, listener, options)) {
      live.add({ target: this, type, listener, capture: capture(options) })
    }
    return add.call(this, type, listener, options)
  }
  EventTarget.prototype.removeEventListener = function (type, listener, options) {
    if (this === window || this === document) live.delete(find(this, type, listener, options))
    return remove.call(this, type, listener, options)
  }
  window.__flypadListeners = () => live.size
}

// A stand-in for WebView2's `window.chrome.webview`: captures what the page posts (JSON round trip, as WebView2
// serializes it) in `__webviewSent` and delivers host messages through `__webviewDispatch(data)`.
function fakeWebView() {
  const listeners = []
  window.__webviewSent = []
  window.chrome = window.chrome || {}
  window.chrome.webview = {
    postMessage: (message) => window.__webviewSent.push(JSON.parse(JSON.stringify(message))),
    addEventListener: (type, listener) => {
      if (type === 'message') listeners.push(listener)
    },
  }
  window.__webviewDispatch = (data) => listeners.forEach((listener) => listener({ data }))
}

function hostCall(page, id, name, args) {
  return page.evaluate(([i, n, a]) => window.__webviewDispatch({ type: '__call', id: i, name: n, args: a }), [id, name, args])
}

async function hostReply(page, id) {
  const handle = await page.waitForFunction(
    (i) => window.__webviewSent.find((m) => m.type === '__reply' && m.id === i),
    id,
    { timeout: 5000 },
  )
  return handle.jsonValue()
}

// The find widget's count text, once the frame after a change has drawn it.
async function findCount(page) {
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
  return page.locator('.flypad-find-count').textContent()
}

// Long documents that scroll: Markdown with code blocks (their editors load late) and wrapped code lines.
const longMarkdown = Array.from({ length: 80 }, (_, i) => `## Part ${i}\n\n${'word '.repeat(60)}\n\n\`\`\`js\nconst a = ${i}\nconst b = ${i}\n\`\`\`\n`).join('\n')
const longCode = Array.from({ length: 600 }, (_, i) => `line ${i} ${'word '.repeat(i % 7 === 0 ? 80 : 3)}`).join('\n')

/// Scrolls the shown tab (the page, or a code tab's own scroller) and returns where it settled.
async function scrollTab(page, y) {
  await page.evaluate((top) => {
    const code = document.querySelector('.flypad-tab:not([hidden]) > .cm-editor > .cm-scroller')
    if (code) code.scrollTop = top
    else window.scrollTo(0, top)
  }, y)
  return settledScroll(page)
}

/// The shown tab's scroll position and the text at the top of the page, once drawn and unchanged for 300 ms.
async function settledScroll(page) {
  const read = () =>
    page.evaluate(() => {
      const code = document.querySelector('.flypad-tab:not([hidden]) > .cm-editor > .cm-scroller')
      const lines = [...document.querySelectorAll('.flypad-tab:not([hidden]) :is(.cm-line, .ProseMirror > :is(h2, p))')]
      const top = lines.find((line) => line.getBoundingClientRect().bottom > 0)
      return { y: code ? code.scrollTop : window.scrollY, top: top?.textContent.slice(0, 12), at: top?.getBoundingClientRect().top }
    })
  let last = await read()
  for (let same = 0, i = 0; same < 3 && i < 50; i++) {
    await page.waitForTimeout(100)
    const next = await read()
    same = next.top != null && JSON.stringify(next) === JSON.stringify(last) ? same + 1 : 0
    last = next
  }
  return last
}

const sameScroll = (a, b) => a.top === b.top && Math.abs(a.at - b.at) <= 2

const toggleKey = (letter) => (process.platform === 'darwin' ? `Meta+Alt+${letter}` : `Alt+${letter}`)

const cases = [
  {
    name: 'activating the tab that is already shown (the panel reopens) keeps its scroll position, as a tab switch does',
    async run(page) {
      const at = {}
      for (const [id, options] of [['m', markdownTab(longMarkdown)], ['c', codeTab(longCode, 'a.txt', { wrap: true })]]) {
        await open(page, id, options)
        at[id] = await scrollTab(page, 3000)
        assert(at[id].y > 2500, `${id} did not scroll: ${at[id].y}`)
        assert(await page.evaluate((i) => window.flypad.activate(i), id), 'not live')
        await page.evaluate(() => window.flypad.focus())
        const after = await settledScroll(page)
        assert(sameScroll(at[id], after), `${id}: ${JSON.stringify([at[id], after])}`)
      }
      for (const id of ['m', 'c']) {
        await page.evaluate((i) => window.flypad.activate(i), id)
        const back = await settledScroll(page)
        assert(sameScroll(at[id], back), `switched back to ${id}: ${JSON.stringify([at[id], back])}`)
      }
      // Without wrap, a code tab keeps its horizontal position too.
      await open(page, 'n', codeTab(longCode, 'a.txt'))
      await scrollTab(page, 3000)
      const left = () => page.evaluate(() => document.querySelector('[data-tab-id="n"] .cm-scroller').scrollLeft)
      await page.evaluate(() => (document.querySelector('[data-tab-id="n"] .cm-scroller').scrollLeft = 200))
      at.n = await settledScroll(page)
      await page.evaluate(() => window.flypad.activate('c').then(() => window.flypad.activate('n')))
      const n = await settledScroll(page)
      assert(sameScroll(at.n, n) && (await left()) === 200, `switched back to n: ${JSON.stringify([at.n, n, await left()])}`)
    },
  },
  {
    name: 'an evicted tab, and every tab after the page is recreated, reopens at its scroll position; a closed tab does not',
    async run(page) {
      const m = markdownTab(longMarkdown)
      const c = codeTab(longCode, 'a.txt', { wrap: true })
      const at = {}
      await open(page, 'm', m)
      at.m = await scrollTab(page, 9000)
      await open(page, 'c', c)
      at.c = await scrollTab(page, 7000)
      const problems = []
      const check = async (id, options, when) => {
        await open(page, id, options)
        await page.evaluate(() => window.flypad.focus())
        const after = await settledScroll(page)
        // A new WYSIWYG editor loads its code blocks late: about a line of drift.
        const same = id === 'm' ? Math.abs(at.m.y - after.y) <= 40 : sameScroll(at.c, after)
        if (at[id].y < 5000 || !same) problems.push(`${id} ${when}: ${JSON.stringify([at[id], after])}`)
      }
      for (const id of ['x', 'y', 'z']) await open(page, id, markdownTab('short'))
      await check('m', m, 'evicted')
      await check('c', c, 'evicted')
      const saved = await page.evaluate(() => window.flypad.scrollPositions())
      await page.reload()
      await page.evaluate((positions) => window.flypad.restoreScroll(positions), saved)
      await check('c', c, 'recreated')
      await check('m', m, 'recreated')
      await page.evaluate(() => window.flypad.close('m'))
      await open(page, 'm', m)
      const closed = await settledScroll(page)
      if (closed.y !== 0) problems.push(`closed tab reopened at ${closed.y}`)
      assert(problems.length === 0, problems.join('\n  '))
    },
  },
  {
    name: 'the language list stays inside the page (right-aligned, short, above the chip near the bottom)',
    async run(page) {
      await page.setViewportSize({ width: 500, height: 340 })
      const text = [...Array.from({ length: 6 }, (_, i) => `Line ${i}\n`), '```', 'x', '```', ''].join('\n')
      await open(page, 't', markdownTab(text))
      await page.waitForSelector('.milkdown-code-block .language-button')
      const before = await page.evaluate(() => [document.documentElement.scrollWidth, document.documentElement.scrollHeight])
      await page.hover('.milkdown-code-block')
      await page.click('.milkdown-code-block .language-button')
      await page.waitForSelector('.language-list')
      await page.waitForTimeout(200)
      const after = await page.evaluate(() => [document.documentElement.scrollWidth, document.documentElement.scrollHeight])
      assert(JSON.stringify(before) === JSON.stringify(after), `page size ${JSON.stringify(before)} → ${JSON.stringify(after)}`)
      await page.keyboard.press('Escape')
    },
  },
  {
    name: 'headings lists the table of contents and scrollToHeading moves the caret (WYSIWYG and Source)',
    async run(page) {
      const text = ['# One', '', 'text', '', '```md', '# not a heading', '```', '', '## Two', '', '### Three ###', ''].join('\n')
      await open(page, 't', markdownTab(text))
      const expected = JSON.stringify([{ level: 1, text: 'One' }, { level: 2, text: 'Two' }, { level: 3, text: 'Three' }])
      let headings = await page.evaluate(() => window.flypad.headings('t'))
      assert(JSON.stringify(headings) === expected, `wysiwyg headings: ${JSON.stringify(headings)}`)
      assert(await page.evaluate(() => window.flypad.scrollToHeading('t', 2)), 'wysiwyg scroll')
      const caretIn = await page.evaluate(() => window.getSelection()?.anchorNode?.parentElement?.closest('h3') != null)
      assert(caretIn, 'wysiwyg caret not in the third heading')
      assert(!(await page.evaluate(() => window.flypad.scrollToHeading('t', 9))), 'out-of-range index must fail')
      await page.evaluate(() => window.flypad.setMode('t', 'source'))
      headings = await page.evaluate(() => window.flypad.headings('t'))
      assert(JSON.stringify(headings) === expected, `source headings: ${JSON.stringify(headings)}`)
      assert(await page.evaluate(() => window.flypad.scrollToHeading('t', 1)), 'source scroll')
      const line = await page.evaluate(() => {
        const node = window.getSelection()?.anchorNode
        const element = node instanceof Element ? node : node?.parentElement
        return element?.closest('.cm-line')?.textContent
      })
      assert(line === '## Two', `source caret line: ${line}`)
      await open(page, 'c', codeTab('# comment\n', 'a.py'))
      assert((await page.evaluate(() => window.flypad.headings('c'))).length === 0, 'code tabs have no headings')
    },
  },
  {
    name: 'revealMatch selects the exact range in a code tab and the k-th occurrence in WYSIWYG, without the focus',
    async run(page) {
      const editorFocused = () => page.evaluate(() => document.activeElement?.closest('.cm-editor, .ProseMirror') != null)
      const selected = () =>
        page.evaluate(async () => {
          // CodeMirror scrolls on its next measure (an animation frame).
          await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
          const selection = window.getSelection()
          const rect = selection?.rangeCount ? selection.getRangeAt(0).getBoundingClientRect() : null
          // The selection's middle, from the viewport's centre, in viewport heights.
          const offCentre = rect ? Math.abs((rect.top + rect.bottom) / 2 - window.innerHeight / 2) / window.innerHeight : 1
          return { text: selection?.toString(), node: selection?.anchorNode?.textContent, offCentre }
        })
      // Without the focus no editor draws its selection: the match is drawn as the find widget's current one.
      const revealed = (tabId) =>
        page.evaluate((id) => {
          const marks = [...document.querySelectorAll(`[data-tab-id="${id}"] .flypad-find-current`)]
          const background = marks[0] ? getComputedStyle(marks[0]).backgroundColor : null
          return { text: marks.map((mark) => mark.textContent).join('|'), visible: background != null && !/^(transparent|rgba\(0, 0, 0, 0\))$/.test(background) }
        }, tabId)
      await page.setViewportSize({ width: 800, height: 400 })
      const filler = (n) => Array.from({ length: n }, (_, i) => `filler ${i}`)
      await open(page, 'c', codeTab([...filler(200), 'beta gamma delta', ...filler(200), ''].join('\n'), 'a.txt'))
      assert(await page.evaluate(() => window.flypad.revealMatch('c', 201, 5, 10, false)), 'code reveal')
      assert(!(await editorFocused()), 'focus=false focused the code editor')
      let shown = await revealed('c')
      assert(shown.text === 'gamma' && shown.visible, `code reveal not drawn: ${JSON.stringify(shown)}`)
      await page.evaluate(() => window.flypad.focus())
      let got = await selected()
      assert(got.text === 'gamma' && got.offCentre < 0.2, `code selection: ${JSON.stringify(got)}`)
      // Out-of-range columns are clamped to the line.
      assert(await page.evaluate(() => window.flypad.revealMatch('c', 201, 11, 99, true)), 'clamped reveal')
      got = await selected()
      assert(got.text === 'delta', `clamped selection: ${JSON.stringify(got)}`)
      // Revealed while the editor has the focus, it is drawn too; the next selection change clears it.
      shown = await revealed('c')
      assert(shown.text === 'delta', `focused code reveal not drawn: ${JSON.stringify(shown)}`)
      await page.keyboard.press('ArrowRight')
      shown = await revealed('c')
      assert(shown.text === '', `code reveal not cleared: ${JSON.stringify(shown)}`)

      // The third "needle" of the Markdown is the second plain one after "and " in the rendered text.
      const paragraphs = filler(80).join('\n\n')
      await open(page, 'm', markdownTab(`a needle\n\n${paragraphs}\n\nthe **needle** and needle\n\n${paragraphs}\n`))
      assert(await page.evaluate(() => window.flypad.revealMatch('m', 163, 19, 25, false)), 'wysiwyg reveal')
      assert(!(await editorFocused()), 'focus=false focused the WYSIWYG editor')
      shown = await revealed('m')
      assert(shown.text === 'needle' && shown.visible, `wysiwyg reveal not drawn: ${JSON.stringify(shown)}`)
      await page.evaluate(() => window.flypad.focus())
      got = await selected()
      assert(got.text === 'needle' && got.node === ' and needle' && got.offCentre < 0.2, `wysiwyg selection: ${JSON.stringify(got)}`)
      // A match over markup is not in the rendered text: false, and the selection stays.
      assert(!(await page.evaluate(() => window.flypad.revealMatch('m', 163, 4, 14, true))), 'a match over ** must fail')
      got = await selected()
      assert(got.text === 'needle' && got.node === ' and needle', `selection changed: ${JSON.stringify(got)}`)
      assert(!(await page.evaluate(() => document.querySelector('[data-tab-id="m"] .cm-editor'))), 'switched to Source')
    },
  },
  {
    name: 'loads editor.html and mounts Crepe',
    async run(page) {
      await open(page, 't', markdownTab(''))
      // Milliseconds since navigation start: includes loading, parsing and evaluating editor.js.
      metrics.readyMs = await page.evaluate(() => performance.now())
      await page.waitForSelector('.milkdown', { timeout: 10000 })
      const ready = await outbox(page, 'ready')
      assert(ready.length === 1 && ready[0].tabId === 't', `ready: ${JSON.stringify(ready)}`)
    },
  },
  {
    name: 'typing ``` then Enter creates a code block',
    async run(page) {
      await open(page, 't', markdownTab(''))
      await page.click('.ProseMirror')
      await page.keyboard.type('```')
      await page.keyboard.press('Enter')
      await page.waitForSelector('.milkdown-code-block .cm-editor', { timeout: 5000 })
    },
  },
  {
    name: 'wrap button toggles cm-lineWrapping on its own block only',
    async run(page) {
      await open(page, 't', markdownTab(twoBlocks))
      await page.waitForSelector('.milkdown-code-block >> nth=1 >> .flypad-wrap-button', { timeout: 5000 })
      let states = await blockStates(page)
      assert(states.length === 2 && states.every((s) => s.buttons === 1 && !s.wrapping), `initial: ${JSON.stringify(states)}`)
      await page.locator('.milkdown-code-block').nth(0).locator('.flypad-wrap-button').click()
      states = await blockStates(page)
      assert(states[0].wrapping && !states[1].wrapping, `after wrap on: ${JSON.stringify(states)}`)
      await page.locator('.milkdown-code-block').nth(0).locator('.flypad-wrap-button').click()
      states = await blockStates(page)
      assert(!states[0].wrapping && !states[1].wrapping, `after wrap off: ${JSON.stringify(states)}`)
    },
  },
  {
    name: 'wrap state survives the teardown of an off-screen block',
    async run(page) {
      await page.setViewportSize({ width: 800, height: 600 })
      const filler = Array.from({ length: 80 }, (_, i) => `Paragraph ${i}`).join('\n\n')
      await open(page, 't', markdownTab(`${twoBlocks}\n${filler}\n`))
      await page.waitForSelector('.milkdown-code-block >> nth=1 >> .flypad-wrap-button', { timeout: 5000 })
      await page.locator('.milkdown-code-block').nth(1).locator('.flypad-wrap-button').click()
      // A focused or selected block is never torn down: put the caret in the last paragraph.
      await page.locator('.ProseMirror > p').last().click()
      await page.evaluate(() => window.scrollTo(0, document.body.scrollHeight))
      await page.waitForTimeout(6000)
      let states = await blockStates(page)
      assert(states.every((s) => s.tornDown && s.buttons === 0), `not torn down: ${JSON.stringify(states)}`)
      await page.evaluate(() => window.scrollTo(0, 0))
      await page.waitForSelector('.milkdown-code-block >> nth=1 >> .flypad-wrap-button', { timeout: 5000 })
      await page.waitForFunction(() => document.querySelectorAll('.milkdown-code-block .cm-lineWrapping').length > 0)
      states = await blockStates(page)
      assert(
        !states[0].wrapping && states[1].wrapping && states[1].attr === 'on' && states.every((s) => s.buttons === 1),
        `after scrolling back: ${JSON.stringify(states)}`,
      )
    },
  },
  {
    name: 'a "* a" list keeps "*" after one typed character',
    async run(page) {
      await open(page, 't', markdownTab('* a\n'))
      await page.locator('.ProseMirror li p').first().click()
      await page.keyboard.press('End')
      await page.keyboard.type('b')
      const pending = await flush(page, 't')
      assert(pending.length === 1 && pending[0].text === '* ab\n' && pending[0].rev === 1, `flush: ${JSON.stringify(pending)}`)
      // Enter at the end of the list, then typing, adds a normal item.
      await page.keyboard.press('Enter')
      await page.keyboard.type('c')
      let text = (await flush(page, 't'))[0]?.text
      assert(text === '* ab\n* c\n', `new item: ${JSON.stringify(text)}`)
      // Leaving the list with empty paragraphs never writes the "<br />" placeholder into the file.
      for (let i = 0; i < 3; i++) await page.keyboard.press('Enter')
      await page.keyboard.type('d')
      text = (await flush(page, 't'))[0]?.text
      assert(text === '* ab\n* c\n\n\n\nd\n', `empty paragraph: ${JSON.stringify(text)}`)
    },
  },
  {
    name: 'a .swift code tab gets highlight token classes',
    async run(page) {
      await open(page, 't', codeTab('let answer = 42 // comment\n', 'Sources/Main.swift'))
      // The Swift mode loads asynchronously, then the keyword gets a highlight class.
      await page.waitForFunction(
        () => [...document.querySelectorAll('.cm-line span')].some((span) => span.textContent === 'let' && span.className !== ''),
        null,
        { timeout: 5000 },
      )
    },
  },
  {
    name: 'a remote replace of a CRLF file keeps \\r\\n and is no edit',
    async run(page) {
      await open(page, 't', codeTab('one\r\ntwo\r\nthree\r\n', 'notes.txt', { debug: true }))
      await page.evaluate(() => window.flypad.replace('t', 'one\r\nTWO\r\nthree\r\nfour\r\n', 1))
      let pending = await flush(page)
      assert(pending.length === 0, `remote replace counted as an edit: ${JSON.stringify(pending)}`)
      // A user edit at the cursor (still at the start) returns the whole text with its line breaks.
      await page.evaluate(() => window.flypad.debugInsert('t', 'X'))
      pending = await flush(page)
      assert(
        pending.length === 1 && pending[0].text === 'Xone\r\nTWO\r\nthree\r\nfour\r\n' && pending[0].rev === 2,
        `after an edit: ${JSON.stringify(pending)}`,
      )
    },
  },
  {
    name: 'open then flush() returns []',
    async run(page) {
      await open(page, 'md', markdownTab('# Title\n\n* a\n__b__\n\n| a | b |\n|---|---|\n| 1 | 2 |\n'))
      await open(page, 'code', codeTab('fn main() {}\r\n', 'main.rs'))
      const pending = await flush(page)
      assert(pending.length === 0, `flush: ${JSON.stringify(pending)}`)
      const debug = await page.evaluate(() => typeof window.flypad.debugInsert)
      assert(debug === 'undefined', 'debugInsert exists without an open with debug: true')
    },
  },
  {
    name: 'a click into a doc ending in a list or a blockquote is no edit',
    async run(page) {
      // Milkdown appends a trailing paragraph on the first transaction, here the click's selection change.
      // (A doc ending in a list already gets it while the editor mounts; a blockquote does not.)
      for (const [id, text, target] of [['t1', '* a\n', 'li p'], ['t2', '> q\n', 'blockquote p']]) {
        await open(page, id, markdownTab(text))
        await page.locator(`.flypad-tab[data-tab-id="${id}"] .ProseMirror ${target}`).first().click()
        await page.waitForTimeout(500)
        const changed = await outbox(page, 'changed')
        assert(changed.length === 0, `${id} changed: ${JSON.stringify(changed)}`)
      }
      const pending = await flush(page)
      assert(pending.length === 0, `flush: ${JSON.stringify(pending)}`)
    },
  },
  {
    name: 'typing --- makes a rule and puts the cursor in a new paragraph after it',
    async run(page) {
      await open(page, 'hr', markdownTab('above\n'))
      await page.locator('.flypad-tab[data-tab-id="hr"] .ProseMirror p').first().click()
      await page.keyboard.press('End')
      await page.keyboard.press('Enter')
      await page.keyboard.type('---')
      await page.keyboard.type('below')
      const html = await page.locator('.flypad-tab[data-tab-id="hr"] .ProseMirror').innerHTML()
      assert(/<hr[^>]*>(<[^>]+>)*?<p[^>]*>below<\/p>/.test(html), `editor: ${html}`)
      const pending = await flush(page, 'hr')
      assert(pending.length === 1 && /above\n+(---|\*\*\*)\n+below/.test(pending[0].text), `flush: ${JSON.stringify(pending)}`)
    },
  },
  {
    name: 'debugInsert posts one changed with rev 1 after 500 ms',
    async run(page) {
      await open(page, 't', markdownTab('', { debug: true }))
      await page.evaluate(() => window.flypad.debugInsert('t', 'hello'))
      await page.waitForTimeout(500)
      const changed = await outbox(page, 'changed')
      assert(
        changed.length === 1 && changed[0].tabId === 't' && changed[0].rev === 1 && changed[0].text.includes('hello'),
        `changed: ${JSON.stringify(changed)}`,
      )
      assert((await flush(page)).length === 0, 'the posted edit is still pending')
    },
  },
  {
    name: 'WYSIWYG → Source → WYSIWYG with no typing keeps the original bytes',
    async run(page) {
      const original = '* a\n__b__\n'
      await open(page, 't', markdownTab(original))
      await page.evaluate(() => window.flypad.setMode('t', 'source'))
      const source = await page.evaluate(() => [...document.querySelectorAll('.flypad-tab .cm-line')].map((l) => l.textContent).join('\n'))
      assert(source === original, `Source shows ${JSON.stringify(source)}`)
      await page.evaluate(() => window.flypad.setMode('t', 'wysiwyg'))
      await page.waitForSelector('.flypad-tab .milkdown')
      const pending = await flush(page)
      assert(pending.length === 0, `flush: ${JSON.stringify(pending)}`)
      await page.waitForTimeout(500)
      const changed = await outbox(page, 'changed')
      assert(changed.length === 0, `changed: ${JSON.stringify(changed)}`)
    },
  },
  {
    name: 'Esc with the language picker open posts no escape',
    async run(page) {
      await open(page, 't', markdownTab('```js\nlet x = 1\n```\n\nText\n'))
      await page.locator('.milkdown-code-block .language-button').click()
      await page.waitForFunction(() => document.activeElement?.classList.contains('search-input'), null, { timeout: 5000 })
      await page.keyboard.press('Escape')
      assert((await outbox(page, 'escape')).length === 0, 'Esc in the picker posted escape')
      const expanded = await page.locator('.milkdown-code-block .language-button').getAttribute('data-expanded')
      assert(expanded === 'false', `picker still open: ${expanded}`)
      // Control: Esc in the text posts escape.
      await page.locator('.ProseMirror > p').last().click()
      await page.keyboard.press('Escape')
      const escape = await outbox(page, 'escape')
      assert(escape.length === 1, `escape: ${JSON.stringify(escape)}`)
    },
  },
  {
    name: 'open 5 tabs → 3 editor containers; the evicted edit arrives as changed first',
    async run(page) {
      await open(page, 't1', markdownTab('one\n', { debug: true }))
      // Code tabs open within the debounce window, so only the eviction can post t1's edit.
      const elapsed = await page.evaluate(async () => {
        const start = performance.now()
        await window.flypad.debugInsert('t1', 'x')
        for (const id of ['t2', 't3', 't4']) {
          await window.flypad.open(id, { text: `${id}\n`, kind: 'code', filename: `${id}.txt`, mode: 'wysiwyg', wrap: false, rev: 0 })
        }
        return performance.now() - start
      })
      assert(elapsed < 400, `opening took ${Math.round(elapsed)} ms, past the debounce`)
      await open(page, 't5', codeTab('t5\n', 't5.txt'))
      const containers = await page.evaluate(() => [...document.querySelectorAll('.flypad-tab')].map((c) => c.dataset.tabId))
      assert(containers.length === 3 && containers.join() === 't3,t4,t5', `containers: ${JSON.stringify(containers)}`)
      const messages = await outbox(page)
      const changedAt = messages.findIndex((m) => m.type === 'changed' && m.tabId === 't1')
      const readyAt = messages.findIndex((m) => m.type === 'ready' && m.tabId === 't4')
      assert(changedAt !== -1 && changedAt < readyAt, `messages: ${JSON.stringify(messages)}`)
      assert(messages[changedAt].text.includes('x') && messages[changedAt].rev === 1, `changed: ${JSON.stringify(messages[changedAt])}`)
      await page.waitForTimeout(500)
      const changed = await outbox(page, 'changed')
      assert(changed.length === 1, `changed after 500 ms: ${JSON.stringify(changed)}`)
      assert((await page.evaluate(() => window.flypad.activate('t1'))) === false, 'activate of an evicted tab returned true')
    },
  },
  {
    name: '200 open/close cycles return to the 3-tab level',
    setup: countPageListeners,
    async run(page) {
      const tabA = markdownTab('# A\n\nSome *text*.\n')
      await open(page, 'a', tabA)
      await open(page, 'b', codeTab('let b = 2\n', 'b.swift'))
      await open(page, 'c', markdownTab('# C\n\n* one\n* two\n'))
      const level = () =>
        page.evaluate(() => ({
          tabs: document.querySelectorAll('.flypad-tab').length,
          crepe: document.querySelectorAll('.milkdown').length,
          code: document.querySelectorAll('.cm-editor').length,
          nodes: document.querySelectorAll('*').length,
          listeners: window.__flypadListeners(),
        }))
      await page.waitForTimeout(300)
      const before = await level()
      await page.evaluate(async () => {
        for (let i = 0; i < 200; i++) {
          const options =
            i % 2 === 0
              ? { text: `# X${i}\n\n\`\`\`js\nlet x = ${i}\n\`\`\`\n`, kind: 'markdown', filename: '', mode: 'wysiwyg', wrap: false, rev: 0 }
              : { text: `let x = ${i}\n`, kind: 'code', filename: 'x.swift', mode: 'wysiwyg', wrap: false, rev: 0 }
          await window.flypad.open(`x${i}`, options)
          await window.flypad.close(`x${i}`)
        }
      })
      // The first cycle evicted "a": bring it back and show "c" as before.
      await open(page, 'a', tabA)
      await page.evaluate(() => window.flypad.activate('c'))
      await page.waitForTimeout(300)
      const after = await level()
      assert(JSON.stringify(before) === JSON.stringify(after), `before ${JSON.stringify(before)}, after ${JSON.stringify(after)}`)
      metrics.cycleLevel = after
    },
  },
  {
    name: 'bridge shim round trip',
    engines: ['chromium'],
    async beforeLoad(page) {
      await page.addInitScript(fakeWebView)
      await page.addInitScript({ path: shimPath })
    },
    async run(page) {
      const installed = await page.evaluate(
        () => window.__flypadShim === true && typeof window.webkit?.messageHandlers?.flypad?.postMessage === 'function',
      )
      assert(installed, 'the shim did not install over the fake chrome.webview')
      const options = { text: '# Hi', kind: 'markdown', filename: 'Untitled.md', mode: 'wysiwyg', wrap: true, rev: 1 }
      await hostCall(page, 1, 'open', ['t', options])
      const opened = await hostReply(page, 1)
      assert(opened.ok === true, `open reply: ${JSON.stringify(opened)}`)
      await hostCall(page, 2, 'flush', [])
      const flushed = await hostReply(page, 2)
      assert(flushed.ok === true && Array.isArray(flushed.value), `flush reply: ${JSON.stringify(flushed)}`)
      const sent = await page.evaluate(() => window.__webviewSent)
      assert(sent.some((m) => m.type === 'ready' && m.tabId === 't'), `no ready through the shim: ${JSON.stringify(sent)}`)
      assert(((await outbox(page)) ?? []).length === 0, 'messages went to __flypadOutbox, not the shim')
      // Host shortcuts typed in the editor reach the host as {type: 'key'}; a plain letter is not forwarded.
      await page.click('.ProseMirror')
      await page.keyboard.press('Control+Tab')
      await page.keyboard.press('Alt+KeyZ')
      await page.keyboard.press('Control+KeyS')
      await page.keyboard.press('KeyQ')
      const keys = await page.evaluate(() => window.__webviewSent.filter((m) => m.type === 'key'))
      const expected = [
        { type: 'key', key: 'tab', ctrl: true, shift: false, alt: false },
        { type: 'key', key: 'z', ctrl: false, shift: false, alt: true },
        { type: 'key', key: 's', ctrl: true, shift: false, alt: false },
      ]
      assert(JSON.stringify(keys) === JSON.stringify(expected), `key messages: ${JSON.stringify(keys)}`)
      // AZERTY's Ctrl+Z (undo) sits on the physical W key: letters match by character, so it is not Ctrl+W.
      const azertyUndo = await page.evaluate(() => {
        const before = window.__webviewSent.length
        window.dispatchEvent(new KeyboardEvent('keydown', { code: 'KeyW', key: 'z', ctrlKey: true, cancelable: true }))
        return window.__webviewSent.slice(before).filter((m) => m.type === 'key')
      })
      assert(azertyUndo.length === 0, `AZERTY Ctrl+Z was forwarded: ${JSON.stringify(azertyUndo)}`)
      // BÉPO types é on the physical W key: a Latin letter is that letter, so Ctrl+é is not Ctrl+W.
      const bepo = await page.evaluate(() => {
        const before = window.__webviewSent.length
        window.dispatchEvent(new KeyboardEvent('keydown', { code: 'KeyW', key: 'é', ctrlKey: true, cancelable: true }))
        return window.__webviewSent.slice(before).filter((m) => m.type === 'key')
      })
      assert(bepo.length === 0, `BÉPO Ctrl+é was forwarded as a shortcut: ${JSON.stringify(bepo)}`)
    },
  },
  {
    name: 'Ctrl-click on a link in the text posts openLink through the shim; a plain click does not',
    engines: ['chromium'],
    async beforeLoad(page) {
      await page.addInitScript(fakeWebView)
      await page.addInitScript({ path: shimPath })
    },
    async run(page) {
      await open(page, 't', markdownTab('[x](https://example.com)\n'))
      const link = page.locator('.ProseMirror a[href]')
      await link.waitFor({ timeout: 5000 })
      const openLinks = () => page.evaluate(() => window.__webviewSent.filter((m) => m.type === 'openLink'))
      await link.click()
      assert((await openLinks()).length === 0, `a plain click posted openLink: ${JSON.stringify(await openLinks())}`)
      // A dispatched click: Chromium on a macOS host turns a real Ctrl-click into a context menu with no click,
      // while WebView2 on Windows fires the click.
      await link.dispatchEvent('click', { ctrlKey: true, button: 0 })
      const sent = await openLinks()
      assert(sent.length === 1 && sent[0].url === 'https://example.com', `openLink: ${JSON.stringify(sent)}`)
    },
  },
  {
    name: 'Ctrl-click on a link in the text does not post openLink without the Windows shim (macOS context menu)',
    engines: ['webkit'],
    async run(page) {
      await open(page, 't', markdownTab('[x](https://example.com)\n'))
      const link = page.locator('.ProseMirror a[href]')
      await link.waitFor({ timeout: 5000 })
      // WebKit fires contextmenu and then a click with ctrlKey for this press.
      await link.click({ modifiers: ['Control'] })
      assert((await outbox(page, 'openLink')).length === 0, `Ctrl-click posted openLink: ${JSON.stringify(await outbox(page, 'openLink'))}`)
      await link.click({ modifiers: ['Meta'] })
      const sent = await outbox(page, 'openLink')
      assert(sent.length === 1 && sent[0].url === 'https://example.com', `Cmd-click openLink: ${JSON.stringify(sent)}`)
    },
  },
  {
    name: 'find in WYSIWYG counts prose and code block matches; Replace All is sent as an edit',
    async run(page) {
      await open(page, 't', markdownTab('Foo here\n\n```js\nlet foo = 1\n```\n\nfoo end\n'))
      // From inside a code block: the page's widget opens, not CodeMirror's own search panel.
      await page.locator('.milkdown-code-block .cm-content').click()
      await page.keyboard.press('ControlOrMeta+f')
      await page.locator('.flypad-find .flypad-find-input').first().waitFor({ state: 'visible', timeout: 5000 })
      assert((await page.locator('.cm-panel.cm-search').count()) === 0, 'CodeMirror opened its own search panel')
      await page.keyboard.type('foo')
      assert((await findCount(page)).endsWith('of 3'), `count: ${await findCount(page)}`)
      const inBlock = await page.locator('.milkdown-code-block .flypad-find-match').count()
      assert(inBlock === 1, `code block highlights: ${inBlock}`)
      await page.keyboard.press(toggleKey('c'))
      assert((await findCount(page)).endsWith('of 2'), `Match Case count: ${await findCount(page)}`)
      await page.keyboard.press(toggleKey('c'))
      await page.locator('.flypad-find-expand').click()
      await page.locator('.flypad-find-replace-row .flypad-find-input').fill('bar')
      await page.locator('.flypad-find [data-action="replaceAll"]').click()
      const pending = await flush(page, 't')
      assert(pending.length === 1 && pending[0].rev === 1, `flush: ${JSON.stringify(pending)}`)
      const text = pending[0].text
      assert(!/foo/i.test(text) && text.includes('let bar = 1') && text.includes('bar end'), `text: ${JSON.stringify(text)}`)
    },
  },
  {
    name: 'find in WYSIWYG: F3 from the text keeps moving past a match in a code block',
    async run(page) {
      await open(page, 't', markdownTab('foo one\n\n```\nfoo two\n```\n\nfoo three\n\nfoo four\n'))
      await page.locator('.ProseMirror > p').first().click()
      await page.keyboard.press('ControlOrMeta+f')
      await page.keyboard.type('foo')
      await page.keyboard.press('Escape')
      // The text has the focus again; reopen without focus in the field, then step with F3 from the text.
      await page.keyboard.press('ControlOrMeta+f')
      await page.locator('.milkdown-code-block .cm-content').click()
      const seen = []
      for (let i = 0; i < 4; i++) {
        await page.keyboard.press('F3')
        seen.push(await findCount(page))
      }
      assert(new Set(seen).size === 4, `F3 counts: ${JSON.stringify(seen)}`)
    },
  },
  {
    name: 'find in a code tab: Whole Word and Match Case narrow the count; Replace is sent as an edit',
    async run(page) {
      await open(page, 't', codeTab('Foo foo food\n', 'a.txt'))
      await page.locator('.cm-content').click()
      await page.keyboard.press('ControlOrMeta+f')
      await page.keyboard.type('foo')
      assert((await findCount(page)) === '1 of 3', `count: ${await findCount(page)}`)
      await page.keyboard.press(toggleKey('w'))
      assert((await findCount(page)).endsWith('of 2'), `Whole Word count: ${await findCount(page)}`)
      // Without Regular Expression the text is literal: \t is a backslash and a t, not a tab.
      await page.locator('.flypad-find .flypad-find-input').first().fill('\\t')
      assert((await findCount(page)) === 'No results', `literal count: ${await findCount(page)}`)
      await page.locator('.flypad-find .flypad-find-input').first().fill('foo')
      await page.keyboard.press(toggleKey('c'))
      assert((await findCount(page)) === '1 of 1', `Match Case count: ${await findCount(page)}`)
      await page.locator('.flypad-find-expand').click()
      await page.locator('.flypad-find-replace-row .flypad-find-input').fill('X')
      await page.keyboard.press('Enter')
      const pending = await flush(page, 't')
      assert(pending.length === 1 && pending[0].text === 'Foo X food\n' && pending[0].rev === 1, `flush: ${JSON.stringify(pending)}`)
    },
  },
  {
    name: 'find in a code tab still replaces after the host replaces the text with other line breaks',
    async run(page) {
      await open(page, 't', codeTab('foo a\nfoo b\n', 'a.txt'))
      await page.locator('.cm-content').click()
      await page.keyboard.press('ControlOrMeta+f')
      await page.keyboard.type('foo')
      await page.locator('.flypad-find-expand').click()
      await page.locator('.flypad-find-replace-row .flypad-find-input').fill('X')
      await page.evaluate(() => window.flypad.replace('t', 'foo a\r\nfoo b\r\n', 5))
      await page.locator('.flypad-find-replace-row .flypad-find-input').press('Enter')
      await page.locator('.flypad-find-replace-row .flypad-find-input').press('Enter')
      assert((await page.locator('.cm-panel.cm-search').count()) === 0, 'CodeMirror opened its own search panel')
      const pending = await flush(page, 't')
      assert(pending.length === 1 && pending[0].text.includes('X') && pending[0].text.includes('\r\n'), `flush: ${JSON.stringify(pending)}`)
    },
  },
  {
    name: 'Esc closes the find widget and its highlights (code blocks too) without posting escape; the next Esc posts it',
    async run(page) {
      await open(page, 't', markdownTab('Text\n\n```\nText\n```\n'))
      await page.locator('.ProseMirror > p').first().click()
      await page.keyboard.press('ControlOrMeta+f')
      await page.keyboard.type('text')
      assert((await findCount(page)).endsWith('of 2'), `count: ${await findCount(page)}`)
      assert((await page.locator('.milkdown-code-block .flypad-find-match').count()) === 1, 'no code block highlight')
      await page.keyboard.press('Escape')
      assert(await page.locator('.flypad-find').isHidden(), 'the widget is still open')
      await findCount(page)
      const left = await page.locator('.flypad-find-match, .ProseMirror-search-match').count()
      assert(left === 0, `highlights left after close: ${left}`)
      assert((await outbox(page, 'escape')).length === 0, 'Esc in the widget posted escape')
      const found = (await outbox(page, 'find')).map((m) => m.open)
      assert(JSON.stringify(found) === '[true,false]', `find messages: ${JSON.stringify(found)}`)
      // The focus went back to the current match, in the code block, where CodeMirror's Esc only collapses it.
      await page.locator('.ProseMirror > p').first().click()
      await page.keyboard.press('Escape')
      assert((await outbox(page, 'escape')).length === 1, 'the second Esc posted no escape')
    },
  },
]

// Chromium runs as the full Chrome for Testing build (channel 'chromium'): the default headless shell's GPU process
// cannot load its ICU data on this macOS and the browser quits ("GPU process isn't usable").
const engines = [
  ['webkit', webkit, {}],
  ['chromium', chromium, { channel: 'chromium' }],
]

let failed = 0
for (const [engineName, engine, launchOptions] of engines) {
  metrics = {}
  const engineCases = cases.filter((c) => !c.engines || c.engines.includes(engineName))
  let engineFailed = 0
  const browser = await engine.launch(launchOptions)
  try {
    for (const testCase of engineCases) {
      const page = await browser.newPage()
      const errors = []
      page.on('pageerror', (error) => errors.push(`pageerror: ${error.message}`))
      page.on('console', (message) => {
        if (message.type() === 'error') errors.push(`console: ${message.text()}`)
      })
      try {
        if (testCase.setup) await page.addInitScript(testCase.setup)
        if (testCase.beforeLoad) await testCase.beforeLoad(page)
        await page.goto(pageURL)
        await testCase.run(page)
        assert(errors.length === 0, 'page reported errors')
        console.log(`ok   [${engineName}] ${testCase.name}`)
      } catch (error) {
        engineFailed++
        console.log(`FAIL [${engineName}] ${testCase.name}\n  ${error.message}`)
        for (const line of errors) console.log(`  ${line}`)
      } finally {
        await page.close()
      }
    }
  } finally {
    await browser.close()
  }
  failed += engineFailed
  console.log(`${engineName}: ${engineCases.length - engineFailed}/${engineCases.length} passed`)
  console.log(`${engineName} cold ready: ${metrics.readyMs == null ? 'n/a' : Math.round(metrics.readyMs)} ms (performance.now() at the first editor ready, from navigation start)`)
  if (metrics.cycleLevel) console.log(`${engineName} 3-tab level after 200 cycles: ${JSON.stringify(metrics.cycleLevel)}`)
}
console.log(`editor.js: ${statSync(join(webDir, 'editor.js')).size} bytes`)
process.exit(failed > 0 ? 1 : 0)
