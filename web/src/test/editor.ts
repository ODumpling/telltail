import { EditorView } from '@codemirror/view'
import { screen } from '@testing-library/react'

/** The query editor's editable element (role textbox), by its label. */
export const editorBox = (name = 'Filter') => screen.getByRole('textbox', { name })

/** The CodeMirror view behind a query editor. */
export function editorView(name = 'Filter'): EditorView {
  const view = EditorView.findFromDOM(editorBox(name))
  if (!view) throw new Error(`No editor named ${name}`)
  return view
}

export const editorText = (name = 'Filter') => editorView(name).state.doc.toString()

/** Replaces the editor's text as if typed (jsdom can't drive contenteditable input), cursor at the end. */
export function setEditorText(text: string, name = 'Filter') {
  const view = editorView(name)
  view.focus()
  view.dispatch({
    changes: { from: 0, to: view.state.doc.length, insert: text },
    selection: { anchor: text.length },
    userEvent: 'input.type',
  })
}
