// Per code block soft wrap for Crepe's CodeMirror blocks.
// One shared Compartment switches EditorView.lineWrapping per view (each view has its own state).
// The state lives in `data-flypad-wrap` on the outer `.milkdown-code-block` div, which Milkdown keeps
// while it tears down an off-screen CodeMirror view and re-creates it; the button does not survive
// a teardown (the placeholder and Vue's mount clear the div), so every new view adds it again.
import { Compartment } from '@codemirror/state'
import { EditorView, ViewPlugin } from '@codemirror/view'

const WRAP_ATTR = 'data-flypad-wrap'
const BUTTON_CLASS = 'flypad-wrap-button'
const wrapCompartment = new Compartment()

function setWrap(view: EditorView, on: boolean) {
  view.dispatch({ effects: wrapCompartment.reconfigure(on ? EditorView.lineWrapping : []) })
}

const wrapButton = ViewPlugin.define((view) => {
  let destroyed = false
  let block: HTMLElement | null = null
  const button = document.createElement('button')
  button.type = 'button'
  button.className = BUTTON_CLASS
  button.textContent = 'Wrap'
  button.title = 'Wrap long lines in this block'

  const show = (on: boolean) => button.setAttribute('aria-pressed', String(on))
  const toggle = () => {
    if (!block) return
    const on = block.getAttribute(WRAP_ATTR) !== 'on'
    block.setAttribute(WRAP_ATTR, on ? 'on' : 'off')
    show(on)
    setWrap(view, on)
  }

  // The view is created before Milkdown's block header (a Vue app) mounts and moves view.dom into the
  // block, and Vue runs that mount hook later than a microtask. So the button is added on the first
  // try that finds the block: a microtask after construction, else the view's next update (the
  // measure CodeMirror runs once view.dom is in the document). Event driven, no timer.
  const attach = () => {
    if (destroyed || block) return
    block = view.dom.closest<HTMLElement>('.milkdown-code-block')
    if (!block) return
    block.querySelector(`:scope > .${BUTTON_CLASS}`)?.remove()
    const on = block.getAttribute(WRAP_ATTR) === 'on'
    show(on)
    button.addEventListener('click', toggle)
    block.appendChild(button)
    // Never dispatch inside an update.
    if (on) queueMicrotask(() => destroyed || setWrap(view, true))
  }
  queueMicrotask(attach)

  return {
    update: attach,
    destroy() {
      destroyed = true
      button.removeEventListener('click', toggle)
      button.remove()
    },
  }
})

/// Pass in the CodeMirror feature's `extensions`. Wrap is off by default.
export const blockWrap = [wrapCompartment.of([]), wrapButton]
