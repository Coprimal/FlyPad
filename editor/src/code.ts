// The CodeMirror 6 editor for code tabs and for Markdown Source mode.
// Only a transaction with a user event and without the FlyPad "remote" annotation counts as an edit,
// and the text keeps its line breaks byte-exact (EditorState.lineSeparator detected from the text).
import { defaultKeymap, history, historyKeymap, indentWithTab, toggleBlockComment, toggleComment } from '@codemirror/commands'
import { markdown, markdownLanguage } from '@codemirror/lang-markdown'
import { bracketMatching, defaultHighlightStyle, LanguageDescription, syntaxHighlighting } from '@codemirror/language'
import { languages } from '@codemirror/language-data'
import { searchKeymap } from '@codemirror/search'
import { oneDark } from '@codemirror/theme-one-dark'
import { Annotation, Compartment, EditorState, type Extension, type StateCommand, Text, Transaction } from '@codemirror/state'
import { type Command, EditorView, gutters, keymap, lineNumbers } from '@codemirror/view'

/// Marks every change FlyPad makes itself (opening, replacing, reconfiguring). Never an edit.
export const remote = Annotation.define<boolean>()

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
function detectLineBreak(text: string): string | null {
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
    keymap.of([...editKeymap, ...historyKeymap, ...searchKeymap, indentWithTab]),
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
