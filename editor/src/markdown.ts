// The WYSIWYG Markdown editor: Crepe built with only the features FlyPad uses (no Latex/KaTeX,
// ImageBlock, TopBar, AI or the toolbar over a selection), the edit gate, the serialisation mitigation,
// and the search state of the find widget (src/find.ts).
import { languages } from '@codemirror/language-data'
import { gutters } from '@codemirror/view'
import { remarkStringifyOptionsCtx, transactionOriginMeta } from '@milkdown/kit/core'
import type { Ctx } from '@milkdown/kit/ctx'
import { InputRule } from '@milkdown/kit/prose/inputrules'
import { Plugin, PluginKey, TextSelection, type Transaction } from '@milkdown/kit/prose/state'
import { Decoration, DecorationSet } from '@milkdown/kit/prose/view'
import { uploadConfig } from '@milkdown/kit/plugin/upload'
import { hrSchema, insertHrInputRule, paragraphSchema, remarkPreserveEmptyLinePlugin } from '@milkdown/kit/preset/commonmark'
import { $inputRule, $prose } from '@milkdown/kit/utils'
import { search } from 'prosemirror-search'
import { CrepeBuilder } from '@milkdown/crepe/builder'
import { blockEdit } from '@milkdown/crepe/feature/block-edit'
import { codeMirror } from '@milkdown/crepe/feature/code-mirror'
import { cursor } from '@milkdown/crepe/feature/cursor'
import { linkTooltip } from '@milkdown/crepe/feature/link-tooltip'
import { listItem } from '@milkdown/crepe/feature/list-item'
import { placeholder } from '@milkdown/crepe/feature/placeholder'
import { table } from '@milkdown/crepe/feature/table'
import { blockWrap } from './block-wrap'
import { codeTheme, findHighlight, findHooks, type FindRange } from './code'

/// Origin (transactionOriginMeta) of every change FlyPad makes itself, e.g.
/// `editor.action(setMarkdown(text, { origin: FLYPAD_ORIGIN }))`. Such changes never count as edits.
export const FLYPAD_ORIGIN = 'flypad'

// ---------------------------------------------------------------------------
// Serialisation mitigation: write new lists and marks with the markers the file already uses.
// (Lists and marks parsed from the file keep their own markers in Milkdown 7.25.)

export interface MarkdownStyle {
  bullet?: '*' | '-' | '+'
  emphasis?: '*' | '_'
  strong?: '*' | '_'
}

const FENCE = /^ {0,3}(`{3,}|~{3,})/
const THEMATIC_BREAK = /^[ \t>]*([-*_])(?:[ \t]*\1){2,}[ \t]*$/
const BULLET_ITEM = /^[ \t>]*([-*+])[ \t]+\S/
const INLINE_CODE = /(`+)[^`]*?\1/g
const STRONG = /(?<![\\*])\*\*(?=[^\s*])|(?<![\\\w_])__(?=[^\s_])/
const EMPHASIS = /(?<![\\*\w])\*(?=[^\s*])[^*\n]*?[^\s*\\]\*(?!\*)|(?<![\\\w_])_(?=[^\s_])[^_\n]*?[^\s_\\]_(?![\w_])/

/// Lines outside fenced code blocks.
function proseLines(markdown: string): string[] {
  const lines: string[] = []
  let fence: string | null = null
  for (const line of markdown.split(/\r?\n/)) {
    const match = FENCE.exec(line)
    if (fence) {
      if (match && match[1]![0] === fence[0] && match[1]!.length >= fence.length) fence = null
    } else if (match) {
      fence = match[1]!
    } else {
      lines.push(line)
    }
  }
  return lines
}

/// The bullet, emphasis and strong markers a Markdown text uses first (unset when it uses none).
export function detectMarkdownStyle(markdown: string): MarkdownStyle {
  const style: MarkdownStyle = {}
  const lines = proseLines(markdown)
  for (const line of lines) {
    if (THEMATIC_BREAK.test(line)) continue
    const bullet = BULLET_ITEM.exec(line)
    if (bullet) {
      style.bullet = bullet[1] as MarkdownStyle['bullet']
      break
    }
  }
  const text = lines.join('\n').replace(INLINE_CODE, '')
  const strong = STRONG.exec(text)
  if (strong) style.strong = strong[0][0] as MarkdownStyle['strong']
  const emphasis = EMPHASIS.exec(text.replace(/\*\*|__/g, ''))
  if (emphasis) style.emphasis = emphasis[0][0] as MarkdownStyle['emphasis']
  return style
}

/// Editor config that passes the style to remark-stringify. Milkdown reads these options only
/// while the editor is created, so this must be applied before `create()`.
export function markdownStyleConfig(style: MarkdownStyle) {
  return (ctx: Ctx) => {
    ctx.update(remarkStringifyOptionsCtx, (prev) => ({ ...prev, ...style }))
  }
}

// ---------------------------------------------------------------------------
// Edit gate: a document change is a user edit only when it follows a user input event in the editor
// and FlyPad did not make it. Opening a text, replacing it, mode switches and Milkdown's own
// normalisation never count. No timers: the input time is compared when a change happens.

const INPUT_EVENTS = ['keydown', 'beforeinput', 'paste', 'cut', 'drop', 'compositionend', 'pointerdown', 'pointerup'] as const
/// How long after a user input event a document change is still attributed to it
/// (covers ProseMirror's deferred DOM reads, e.g. the flush shortly after compositionend).
const INPUT_WINDOW_MS = 1000

export interface EditGate {
  /// Forget the last user input; call right before FlyPad changes the document itself.
  suppress(): void
  /// Count the next change as user input (the bridge's debugInsert).
  noteInput(): void
  /// Remove the input listeners.
  destroy(): void
}

/// The transaction `tr` was appended to by a plugin's appendTransaction, else `tr` itself.
function rootOf(tr: Transaction): Transaction {
  return (tr.getMeta('appendedTransaction') as Transaction | undefined) ?? tr
}

function isFlyPadChange(tr: Transaction): boolean {
  return tr.getMeta(transactionOriginMeta) != null || rootOf(tr).getMeta(transactionOriginMeta) != null
}

/// Normalisation appended to a transaction that left the document alone (e.g. Milkdown's trailing
/// paragraph, appended on the selection change of a click or an arrow key) is no user edit.
function isUserChange(tr: Transaction): boolean {
  return rootOf(tr).docChanged && !isFlyPadChange(tr)
}

function createEditGate(root: HTMLElement, onUserEdit: () => void) {
  let inputAt = Number.NEGATIVE_INFINITY
  const noteInput = () => {
    inputAt = performance.now()
  }
  // Capture phase: code blocks and menus stop some events before they bubble.
  for (const type of INPUT_EVENTS) root.addEventListener(type, noteInput, true)

  const plugin = $prose(
    () =>
      new Plugin({
        key: new PluginKey('flypad-edit-gate'),
        // Used as an observer: sees every applied transaction once, returns nothing.
        appendTransaction(transactions) {
          if (performance.now() - inputAt > INPUT_WINDOW_MS) return null
          if (transactions.some(isUserChange)) onUserEdit()
          return null
        },
      }),
  )

  const gate: EditGate = {
    suppress() {
      inputAt = Number.NEGATIVE_INFINITY
    },
    noteInput,
    destroy() {
      for (const type of INPUT_EVENTS) root.removeEventListener(type, noteInput, true)
    },
  }
  return { plugin, gate }
}

// ---------------------------------------------------------------------------

/// Pasted or dropped files insert nothing: Crepe's uploader would write `blob:` links into the file.
/// Applied after Crepe's own config, so it wins. (In the app, WKWebView takes file drops natively.)
function noUploads(ctx: Ctx) {
  ctx.update(uploadConfig.key, (prev) => ({ ...prev, uploader: async () => [] }))
}

/// prosemirror-search's query and highlights, and a watcher that tells the find widget about text and selection changes.
const findSearch = $prose(() => search())
const findWatch = $prose(
  () =>
    new Plugin({
      key: new PluginKey('flypad-find-watch'),
      view: () => ({
        update(view, previous) {
          if (view.state.doc !== previous.doc || !view.state.selection.eq(previous.selection)) findHooks.changed?.()
        },
      }),
    }),
)

/// Sets (or clears, null) the revealed range of a WYSIWYG tab: `tr.setMeta(revealKey, range)` (main.ts revealMatch).
export const revealKey = new PluginKey<DecorationSet>('flypad-reveal')

/// A search match revealed without the focus, drawn as the find widget's current match: ProseMirror draws no selection
/// without the focus. Cleared by the next change of text or selection, or when the editor takes the focus. (Not inside a
/// code block: its CodeMirror draws its own text.)
const reveal = $prose(
  () =>
    new Plugin<DecorationSet>({
      key: revealKey,
      state: {
        init: () => DecorationSet.empty,
        apply(tr, value) {
          const range = tr.getMeta(revealKey) as FindRange | null | undefined
          if (range !== undefined) {
            return range && range.to > range.from
              ? DecorationSet.create(tr.doc, [Decoration.inline(range.from, range.to, { class: 'flypad-find-match flypad-find-current' })])
              : DecorationSet.empty
          }
          return tr.docChanged || tr.selectionSet ? DecorationSet.empty : value
        },
      },
      props: {
        decorations: (state) => revealKey.getState(state),
        handleDOMEvents: {
          focus(view) {
            if (revealKey.getState(view.state) !== DecorationSet.empty) view.dispatch(view.state.tr.setMeta(revealKey, null))
            return false
          },
        },
      },
    }),
)

/// `---`, `___ ` or `*** ` typed at the start of a paragraph: Milkdown's rule leaves only the rule, so the
/// next line had to be made by hand. This one puts a paragraph after the rule (with the text that
/// followed the cursor) and the cursor at its start.
const hrWithParagraph = $inputRule(
  (ctx) =>
    new InputRule(/^(?:---|___\s|\*\*\*\s)$/, (state, _match, start, end) => {
      const $start = state.doc.resolve(start)
      if ($start.parent.type !== paragraphSchema.type(ctx)) return null
      const rest = state.doc.slice(end, $start.end()).content
      const paragraph = paragraphSchema.type(ctx).create(null, rest)
      const from = $start.before()
      const tr = state.tr.replaceWith(from, $start.after(), [hrSchema.type(ctx).create(), paragraph])
      return tr.setSelection(TextSelection.create(tr.doc, from + 2)).scrollIntoView()
    }),
)

export interface MarkdownEditor {
  crepe: CrepeBuilder
  gate: EditGate
  destroy(): Promise<void>
}

/// Creates a WYSIWYG editor in `root` for `markdown`. `onUserEdit` runs synchronously inside the
/// transaction that made a user edit: it must not dispatch (2.4 debounces and reads getMarkdown()).
/// `dark` picks the code blocks' CodeMirror theme (later: `setCodeMirrorTheme(codeTheme(dark))`).
export async function createMarkdownEditor(
  root: HTMLElement,
  markdown: string,
  dark: boolean,
  onUserEdit: () => void,
): Promise<MarkdownEditor> {
  const { plugin, gate } = createEditGate(root, onUserEdit)
  // preserveSource: getMarkdown() keeps the text (and line breaks) of every block the user did not
  // change, so a first edit no longer renumbers lists, rewrites `---` or re-pads tables.
  const crepe = new CrepeBuilder({ root, defaultValue: markdown, preserveSource: true })
  crepe.editor.config(markdownStyleConfig(detectMarkdownStyle(markdown))).config(noUploads).use(plugin).use(hrWithParagraph).use(findSearch).use(findWatch).use(reveal)
  crepe
    .addFeature(cursor)
    .addFeature(listItem)
    .addFeature(linkTooltip)
    .addFeature(blockEdit)
    .addFeature(placeholder)
    // The gutter is transparent over the block's tint (style.css): it scrolls along so no text shows under it.
    .addFeature(codeMirror, { languages, theme: codeTheme(dark), extensions: [...blockWrap, gutters({ fixed: false }), findHighlight] })
    .addFeature(table)
  try {
    // Without Milkdown's preserve-empty-line plugin an empty paragraph is saved as a blank line, not
    // as a literal `<br />` line; a `<br />` line in a file stays an HTML node. Removed before create().
    await crepe.editor.remove(remarkPreserveEmptyLinePlugin)
    await crepe.editor.remove(insertHrInputRule)
    await crepe.create()
  } catch (error) {
    gate.destroy()
    throw error
  }
  return {
    crepe,
    gate,
    async destroy() {
      gate.destroy()
      await crepe.destroy()
    },
  }
}
