// The CodeMirror 6 editor for code tabs and for Markdown Source mode, and the find highlight that it shares
// with the WYSIWYG editor's code blocks.
// Only a transaction with a user event and without the FlyPad "remote" annotation counts as an edit,
// and the text keeps its line breaks byte-exact (EditorState.lineSeparator detected from the text).
import { defaultKeymap, history, historyKeymap, indentWithTab, toggleBlockComment, toggleComment } from '@codemirror/commands'
import { markdown, markdownLanguage } from '@codemirror/lang-markdown'
import { bracketMatching, defaultHighlightStyle, LanguageDescription, syntaxHighlighting } from '@codemirror/language'
import { languages } from '@codemirror/language-data'
import { search, searchKeymap } from '@codemirror/search'
import { oneDark } from '@codemirror/theme-one-dark'
import { Annotation, Compartment, EditorState, type Extension, RangeSetBuilder, StateEffect, type StateCommand, StateField, Text, Transaction } from '@codemirror/state'
import { type Command, Decoration, type DecorationSet, EditorView, gutters, keymap, lineNumbers, ViewPlugin, type ViewUpdate } from '@codemirror/view'

/// Marks every change FlyPad makes itself (opening, replacing, reconfiguring). Never an edit.
export const remote = Annotation.define<boolean>()

// ---------------------------------------------------------------------------
// Find highlight (src/find.ts): the matches of the find widget's query in a CodeMirror view, a code tab or a
// WYSIWYG code block. @codemirror/search highlights only while its own panel is open, and ProseMirror's
// decorations do not reach into a code block's CodeMirror, so the active find adapter gives the ranges here.

export interface FindRange {
  from: number
  to: number
}

export const findHooks = {
  /// The matches in `view` and the current one, or null when the find widget has nothing for it.
  ranges: null as ((view: EditorView) => { matches: readonly FindRange[]; current: FindRange | null } | null) | null,
  /// Called after a change of text or selection in any editor (CodeMirror here, ProseMirror in markdown.ts).
  changed: null as (() => void) | null,
}

/// Rebuilds a view's find highlight (dispatched with the effect only).
export const refreshFind = StateEffect.define<null>()

const findMatch = Decoration.mark({ class: 'flypad-find-match' })
const findCurrent = Decoration.mark({ class: 'flypad-find-match flypad-find-current' })

function findDecorations(view: EditorView): DecorationSet {
  const ranges = findHooks.ranges?.(view)
  if (!ranges) return Decoration.none
  const length = view.state.doc.length
  const builder = new RangeSetBuilder<Decoration>()
  for (const range of ranges.matches) {
    // A code block's ranges may be a frame behind its text (ProseMirror is updated after CodeMirror).
    if (range.to > length) break
    const current = ranges.current != null && range.from === ranges.current.from && range.to === ranges.current.to
    builder.add(range.from, range.to, current ? findCurrent : findMatch)
  }
  return builder.finish()
}

export const findHighlight = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet
    constructor(view: EditorView) {
      this.decorations = findDecorations(view)
      // A code block's CodeMirror is created before it is in the page, where its ranges cannot be found yet (and
      // again when it scrolls back into view): the widget redraws it on the next frame.
      findHooks.changed?.()
    }
    update(update: ViewUpdate) {
      if (update.docChanged || update.transactions.some((tr) => tr.effects.some((effect) => effect.is(refreshFind)))) {
        this.decorations = findDecorations(update.view)
      }
      if (update.docChanged || update.selectionSet) findHooks.changed?.()
    }
  },
  { decorations: (plugin) => plugin.decorations },
)

/// Sets (or clears, null) the revealed range of a code tab (main.ts revealMatch).
export const setReveal = StateEffect.define<FindRange | null>()

/// A search match revealed without the focus, drawn as the find widget's current match: CodeMirror draws no selection
/// without the focus. Cleared by the next change of text or selection, or when the editor takes the focus.
const revealHighlight = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(value, tr) {
    for (const effect of tr.effects) {
      if (effect.is(setReveal)) {
        const range = effect.value
        return range && range.to > range.from ? Decoration.set([findCurrent.range(range.from, range.to)]) : Decoration.none
      }
    }
    return tr.docChanged || tr.selection ? Decoration.none : value
  },
  provide: (field) => [
    EditorView.decorations.from(field),
    // At the focus event itself (focusChangeEffect comes later and would clear a range revealed in between).
    EditorView.domEventHandlers({
      focus(_event, view) {
        if (view.state.field(field).size > 0) view.dispatch({ effects: setReveal.of(null) })
      },
    }),
  ],
})

export type CodeMode = 'code' | 'source'

export interface CodeEditorOptions {
  text: string
  /// Picks the language of a code tab (unknown → plain text). Ignored in Source mode.
  filename: string
  mode: CodeMode
  wrap: boolean
  /// One Dark colors (style.css keeps its background transparent over the panel's glass).
  dark: boolean
  /// Runs synchronously inside the update of a user edit: it must not dispatch.
  onUserEdit: () => void
}

export interface CodeEditor {
  view: EditorView
  /// The text with its original line breaks.
  getText(): string
  /// Puts an external text in as a remote change (a minimal diff, so the cursor keeps its place).
  replace(text: string): void
  setWrap(on: boolean): void
  setDark(on: boolean): void
  destroy(): void
}

const wrapCompartment = new Compartment()
const languageCompartment = new Compartment()
const themeCompartment = new Compartment()

/// The CodeMirror theme for the page's theme; light keeps CodeMirror's default look (restyled in style.css).
export const codeTheme = (dark: boolean): Extension => (dark ? oneDark : [])

/// The line break the text uses most (ties prefer "\n"); null when it has none.
export function detectLineBreak(text: string): string | null {
  const crlf = text.match(/\r\n/g)?.length ?? 0
  const lf = (text.match(/\n/g)?.length ?? 0) - crlf
  const cr = (text.match(/\r/g)?.length ?? 0) - crlf
  if (crlf + lf + cr === 0) return null
  if (lf >= crlf && lf >= cr) return '\n'
  return crlf >= cr ? '\r\n' : '\r'
}

// The comment commands dispatch without a user event, so they would never count as edits.
function withUserEvent(command: StateCommand, userEvent: string): Command {
  return (view) =>
    command({
      state: view.state,
      dispatch: (tr) =>
        view.dispatch({ changes: tr.changes, selection: tr.selection, scrollIntoView: tr.scrollIntoView, userEvent }),
    })
}

const editKeymap = defaultKeymap.map((binding) => {
  if (binding.run === toggleComment) return { ...binding, run: withUserEvent(toggleComment, 'input.comment') }
  if (binding.run === toggleBlockComment) return { ...binding, run: withUserEvent(toggleBlockComment, 'input.comment') }
  return binding
})

function isUserEdit(tr: Transaction): boolean {
  return tr.docChanged && tr.annotation(Transaction.userEvent) !== undefined && !tr.annotation(remote)
}

/// Creates a CodeMirror editor in `parent`. A code tab's language loads on demand (inside the bundle).
export function createCodeEditor(parent: HTMLElement, options: CodeEditorOptions): CodeEditor {
  let destroyed = false

  const extensions = (lineBreak: string, wrap: Extension, language: Extension, theme: Extension): Extension => [
    EditorState.lineSeparator.of(lineBreak),
    // Pasted or dropped text uses the document's line break (the separator only splits on itself).
    EditorView.clipboardInputFilter.of((text, state) => text.replace(/\r\n?|\n/g, state.lineBreak)),
    lineNumbers(),
    // The gutter is transparent over the glass (style.css): it scrolls along so no text shows under it.
    gutters({ fixed: false }),
    history(),
    bracketMatching(),
    syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
    // Mod-F, F3 and Mod-G never get here: the page's find widget (src/find.ts) takes them first. The rest of the
    // search keys stay (select next occurrence, go to line). `search` keeps the query the widget sets.
    keymap.of([...editKeymap, ...historyKeymap, ...searchKeymap, indentWithTab]),
    search(),
    findHighlight,
    revealHighlight,
    wrapCompartment.of(wrap),
    languageCompartment.of(language),
    themeCompartment.of(theme),
    EditorView.updateListener.of((update) => {
      if (update.transactions.some(isUserEdit)) options.onUserEdit()
    }),
  ]

  let language: Extension = []
  let pending: LanguageDescription | null = null
  if (options.mode === 'source') {
    language = markdown({ base: markdownLanguage, codeLanguages: languages })
  } else {
    const basename = options.filename.split('/').pop() ?? ''
    const description = LanguageDescription.matchFilename(languages, basename)
    if (description?.support) language = description.support
    else pending = description
  }

  const view = new EditorView({
    parent,
    state: EditorState.create({
      doc: options.text,
      extensions: extensions(
        detectLineBreak(options.text) ?? '\n',
        options.wrap ? EditorView.lineWrapping : [],
        language,
        codeTheme(options.dark),
      ),
    }),
  })

  pending
    ?.load()
    .then((support) => {
      if (!destroyed) view.dispatch({ effects: languageCompartment.reconfigure(support), annotations: remote.of(true) })
    })
    .catch((error: unknown) => console.error(`FlyPad could not load ${pending?.name}`, error))

  function replace(text: string) {
    const state = view.state
    const lineBreak = detectLineBreak(text)
    if (lineBreak != null && lineBreak !== state.lineBreak) {
      // The separator is a static facet: a new line break style needs a new state (no transaction, no edit).
      const doc = Text.of(text.split(lineBreak))
      const next = EditorState.create({
        doc,
        selection: { anchor: Math.min(state.selection.main.head, doc.length) },
        extensions: extensions(
          lineBreak,
          wrapCompartment.get(state) ?? [],
          languageCompartment.get(state) ?? [],
          themeCompartment.get(state) ?? [],
        ),
      })
      view.setState(next)
      return
    }

    const old = state.sliceDoc()
    if (old === text) return
    // Diff the raw strings, then map the offsets to document positions (a line break is one position).
    const max = Math.min(old.length, text.length)
    const insideBreak = (s: string, i: number) => state.lineBreak === '\r\n' && s[i - 1] === '\r' && s[i] === '\n'
    let prefix = 0
    while (prefix < max && old.charCodeAt(prefix) === text.charCodeAt(prefix)) prefix++
    if (insideBreak(old, prefix) || insideBreak(text, prefix)) prefix--
    let suffix = 0
    while (suffix < max - prefix && old.charCodeAt(old.length - 1 - suffix) === text.charCodeAt(text.length - 1 - suffix)) suffix++
    if (insideBreak(old, old.length - suffix) || insideBreak(text, text.length - suffix)) suffix--

    const from = state.toText(old.slice(0, prefix)).length
    const to = from + state.toText(old.slice(prefix, old.length - suffix)).length
    view.dispatch({
      changes: { from, to, insert: state.toText(text.slice(prefix, text.length - suffix)) },
      // Kept out of the undo history, so undo never brings back the text from before the reload.
      annotations: [remote.of(true), Transaction.addToHistory.of(false)],
    })
  }

  return {
    view,
    getText: () => view.state.sliceDoc(),
    replace,
    setWrap(on) {
      view.dispatch({ effects: wrapCompartment.reconfigure(on ? EditorView.lineWrapping : []), annotations: remote.of(true) })
    },
    setDark(on) {
      view.dispatch({ effects: themeCompartment.reconfigure(codeTheme(on)), annotations: remote.of(true) })
    },
    destroy() {
      destroyed = true
      view.destroy()
      view.dom.remove()
    },
  }
}
