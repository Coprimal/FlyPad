import '@milkdown/crepe/theme/common/prosemirror.css'
import '@milkdown/crepe/theme/common/reset.css'
import '@milkdown/crepe/theme/common/block-edit.css'
import '@milkdown/crepe/theme/common/code-mirror.css'
import '@milkdown/crepe/theme/common/cursor.css'
import '@milkdown/crepe/theme/common/link-tooltip.css'
import '@milkdown/crepe/theme/common/list-item.css'
import '@milkdown/crepe/theme/common/placeholder.css'
import '@milkdown/crepe/theme/common/table.css'
// FlyPad's variables (light and dark, after the class on html), fonts and layout; replaces a Crepe theme.
import './style.css'
import { EditorView } from '@codemirror/view'
import { setCodeMirrorTheme } from '@milkdown/crepe/feature/code-mirror'
import { editorViewCtx } from '@milkdown/kit/core'
import { TextSelection } from '@milkdown/kit/prose/state'
import { setMarkdown } from '@milkdown/kit/utils'
import { SearchQuery as ProseQuery } from 'prosemirror-search'
import { codeTheme, createCodeEditor, detectLineBreak, setReveal, type CodeEditor } from './code'
import { codeAdapter, type FindAdapter, installFind, proseAdapter, proseMatches, proseRectOf } from './find'
import { createMarkdownEditor, FLYPAD_ORIGIN, type MarkdownEditor, revealKey } from './markdown'

// The bridge between the native host (Swift) and the editors: `window.flypad`.
//
// Swift owns the tab list and the text; this page keeps at most MAX_LIVE editors (the active tab and
// the most recent ones), each in its own container under #editor, hidden unless active. Every call
// that changes editors runs in order on one promise queue, so Swift may await them
// (callAsyncJavaScript) or not.
//
// Messages to Swift (`window.webkit.messageHandlers.flypad`, else `window.__flypadOutbox`):
//   {type: 'ready', tabId, ms}          an editor finished opening (ms: open call → editor ready)
//   {type: 'changed', tabId, text, rev} the text after a user edit (debounced), or before eviction
//   {type: 'escape'}                    Esc that no editor menu, picker or tooltip used
//   {type: 'openLink', url}             the raw href of a clicked link; the page never navigates
//   {type: 'copy', text}                a code block's copy button was clicked
//   {type: 'find', open}                the find widget opened or closed (src/find.ts)
//
// Revisions: `open` and `replace` set the tab's rev to the value Swift passes. The first user edit
// after an open, a replace or a sent text increments it once; further edits before the text is sent
// (debounce, flush or eviction) keep it. So every sent text has a new rev, one above the last one
// Swift saw or set. Swift keeps the last rev it saw or set per tab, accepts a `changed` only when its
// rev is greater, and passes that rev + 1 to `replace`: a `changed` already in flight then carries a
// rev equal to the replace's and is dropped. `replace` also drops the tab's unsent edit.

const MAX_LIVE = 3
const DEBOUNCE_MS = 400

type Kind = 'markdown' | 'code'
type Mode = 'wysiwyg' | 'source'

interface OpenOptions {
  text: string
  kind: Kind
  filename: string
  mode: Mode
  wrap: boolean
  rev: number
  debug?: boolean
}

type Editor = { type: 'crepe'; markdown: MarkdownEditor } | { type: 'code'; code: CodeEditor }

interface Tab {
  id: string
  kind: Kind
  filename: string
  mode: Mode
  wrap: boolean
  rev: number
  /// The exact text the WYSIWYG editor was loaded with, until the first user edit (Markdown tabs).
  original: string | null
  /// An edit not sent to Swift yet. The debounce timer exists only while this is true.
  dirty: boolean
  timer: ReturnType<typeof setTimeout> | null
  container: HTMLElement
  editor: Editor | null
  /// Where the tab was when it was last hidden (`scrollOf`).
  scroll: number
}

interface Message {
  type: 'ready' | 'changed' | 'escape' | 'openLink' | 'copy' | 'find'
  [key: string]: unknown
}

declare global {
  interface Window {
    flypad: FlyPadBridge
    __flypadOutbox?: Message[]
    /** Set by the Windows bridge shim: Ctrl-click opens links, as Cmd-click does on macOS. */
    __flypadCtrlOpensLinks?: boolean
    webkit?: { messageHandlers?: { flypad?: { postMessage(message: Message): void } } }
  }
}

function post(message: Message) {
  const handler = window.webkit?.messageHandlers?.flypad
  if (handler) handler.postMessage(message)
  else (window.__flypadOutbox ??= []).push(message)
}

const root = document.getElementById('editor')!
/// Live tabs, least recently used first (re-inserting a tab moves it to the end). The active tab is last.
const tabs = new Map<string, Tab>()
let activeId: string | null = null
/// Scroll positions of tabs whose editor is gone (evicted, or released with the page: `restoreScroll`), for their next `open`.
const savedScroll = new Map<string, number>()
/// The page's theme (`setTheme`); new editors read it, live ones are switched by `setTheme`.
let dark = document.documentElement.classList.contains('dark')

/// The find widget's adapter per editor (one per editor, so switching back to a tab finds the same one).
const findAdapters = new WeakMap<Editor, FindAdapter>()
const find = installFind({
  adapter() {
    const tab = activeId == null ? undefined : tabs.get(activeId)
    const editor = tab?.editor
    if (!tab || !editor) return null
    let adapter = findAdapters.get(editor)
    if (!adapter) {
      adapter =
        editor.type === 'code'
          ? codeAdapter(editor.code.view)
          : proseAdapter(editor.markdown.crepe.editor.ctx.get(editorViewCtx), tab.container, editor.markdown.gate)
      findAdapters.set(editor, adapter)
    }
    return adapter
  },
  container: () => (activeId == null ? null : (tabs.get(activeId)?.container ?? null)),
  post(message) {
    // The widget's current match takes over from a revealed one.
    if (message.open) clearReveal(activeId == null ? undefined : tabs.get(activeId))
    post(message)
  },
})

let queue: Promise<unknown> = Promise.resolve()
function serial<T>(task: () => T | Promise<T>): Promise<T> {
  const result = queue.then(task)
  queue = result.catch((error: unknown) => console.error('FlyPad bridge call failed', error))
  return result
}

function currentText(tab: Tab): string {
  const editor = tab.editor
  if (!editor) return tab.original ?? ''
  if (editor.type === 'crepe') return tab.original ?? editor.markdown.crepe.getMarkdown()
  return editor.code.getText()
}

function clearTimer(tab: Tab) {
  if (tab.timer != null) clearTimeout(tab.timer)
  tab.timer = null
}

/// Takes the tab's unsent edit, if any: its text and rev, after which the tab is clean.
function takePending(tab: Tab): { tabId: string; text: string; rev: number } | null {
  // No editor (mid mode switch): its text is unknown, so the edit stays pending.
  if (!tab.dirty || !tab.editor) return null
  clearTimer(tab)
  tab.dirty = false
  return { tabId: tab.id, text: currentText(tab), rev: tab.rev }
}

function sendPending(tab: Tab) {
  const pending = takePending(tab)
  if (pending) post({ type: 'changed', ...pending })
}

// Runs inside the editor's update (Crepe: before its state is applied): no reads, no dispatch.
function onUserEdit(tabId: string) {
  const tab = tabs.get(tabId)
  if (!tab) return
  if (!tab.dirty) tab.rev++
  tab.dirty = true
  tab.original = null
  clearTimer(tab)
  tab.timer = setTimeout(() => {
    tab.timer = null
    if (tabs.get(tabId) === tab) sendPending(tab)
  }, DEBOUNCE_MS)
}

async function createEditor(tab: Tab, text: string): Promise<Editor> {
  if (tab.kind === 'markdown' && tab.mode === 'wysiwyg') {
    const markdown = await createMarkdownEditor(tab.container, text, dark, () => onUserEdit(tab.id))
    return { type: 'crepe', markdown }
  }
  const code = createCodeEditor(tab.container, {
    text,
    filename: tab.filename,
    mode: tab.kind === 'markdown' ? 'source' : 'code',
    wrap: tab.wrap,
    dark,
    onUserEdit: () => onUserEdit(tab.id),
  })
  return { type: 'code', code }
}

async function destroyEditor(editor: Editor | null) {
  if (editor?.type === 'crepe') await editor.markdown.destroy()
  else editor?.code.destroy()
}

/// Removes a tab's editor, listeners and DOM. Its unsent edit is posted first only when `send`.
async function destroyTab(tab: Tab, send: boolean) {
  if (send) sendPending(tab)
  clearTimer(tab)
  tabs.delete(tab.id)
  const wasActive = activeId === tab.id
  savedScroll.set(tab.id, scrollOf(tab))
  if (wasActive) activeId = null
  const editor = tab.editor
  tab.editor = null
  if (wasActive) find.activeChanged()
  await destroyEditor(editor)
  tab.container.remove()
}

/// The tab's scroll position: read from what scrolls while it is shown, else the one `show` kept when it was hidden.
/// WYSIWYG: the page's offset in pixels. Code and Source, which scroll in CodeMirror: lines above the top (with the
/// fraction of a cut line), as CodeMirror only guesses the height of lines it has not drawn yet.
function scrollOf(tab: Tab): number {
  if (activeId !== tab.id || !tab.editor) return tab.scroll
  if (tab.editor.type === 'crepe') return window.scrollY
  const view = tab.editor.code.view
  const top = view.scrollDOM.scrollTop - view.documentPadding.top
  if (top <= 0) return 0
  const block = view.lineBlockAtHeight(top)
  return view.state.doc.lineAt(block.from).number - 1 + Math.min((top - block.top) / block.height, 0.999)
}

function scrollBack(tab: Tab) {
  const view = tab.editor?.type === 'code' ? tab.editor.code.view : null
  window.scrollTo(0, view ? 0 : tab.scroll)
  if (!view || tab.scroll <= 0) return
  const left = view.scrollDOM.scrollLeft
  const { doc } = view.state
  const pos = doc.line(Math.min(Math.floor(tab.scroll) + 1, doc.lines)).from
  view.dispatch({ effects: EditorView.scrollIntoView(pos, { y: 'start' }) })
  // Finding a block by height makes CodeMirror scroll and measure now, so the line's real height is known (else it
  // would scroll on the next frame, over the position set here).
  view.lineBlockAtHeight(0)
  const block = view.lineBlockAt(pos)
  view.scrollDOM.scrollTop = view.documentPadding.top + block.top + (tab.scroll % 1) * block.height
  view.scrollDOM.scrollLeft = left
}

function show(tab: Tab) {
  const previous = activeId == null ? undefined : tabs.get(activeId)
  if (previous && previous !== tab) {
    previous.scroll = scrollOf(previous)
    previous.container.hidden = true
  }
  activeId = tab.id
  tab.container.hidden = false
  // Most recently used last.
  tabs.delete(tab.id)
  tabs.set(tab.id, tab)
  // A tab that is already shown (the panel reopened) stays where it is: its `scroll` is from its last switch.
  if (previous !== tab) scrollBack(tab)
  find.activeChanged()
}

function editorView(tab: Tab): { focus(): void } | null {
  const editor = tab.editor
  if (!editor) return null
  return editor.type === 'crepe' ? editor.markdown.crepe.editor.ctx.get(editorViewCtx) : editor.code.view
}

/// One heading of a Markdown tab, for the panel's table of contents.
interface Heading {
  level: number
  text: string
}

/// A heading and where it is: a ProseMirror position (WYSIWYG) or a CodeMirror line start (Source).
type HeadingAt = Heading & { pos: number }

/// The tab's headings in document order. WYSIWYG: the document's heading nodes (ATX and setext).
/// Source: ATX headings outside fenced code blocks. None for code tabs or a tab without an editor.
function headingsOf(tab: Tab): HeadingAt[] {
  const editor = tab.editor
  if (!editor || tab.kind !== 'markdown') return []
  const found: HeadingAt[] = []
  if (editor.type === 'crepe') {
    const view = editor.markdown.crepe.editor.ctx.get(editorViewCtx)
    view.state.doc.descendants((node, pos) => {
      if (node.type.name === 'heading') {
        found.push({ level: Number(node.attrs.level) || 1, text: node.textContent.trim(), pos })
        return false
      }
      return true
    })
    return found
  }
  const doc = editor.code.view.state.doc
  let fence: string | null = null
  for (let number = 1; number <= doc.lines; number++) {
    const line = doc.line(number)
    const opener = /^ {0,3}(`{3,}|~{3,})/.exec(line.text)
    if (opener) {
      if (fence == null) fence = opener[1][0]
      else if (opener[1][0] === fence) fence = null
      continue
    }
    if (fence != null) continue
    const match = /^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$/.exec(line.text)
    if (match) found.push({ level: match[1].length, text: (match[2] ?? '').trim(), pos: line.from })
  }
  return found
}

/// Puts the caret at the start of the tab's `index`-th heading and scrolls it to the top of the page.
function scrollToHeading(tab: Tab, index: number): boolean {
  const heading = headingsOf(tab)[index]
  const editor = tab.editor
  if (!heading || !editor) return false
  const smooth = !window.matchMedia('(prefers-reduced-motion: reduce)').matches
  if (editor.type === 'crepe') {
    const view = editor.markdown.crepe.editor.ctx.get(editorViewCtx)
    const selection = TextSelection.near(view.state.doc.resolve(heading.pos + 1))
    view.dispatch(view.state.tr.setSelection(selection))
    view.focus()
    const element = view.nodeDOM(heading.pos)
    if (element instanceof HTMLElement) element.scrollIntoView({ block: 'start', behavior: smooth ? 'smooth' : 'auto' })
    return true
  }
  const view = editor.code.view
  view.dispatch({ selection: { anchor: heading.pos }, effects: EditorView.scrollIntoView(heading.pos, { y: 'start', yMargin: 12 }) })
  view.focus()
  return true
}

/// Clears a tab's revealed match (revealMatch).
function clearReveal(tab: Tab | undefined) {
  const editor = tab?.editor
  if (editor?.type === 'code') editor.code.view.dispatch({ effects: setReveal.of(null) })
  else if (editor) {
    const view = editor.markdown.crepe.editor.ctx.get(editorViewCtx)
    view.dispatch(view.state.tr.setMeta(revealKey, null))
  }
}

const clamp = (value: number, min: number, max: number) => Math.min(Math.max(Math.trunc(value) || 0, min), max)

/// Selects a search match and scrolls it into view: `line` is 1-based, `from` and `to` are UTF-16 columns in that line
/// (all clamped to the document). Code and Source tabs select the exact range, centred. WYSIWYG selects the k-th
/// occurrence of the matched text (case-sensitive literal), k being its occurrences before the match in the Markdown;
/// false, with nothing changed, when there is none. Never switches the mode; the editor takes the focus only when `focus`.
/// The match is also drawn as the find widget's current one (an editor draws no selection without the focus), until the
/// next change of text or selection there, or the find widget opens.
function revealMatch(tab: Tab, line: number, from: number, to: number, focus: boolean): boolean {
  const editor = tab.editor
  if (!editor) return false
  if (editor.type === 'code') {
    const view = editor.code.view
    const doc = view.state.doc
    const target = doc.line(clamp(line, 1, doc.lines))
    const start = clamp(from, 0, target.length)
    const end = clamp(to, start, target.length)
    view.dispatch({
      selection: { anchor: target.from + start, head: target.from + end },
      effects: [EditorView.scrollIntoView(target.from + start, { y: 'center' }), setReveal.of({ from: target.from + start, to: target.from + end })],
    })
    if (focus) view.focus()
    return true
  }
  // Lines as the search (and CodeMirror) split them: at the one separator the text uses most only.
  const source = currentText(tab)
  const separator = detectLineBreak(source)
  const lines = separator === null ? [source] : source.split(separator)
  const index = clamp(line, 1, lines.length) - 1
  let offset = 0
  for (let i = 0; i < index; i++) offset += lines[i].length + (separator?.length ?? 0)
  const text = lines[index]
  const start = clamp(from, 0, text.length)
  const needle = text.slice(start, clamp(to, start, text.length))
  if (needle === '') return false
  // Non-overlapping, as the WYSIWYG search counts (a match overlapping an earlier one may be unreachable: false).
  const at = offset + start
  let k = 0
  for (let i = source.indexOf(needle); i !== -1 && i < at; i = source.indexOf(needle, i + needle.length)) k++
  const view = editor.markdown.crepe.editor.ctx.get(editorViewCtx)
  const match = proseMatches(view.state, new ProseQuery({ search: needle, caseSensitive: true, literal: true }), k + 1)[k]
  if (!match) return false
  view.dispatch(view.state.tr.setSelection(TextSelection.create(view.state.doc, match.from, match.to)).setMeta(revealKey, match))
  if (focus) view.focus()
  // ProseMirror scrolls to its selection only with the focus: the page scrolls itself (a hidden tab keeps its place).
  const rect = activeId === tab.id ? proseRectOf(view, match.from) : null
  if (rect) window.scrollBy({ top: (rect.top + rect.bottom) / 2 - window.innerHeight / 2 })
  return true
}

/// Inserts text at the cursor as a user edit. Debug builds only (installed by `open` with `debug`).
function debugInsert(tabId: string, text: string): boolean {
  const editor = tabs.get(tabId)?.editor
  if (!editor) return false
  if (editor.type === 'code') {
    const view = editor.code.view
    view.dispatch(view.state.replaceSelection(view.state.toText(text)), { userEvent: 'input.type', scrollIntoView: true })
  } else {
    const view = editor.markdown.crepe.editor.ctx.get(editorViewCtx)
    editor.markdown.gate.noteInput()
    view.dispatch(view.state.tr.insertText(text).scrollIntoView())
  }
  return true
}

const bridge = {
  /// Opens a tab's editor with Swift's text and shows it. Re-opening a live tab replaces its editor
  /// and drops its unsent edit (Swift's text wins; Swift flushes first). Evicts the least recently
  /// used tab beyond MAX_LIVE, posting its unsent edit as `changed` before destroying it.
  open(tabId: string, options: OpenOptions): Promise<void> {
    return serial(async () => {
      const start = performance.now()
      if (options.debug) (window.flypad as FlyPadBridge).debugInsert = (id, text) => serial(() => debugInsert(id, text))
      const existing = tabs.get(tabId)
      if (existing) await destroyTab(existing, false)
      for (const victim of tabs.values()) {
        if (tabs.size < MAX_LIVE) break
        await destroyTab(victim, true)
      }
      const container = document.createElement('div')
      container.className = 'flypad-tab'
      container.dataset.tabId = tabId
      container.hidden = true
      root.appendChild(container)
      const tab: Tab = {
        id: tabId,
        kind: options.kind,
        filename: options.filename,
        mode: options.kind === 'markdown' ? options.mode : 'source',
        wrap: options.wrap,
        rev: options.rev,
        original: options.kind === 'markdown' ? options.text : null,
        dirty: false,
        timer: null,
        container,
        editor: null,
        scroll: savedScroll.get(tabId) ?? 0,
      }
      savedScroll.delete(tabId)
      tabs.set(tabId, tab)
      try {
        tab.editor = await createEditor(tab, options.text)
      } catch (error) {
        await destroyTab(tab, false)
        throw error
      }
      show(tab)
      post({ type: 'ready', tabId, ms: Math.round(performance.now() - start) })
    })
  },

  /// Shows a live tab. False when the tab has no live editor: Swift then calls `open` with its text.
  activate(tabId: string): Promise<boolean> {
    return serial(() => {
      const tab = tabs.get(tabId)
      if (!tab?.editor) return false
      show(tab)
      return true
    })
  },

  /// Puts an external text in (no edit, not in the undo history) and sets the tab's rev.
  replace(tabId: string, text: string, rev: number): Promise<boolean> {
    return serial(() => {
      const tab = tabs.get(tabId)
      const editor = tab?.editor
      if (!tab || !editor) return false
      clearTimer(tab)
      tab.dirty = false
      tab.rev = rev
      if (editor.type === 'crepe') {
        tab.original = text
        editor.markdown.gate.suppress()
        editor.markdown.crepe.editor.action(setMarkdown(text, { origin: FLYPAD_ORIGIN, addToHistory: false }))
      } else {
        if (tab.kind === 'markdown') tab.original = text
        editor.code.replace(text)
      }
      return true
    })
  },

  /// Switches a Markdown tab between WYSIWYG and Source. An unsent edit is posted first.
  setMode(tabId: string, mode: Mode): Promise<boolean> {
    return serial(async () => {
      const tab = tabs.get(tabId)
      if (!tab?.editor || tab.kind !== 'markdown') return false
      if (tab.mode === mode) return true
      sendPending(tab)
      const text = currentText(tab)
      const old = tab.editor
      tab.editor = null
      // The find widget lets go of the old editor before it is destroyed (the new one asks it for its highlights).
      if (activeId === tab.id) find.activeChanged()
      await destroyEditor(old)
      tab.mode = mode
      // WYSIWYG keeps the exact text it loaded until the first edit; Source shows it as is.
      if (mode === 'wysiwyg') tab.original = text
      tab.editor = await createEditor(tab, text)
      if (activeId === tab.id) find.activeChanged()
      return true
    })
  },

  /// Soft wrap for code tabs and Source mode. WYSIWYG tabs ignore it (code blocks have their own toggle).
  setWrap(on: boolean): Promise<void> {
    return serial(() => {
      for (const tab of tabs.values()) {
        tab.wrap = on
        if (tab.editor?.type === 'code') tab.editor.code.setWrap(on)
      }
    })
  },

  /// The page colors switch at once; the editors' CodeMirror theme in order (after an open in flight).
  setTheme(theme: 'light' | 'dark'): Promise<void> {
    document.documentElement.classList.toggle('dark', theme === 'dark')
    document.documentElement.classList.toggle('light', theme === 'light')
    dark = theme === 'dark'
    return serial(() => {
      for (const tab of tabs.values()) {
        const editor = tab.editor
        if (editor?.type === 'code') editor.code.setDark(dark)
        else editor?.markdown.crepe.editor.action(setCodeMirrorTheme(codeTheme(dark)))
      }
    })
  },

  /// Returns (without posting) the unsent edits of one tab or of all live tabs; they count as sent.
  flush(tabId?: string): { tabId: string; text: string; rev: number }[] {
    const list = tabId == null ? [...tabs.values()] : [tabs.get(tabId)].filter((tab) => tab != null)
    return list.map(takePending).filter((pending) => pending != null)
  },

  /// Destroys a tab's editor and drops its unsent edit (Swift flushes before closing a tab).
  close(tabId: string): Promise<void> {
    return serial(async () => {
      const tab = tabs.get(tabId)
      if (tab) await destroyTab(tab, false)
      savedScroll.delete(tabId)
    })
  },

  /// Every tab's scroll position, for `restoreScroll` in the next page (the host releases a hidden page after a while).
  scrollPositions(): Record<string, number> {
    return Object.fromEntries([...savedScroll, ...[...tabs.values()].map((tab) => [tab.id, scrollOf(tab)] as const)])
  },

  /// Called on a new page before the first `open`: tabs open at these positions.
  restoreScroll(positions: Record<string, number>) {
    for (const [tabId, y] of Object.entries(positions)) savedScroll.set(tabId, y)
  },

  focus(): Promise<void> {
    return serial(() => {
      const tab = activeId == null ? undefined : tabs.get(activeId)
      if (tab) editorView(tab)?.focus()
    })
  },

  /// The tab's headings (level, text) for the table of contents; empty for code tabs.
  headings(tabId: string): Promise<Heading[]> {
    return serial(() => {
      const tab = tabs.get(tabId)
      return tab ? headingsOf(tab).map(({ level, text }) => ({ level, text })) : []
    })
  },

  /// Moves the caret to the tab's `index`-th heading (as `headings` lists them) and scrolls to it.
  scrollToHeading(tabId: string, index: number): Promise<boolean> {
    return serial(() => {
      const tab = tabs.get(tabId)
      return tab ? scrollToHeading(tab, index) : false
    })
  },

  /// Selects a search match (1-based line, UTF-16 columns in it) and scrolls it into view; see revealMatch above.
  revealMatch(tabId: string, line: number, from: number, to: number, focus: boolean): Promise<boolean> {
    return serial(() => {
      const tab = tabs.get(tabId)
      return tab ? revealMatch(tab, line, from, to, focus) : false
    })
  },
}

type FlyPadBridge = typeof bridge & { debugInsert?: (tabId: string, text: string) => Promise<boolean> }

window.flypad = bridge

// ---------------------------------------------------------------------------
// Page-wide listeners, installed once.

const isEditable = (element: Element) => element.closest('[contenteditable="true"]') != null

// A code block's language list: Crepe opens it under the language chip with no room check, so near the
// page's bottom it ran past the window and made the whole page scroll. Once it is placed (two frames
// after the click), it moves above the chip when it overflows below and there is more room above.
// `top` is relative to the list's offset parent (the block's floating tools).
const LIST_GAP = 6
document.addEventListener(
  'click',
  (event) => {
    const chip = event.target instanceof Element ? event.target.closest('.milkdown-code-block .language-button') : null
    if (!chip) return
    requestAnimationFrame(() =>
      requestAnimationFrame(() => {
        const picker = chip.closest('.tools')?.querySelector<HTMLElement>('.language-picker')
        const list = picker?.querySelector('.list-wrapper')
        const parent = picker?.offsetParent
        if (!picker || !list || !parent) return
        const chipRect = chip.getBoundingClientRect()
        const listRect = list.getBoundingClientRect()
        const roomBelow = window.innerHeight - chipRect.bottom
        if (listRect.bottom <= window.innerHeight || chipRect.top <= roomBelow) return
        const pickerPadding = listRect.top - picker.getBoundingClientRect().top
        const top = chipRect.top - LIST_GAP - listRect.height - pickerPadding - parent.getBoundingClientRect().top
        picker.style.top = `${top}px`
      }),
    )
  },
  true,
)

// Esc posts `escape` unless an editor menu, picker or tooltip used it:
// - The slash and block menus close on Esc from a window capture listener added when they show, so
//   later than this one: whether one is open is read here, before they run.
// - CodeMirror keymaps (search panel, multiple selections) and menus with the focus prevent the
//   default; the link editor stops the event. ProseMirror prevents the default of every Esc in its
//   text, so there it means nothing.
// - The language picker only clears its filter: Esc closes it here.
// Menus are looked up in the active tab only (a hidden tab may keep its picker open).
const activeContainer = () => (activeId == null ? undefined : tabs.get(activeId)?.container)
let menuOpenAtEsc = false
window.addEventListener(
  'keydown',
  (event) => {
    if (event.key === 'Escape') menuOpenAtEsc = activeContainer()?.querySelector('.milkdown-slash-menu[data-show="true"]') != null
  },
  true,
)
window.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape' || event.isComposing || menuOpenAtEsc) return
  const picker = activeContainer()?.querySelector<HTMLElement>('.language-button[data-expanded="true"]')
  if (picker) {
    picker.click()
    return
  }
  const target = event.target instanceof Element ? event.target : null
  const inProseText = target?.closest('.ProseMirror') != null && target.closest('.cm-editor') == null
  if (event.defaultPrevented && !inProseText) return
  post({ type: 'escape' })
})

document.addEventListener(
  'click',
  (event) => {
    const target = event.target
    if (!(target instanceof Element)) return
    const link = target.closest('a[href]')
    if (link) {
      event.preventDefault()
      // In the text a plain click places the caret; Cmd-click opens, and Ctrl-click where the host's shim allows it
      // (Windows). On macOS Ctrl-click is the context menu, and WebKit may still fire a click with ctrlKey after it.
      if (isEditable(link) && !(event.metaKey || (event.ctrlKey && window.__flypadCtrlOpensLinks))) return
      post({ type: 'openLink', url: link.getAttribute('href') })
      return
    }
    // The block's copy button writes navigator.clipboard, which may be unavailable in the panel.
    const copy = target.closest('.milkdown-code-block .copy-button')
    if (copy) {
      const dom = copy.closest('.milkdown-code-block')?.querySelector<HTMLElement>('.cm-editor')
      const view = dom ? EditorView.findFromDOM(dom) : null
      if (view) post({ type: 'copy', text: view.state.doc.toString() })
    }
  },
  true,
)
