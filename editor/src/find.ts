// Find and replace in the active tab, as VS Code's find widget: one widget for the page, floating at the top right.
// It drives the active editor through an adapter: CodeMirror (code tabs, Markdown Source mode) with @codemirror/search,
// or the WYSIWYG editor with prosemirror-search, whose code block matches are drawn inside each block's CodeMirror
// (findHighlight, src/code.ts). The widget owns its keys in a window capture listener, so a code block's CodeMirror
// never opens its own search panel.
//
// Keys (Mod is Cmd on macOS, Ctrl elsewhere):
//   Mod+F find · Cmd+Alt+F (macOS) or Ctrl+H replace · Enter / Shift+Enter, F3 / Shift+F3, Mod+G / Mod+Shift+G next and
//   previous · Cmd+Alt+C/W/R (macOS) or Alt+C/W/R Match Case, Whole Word, Regular Expression · Enter in the replace
//   field replaces, Mod+Alt+Enter replaces all · Esc closes it and gives the focus back to the text.
// The page posts {type: 'find', open} when the widget opens and closes (the Linux host lets Esc through while it is open).
import {
  getSearchQuery,
  replaceAll as replaceAllCode,
  replaceNext as replaceNextCode,
  SearchQuery as CodeQuery,
  setSearchQuery,
} from '@codemirror/search'
import { EditorView } from '@codemirror/view'
import { type EditorState, TextSelection } from '@milkdown/kit/prose/state'
import type { EditorView as ProseView } from '@milkdown/kit/prose/view'
import {
  replaceAll as replaceAllProse,
  replaceNext as replaceNextProse,
  SearchQuery as ProseQuery,
  setSearchState,
} from 'prosemirror-search'
import { type FindRange, findHooks, refreshFind, remote } from './code'
import type { EditGate } from './markdown'

/// Matches counted and highlighted at most; the count then reads "10000+".
const LIMIT = 10000

export interface FindQuery {
  search: string
  replace: string
  caseSensitive: boolean
  wholeWord: boolean
  regexp: boolean
}

type Option = 'caseSensitive' | 'wholeWord' | 'regexp'

/// One editor as the widget sees it. Ranges are in the editor's own positions.
export interface FindAdapter {
  /// Sets the query (null clears it and its highlights).
  setQuery(query: FindQuery | null): void
  /// The query's matches in document order, empty ones left out, at most LIMIT.
  matches(): readonly FindRange[]
  selection(): FindRange
  /// Selects a match and scrolls it into view, without taking the focus.
  select(range: FindRange): void
  replaceNext(): void
  replaceAll(): void
  selectionText(): string
  focus(): void
  /// Redraws the highlights of the editor's CodeMirror views.
  refresh(): void
  /// findHooks.ranges for one CodeMirror view, or null when the view is not this editor's.
  rangesFor(view: EditorView): { matches: readonly FindRange[]; current: FindRange | null } | null
}

const sameRange = (a: FindRange, b: FindRange) => a.from === b.from && a.to === b.to

function currentOf(matches: readonly FindRange[], selection: FindRange): FindRange | null {
  return matches.find((match) => sameRange(match, selection)) ?? null
}

/// The widget's area at the top of the window, kept clear when a match is scrolled into view.
let topClearance = 0

// ---------------------------------------------------------------------------
// Adapters

/// A code tab or Markdown Source mode.
export function codeAdapter(view: EditorView): FindAdapter {
  let query: CodeQuery | null = null
  let cache: { doc: unknown; query: CodeQuery; list: FindRange[] } | null = null

  const matches = (): readonly FindRange[] => {
    if (!query?.valid) return []
    const doc = view.state.doc
    if (cache && cache.doc === doc && cache.query === query) return cache.list
    const list: FindRange[] = []
    const cursor = query.getCursor(view.state)
    for (let next = cursor.next(); !next.done && list.length < LIMIT; next = cursor.next()) {
      if (next.value.to > next.value.from) list.push({ from: next.value.from, to: next.value.to })
    }
    cache = { doc, query, list }
    return list
  }

  const selection = (): FindRange => ({ from: view.state.selection.main.from, to: view.state.selection.main.to })

  /// A new state (a host replace with another line break style) starts with an empty query, and @codemirror/search's
  /// commands would then open its own panel: put the widget's query back first.
  const ensureQuery = () => {
    if (query && !getSearchQuery(view.state).eq(query)) {
      view.dispatch({ effects: setSearchQuery.of(query), annotations: remote.of(true) })
    }
  }

  return {
    setQuery(next) {
      query = next == null ? null : new CodeQuery({ ...next, literal: !next.regexp })
      view.dispatch({
        effects: [setSearchQuery.of(query ?? new CodeQuery({ search: '' })), refreshFind.of(null)],
        annotations: remote.of(true),
      })
    },
    matches,
    selection,
    select(range) {
      view.dispatch({
        selection: { anchor: range.from, head: range.to },
        effects: [EditorView.scrollIntoView(range.from, { y: 'nearest', yMargin: topClearance + 24 }), refreshFind.of(null)],
        userEvent: 'select.search',
      })
    },
    replaceNext() {
      if (!query?.valid) return
      ensureQuery()
      replaceNextCode(view)
    },
    replaceAll() {
      if (!query?.valid) return
      ensureQuery()
      replaceAllCode(view)
    },
    selectionText: () => view.state.sliceDoc(view.state.selection.main.from, view.state.selection.main.to),
    focus: () => view.focus(),
    refresh: () => view.dispatch({ effects: refreshFind.of(null), annotations: remote.of(true) }),
    rangesFor(other) {
      if (other !== view || !query?.valid) return null
      const list = matches()
      return { matches: list, current: currentOf(list, selection()) }
    },
  }
}

/// The query's matches in a WYSIWYG document, in order, empty ones left out, at most `limit` (non-overlapping).
export function proseMatches(state: EditorState, query: ProseQuery, limit: number): FindRange[] {
  const list: FindRange[] = []
  let pos = 0
  while (list.length < limit) {
    const result = query.findNext(state, pos)
    if (!result) break
    if (result.to > result.from) list.push({ from: result.from, to: result.to })
    pos = result.to > result.from ? result.to : result.to + 1
  }
  return list
}

/// The viewport rectangle of a WYSIWYG position: inside a code block, its line in the block's CodeMirror.
export function proseRectOf(view: ProseView, pos: number): { top: number; bottom: number } | null {
  const $pos = view.state.doc.resolve(pos)
  if ($pos.parent.type.name === 'code_block') {
    const blockPos = $pos.before()
    const dom = view.nodeDOM(blockPos)
    if (!(dom instanceof HTMLElement)) return null
    const cmDom = dom.querySelector('.cm-editor')
    const cm = cmDom instanceof HTMLElement ? EditorView.findFromDOM(cmDom) : null
    if (!cm) return dom.getBoundingClientRect()
    const line = cm.lineBlockAt(Math.min(pos - blockPos - 1, cm.state.doc.length))
    return { top: cm.documentTop + line.top, bottom: cm.documentTop + line.bottom }
  }
  try {
    return view.coordsAtPos(pos)
  } catch {
    return null
  }
}

/// A WYSIWYG Markdown tab. `gate` is its edit gate: a replacement from the widget follows no input event in the text,
/// so it is noted as input first, or it would never count as an edit (and never be saved).
export function proseAdapter(view: ProseView, container: HTMLElement, gate: EditGate): FindAdapter {
  let query: ProseQuery | null = null
  let cache: { doc: unknown; query: ProseQuery; list: FindRange[] } | null = null

  const matches = (): readonly FindRange[] => {
    if (!query?.valid) return []
    const state = view.state
    if (cache && cache.doc === state.doc && cache.query === query) return cache.list
    const list = proseMatches(state, query, LIMIT)
    cache = { doc: state.doc, query, list }
    return list
  }

  const selection = (): FindRange => ({ from: view.state.selection.from, to: view.state.selection.to })

  type Block = { cm: EditorView; pos: number; size: number }
  /// The blocks found by the refresh in progress, so each block's rangesFor does not walk the document again.
  let refreshing: Block[] | null = null

  /// The code blocks' CodeMirror views, with the ProseMirror position of their block.
  const codeBlocks = (): Block[] => {
    if (refreshing) return refreshing
    const blocks: Block[] = []
    view.state.doc.descendants((node, pos) => {
      if (node.type.name !== 'code_block') return true
      const dom = view.nodeDOM(pos)
      const cmDom = dom instanceof HTMLElement ? dom.querySelector('.cm-editor') : null
      const cm = cmDom instanceof HTMLElement ? EditorView.findFromDOM(cmDom) : null
      if (cm) blocks.push({ cm, pos, size: node.content.size })
      return false
    })
    return blocks
  }

  return {
    setQuery(next) {
      if (view.isDestroyed) return
      query = next == null ? null : new ProseQuery({ ...next, literal: !next.regexp })
      view.dispatch(setSearchState(view.state.tr, query ?? new ProseQuery({ search: '' })))
      // Code blocks draw their own highlights: redraw them (also when the query is cleared).
      this.refresh()
    },
    matches,
    selection,
    select(range) {
      view.dispatch(view.state.tr.setSelection(TextSelection.create(view.state.doc, range.from, range.to)))
      // With the focus in a code block's CodeMirror, ProseMirror does not draw its selection, and the block would set its
      // own caret back on its next update: give ProseMirror the focus, which puts the selection in place (in a code block
      // through its node view, which then has the focus).
      const active = document.activeElement
      if (active && active !== view.dom && view.dom.contains(active)) view.focus()
      const rect = proseRectOf(view, range.from)
      if (!rect) return
      // The page scrolls (Markdown tabs): only when the match is out of view or under the widget.
      if (rect.top < topClearance + 8 || rect.bottom > window.innerHeight - 8) {
        window.scrollBy({ top: rect.top - window.innerHeight / 3 })
      }
    },
    replaceNext() {
      if (!query?.valid) return
      gate.noteInput()
      replaceNextProse(view.state, view.dispatch)
    },
    replaceAll() {
      if (!query?.valid) return
      gate.noteInput()
      replaceAllProse(view.state, view.dispatch)
    },
    selectionText: () => view.state.doc.textBetween(view.state.selection.from, view.state.selection.to, '\n'),
    focus: () => view.focus(),
    refresh() {
      if (view.isDestroyed) return
      const blocks = codeBlocks()
      refreshing = blocks
      try {
        for (const { cm } of blocks) cm.dispatch({ effects: refreshFind.of(null) })
      } finally {
        refreshing = null
      }
    },
    rangesFor(cm) {
      if (view.isDestroyed || !query?.valid || !container.contains(cm.dom)) return null
      const block = codeBlocks().find((candidate) => candidate.cm === cm)
      if (!block) return null
      const start = block.pos + 1
      const end = start + block.size
      const inBlock = matches()
        .filter((match) => match.from >= start && match.to <= end)
        .map((match) => ({ from: match.from - start, to: match.to - start }))
      const sel = selection()
      const current = sel.from >= start && sel.to <= end ? currentOf(inBlock, { from: sel.from - start, to: sel.to - start }) : null
      return { matches: inBlock, current }
    },
  }
}

// ---------------------------------------------------------------------------
// The widget

const ICON = {
  chevron: '<path d="M6 4l4 4-4 4"/>',
  up: '<path d="M8 13V3M4 7l4-4 4 4"/>',
  down: '<path d="M8 3v10M4 9l4 4 4-4"/>',
  close: '<path d="M4 4l8 8M12 4l-8 8"/>',
}
const icon = (paths: string) =>
  `<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${paths}</svg>`

export interface FindController {
  /// The active tab's editor changed (shown, opened, mode switched or closed).
  activeChanged(): void
}

export function installFind(options: { adapter: () => FindAdapter | null; container: () => HTMLElement | null; post: (message: { type: 'find'; open: boolean }) => void }): FindController {
  const isMac = /Mac|iPhone|iPad/.test(navigator.platform)
  const mod = isMac ? '⌘' : 'Ctrl+'
  const alt = isMac ? '⌥⌘' : 'Alt+'

  const root = document.createElement('div')
  root.className = 'flypad-find'
  root.setAttribute('role', 'search')
  root.hidden = true
  root.innerHTML = `
    <button type="button" class="flypad-find-expand" aria-label="Toggle Replace" title="Toggle Replace" aria-expanded="false">${icon(ICON.chevron)}</button>
    <div class="flypad-find-rows">
      <div class="flypad-find-row">
        <div class="flypad-find-field">
          <input class="flypad-find-input" type="text" placeholder="Find" aria-label="Find" spellcheck="false" autocomplete="off">
          <button type="button" class="flypad-find-option" data-option="caseSensitive" aria-pressed="false" title="Match Case (${alt}C)" aria-label="Match Case">Aa</button>
          <button type="button" class="flypad-find-option" data-option="wholeWord" aria-pressed="false" title="Match Whole Word (${alt}W)" aria-label="Match Whole Word"><u>ab</u></button>
          <button type="button" class="flypad-find-option" data-option="regexp" aria-pressed="false" title="Use Regular Expression (${alt}R)" aria-label="Use Regular Expression">.*</button>
        </div>
        <span class="flypad-find-count" aria-live="polite"></span>
        <button type="button" data-action="prev" title="Previous Match (Shift+Enter)" aria-label="Previous Match">${icon(ICON.up)}</button>
        <button type="button" data-action="next" title="Next Match (Enter)" aria-label="Next Match">${icon(ICON.down)}</button>
        <button type="button" data-action="close" title="Close (Escape)" aria-label="Close">${icon(ICON.close)}</button>
      </div>
      <div class="flypad-find-row flypad-find-replace-row" hidden>
        <div class="flypad-find-field">
          <input class="flypad-find-input" type="text" placeholder="Replace" aria-label="Replace" spellcheck="false" autocomplete="off">
        </div>
        <button type="button" class="flypad-find-text-button" data-action="replace" title="Replace (Enter)">Replace</button>
        <button type="button" class="flypad-find-text-button" data-action="replaceAll" title="Replace All (${mod}${isMac ? '⌥' : 'Alt+'}Enter)">All</button>
      </div>
    </div>`
  document.body.appendChild(root)

  const [findInput, replaceInput] = [...root.querySelectorAll<HTMLInputElement>('.flypad-find-input')] as [HTMLInputElement, HTMLInputElement]
  const expand = root.querySelector<HTMLButtonElement>('.flypad-find-expand')!
  const replaceRow = root.querySelector<HTMLElement>('.flypad-find-replace-row')!
  const count = root.querySelector<HTMLElement>('.flypad-find-count')!
  const optionButtons = [...root.querySelectorAll<HTMLButtonElement>('.flypad-find-option')]
  const actionButtons = [...root.querySelectorAll<HTMLButtonElement>('[data-action="prev"], [data-action="next"], [data-action="replace"], [data-action="replaceAll"]')]

  const optionsState: Record<Option, boolean> = { caseSensitive: false, wholeWord: false, regexp: false }
  let open = false
  let adapter: FindAdapter | null = null
  let frame: number | null = null

  const query = (): FindQuery | null => {
    if (findInput.value === '') return null
    return { search: findInput.value, replace: replaceInput.value, ...optionsState }
  }

  const regexpError = (): boolean => {
    if (!optionsState.regexp || findInput.value === '') return false
    try {
      new RegExp(findInput.value, 'u')
      return false
    } catch {
      return true
    }
  }

  /// Count, button states and highlights, from the adapter's current state.
  const render = () => {
    frame = null
    if (!open) return
    const invalid = regexpError()
    findInput.toggleAttribute('aria-invalid', invalid)
    const list = adapter && query() && !invalid ? adapter.matches() : []
    if (findInput.value === '' || !adapter) count.textContent = ''
    else if (invalid) count.textContent = 'Invalid pattern'
    else if (list.length === 0) count.textContent = 'No results'
    else {
      const index = list.findIndex((match) => sameRange(match, adapter!.selection()))
      const total = list.length >= LIMIT ? `${LIMIT}+` : String(list.length)
      count.textContent = `${index === -1 ? '?' : index + 1} of ${total}`
    }
    count.classList.toggle('flypad-find-none', findInput.value !== '' && list.length === 0)
    for (const button of actionButtons) button.disabled = list.length === 0
    adapter?.refresh()
  }

  const schedule = () => {
    if (open && frame == null) frame = requestAnimationFrame(render)
  }
  findHooks.changed = schedule
  findHooks.ranges = (view) => (open ? (adapter?.rangesFor(view) ?? null) : null)

  /// Re-runs the query; `move` selects the first match at or after the selection's start (typing in the field).
  const apply = (move: boolean) => {
    if (!adapter) return
    const current = regexpError() ? null : query()
    adapter.setQuery(current)
    if (move && current) {
      const list = adapter.matches()
      const from = adapter.selection().from
      const target = list.find((match) => match.from >= from) ?? list[0]
      if (target) adapter.select(target)
    }
    schedule()
  }

  const step = (forward: boolean) => {
    if (!adapter || !query()) return
    const list = adapter.matches()
    if (list.length === 0) return
    const selection = adapter.selection()
    let target: FindRange | undefined
    if (forward) target = list.find((match) => match.from >= selection.to && !sameRange(match, selection)) ?? list[0]
    else target = [...list].reverse().find((match) => match.to <= selection.from && !sameRange(match, selection)) ?? list[list.length - 1]
    adapter.select(target!)
    schedule()
  }

  const setReplaceShown = (shown: boolean) => {
    replaceRow.hidden = !shown
    expand.setAttribute('aria-expanded', String(shown))
    if (open) topClearance = root.getBoundingClientRect().bottom
  }

  const show = (withReplace: boolean) => {
    adapter = options.adapter()
    // From the text only (as VS Code): elsewhere (the widget, the page), the selection is the current match.
    const fromEditor = options.container()?.contains(document.activeElement) ?? false
    const selected = fromEditor ? (adapter?.selectionText() ?? '') : ''
    if (selected !== '' && !selected.includes('\n') && selected.length <= 200) {
      findInput.value = optionsState.regexp ? selected.replace(/[.*+?^${}()|[\]\\/]/g, '\\$&') : selected
    }
    if (withReplace) setReplaceShown(true)
    const wasOpen = open
    open = true
    root.hidden = false
    topClearance = root.getBoundingClientRect().bottom
    if (!wasOpen) options.post({ type: 'find', open: true })
    apply(!wasOpen || selected !== '')
    const field = withReplace && findInput.value !== '' ? replaceInput : findInput
    field.focus()
    field.select()
  }

  const hide = () => {
    if (!open) return
    open = false
    root.hidden = true
    topClearance = 0
    try {
      adapter?.setQuery(null)
    } catch (error) {
      console.error('FlyPad find could not clear', error)
    }
    options.post({ type: 'find', open: false })
    adapter?.focus()
  }

  const toggleOption = (option: Option) => {
    optionsState[option] = !optionsState[option]
    root.querySelector(`[data-option="${option}"]`)?.setAttribute('aria-pressed', String(optionsState[option]))
    apply(true)
  }

  const replace = () => {
    if (!adapter || !query() || regexpError()) return
    adapter.replaceNext()
    schedule()
  }

  const replaceAll = () => {
    if (!adapter || !query() || regexpError()) return
    adapter.replaceAll()
    schedule()
  }

  findInput.addEventListener('input', () => apply(true))
  replaceInput.addEventListener('input', () => apply(false))
  expand.addEventListener('click', () => setReplaceShown(replaceRow.hidden === true))
  for (const button of optionButtons) button.addEventListener('click', () => toggleOption(button.dataset.option as Option))
  root.addEventListener('click', (event) => {
    const action = event.target instanceof Element ? event.target.closest<HTMLElement>('[data-action]')?.dataset.action : undefined
    if (action === 'prev') step(false)
    else if (action === 'next') step(true)
    else if (action === 'close') hide()
    else if (action === 'replace') replace()
    else if (action === 'replaceAll') replaceAll()
  })
  // Buttons keep the focus in the field they were used from (as VS Code's widget).
  root.addEventListener('pointerdown', (event) => {
    if (event.target instanceof Element && event.target.closest('button') && root.contains(document.activeElement)) event.preventDefault()
  })

  // The letter a keydown means, lowercase: the one typed, else (Alt changes it on macOS, or no Latin letter) the
  // physical key's.
  const letterOf = (event: KeyboardEvent): string | null => {
    if (/^[a-z]$/i.test(event.key)) return event.key.toLowerCase()
    const physical = /^Key([A-Z])$/.exec(event.code)
    return physical ? physical[1]!.toLowerCase() : null
  }

  /// An editor menu, picker or field in the active tab that takes Esc itself.
  const editorUsesEscape = (target: Element | null): boolean => {
    const container = options.container()
    if (!container) return false
    if (container.querySelector('.milkdown-slash-menu[data-show="true"], .language-button[data-expanded="true"]')) return true
    return target?.closest('input, textarea') != null
  }

  window.addEventListener(
    'keydown',
    (event) => {
      if (event.isComposing) return
      const target = event.target instanceof Element ? event.target : null
      const inWidget = target != null && root.contains(target)
      const cmd = isMac ? event.metaKey && !event.ctrlKey : event.ctrlKey && !event.metaKey
      const letter = letterOf(event)
      const consume = () => {
        event.preventDefault()
        event.stopPropagation()
      }

      if (cmd && !event.altKey && !event.shiftKey && letter === 'f') {
        consume()
        show(false)
        return
      }
      const replaceKey = isMac
        ? cmd && event.altKey && !event.shiftKey && event.code === 'KeyF'
        : event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey && letter === 'h'
      if (replaceKey) {
        consume()
        show(true)
        return
      }
      if ((event.key === 'F3' && !event.ctrlKey && !event.metaKey && !event.altKey) || (cmd && !event.altKey && letter === 'g')) {
        consume()
        if (open && findInput.value !== '') step(!event.shiftKey)
        else show(false)
        return
      }
      if (!open) return

      const toggle = isMac ? event.metaKey && event.altKey && !event.ctrlKey : event.altKey && !event.ctrlKey && !event.metaKey
      const option = ({ KeyC: 'caseSensitive', KeyW: 'wholeWord', KeyR: 'regexp' } as const)[event.code as 'KeyC' | 'KeyW' | 'KeyR']
      if (toggle && !event.shiftKey && option) {
        consume()
        toggleOption(option)
        return
      }
      if (event.key === 'Escape' && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey) {
        if (inWidget || !editorUsesEscape(target)) {
          consume()
          hide()
        }
        return
      }
      if (inWidget && event.key === 'Enter' && !(target instanceof HTMLButtonElement)) {
        consume()
        if (cmd && event.altKey) replaceAll()
        else if (target === replaceInput) replace()
        else if (target === findInput) step(!event.shiftKey)
      }
    },
    true,
  )

  return {
    activeChanged() {
      const next = options.adapter()
      if (!open) {
        adapter = next
        return
      }
      // No adapter (the last tab closed): the next frame clears the count and disables the buttons.
      schedule()
      if (adapter && adapter !== next) {
        try {
          adapter.setQuery(null)
        } catch {
          // Its editor is gone.
        }
      }
      adapter = next
      apply(false)
    },
  }
}
