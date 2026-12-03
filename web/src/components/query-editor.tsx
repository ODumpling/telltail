import { useEffect, useRef } from 'react'
import { autocompletion, closeBrackets, closeBracketsKeymap } from '@codemirror/autocomplete'
import { defaultKeymap, history, historyKeymap } from '@codemirror/commands'
import { syntaxHighlighting } from '@codemirror/language'
import { EditorState, StateEffect, StateField, type ChangeSpec } from '@codemirror/state'
import { Decoration, EditorView, keymap, placeholder as placeholderText, type DecorationSet } from '@codemirror/view'
import { useQuery } from '@tanstack/react-query'
import { propertiesQuery } from '@/lib/api'
import { builtIns, spanBuiltIns, tqlCompletions, tqlHighlightStyle, tqlLanguage } from '@/lib/tql'

/** Where a parse error is, in UTF-16 offsets (the server's `position`/`length`). */
export type QueryError = { position: number; length: number }

const setError = StateEffect.define<QueryError | null>()

const errorMark = Decoration.mark({ class: 'cm-tql-error', attributes: { 'data-testid': 'filter-error-span' } })

/** The parse error, underlined; it follows edits until a new one is set. */
const errorField = StateField.define<DecorationSet>({
  create: () => Decoration.none,
  update(marks, tr) {
    marks = marks.map(tr.changes)
    for (const effect of tr.effects) {
      if (!effect.is(setError)) continue
      const length = tr.state.doc.length
      const error = effect.value
      if (!error || length === 0) {
        marks = Decoration.none
        continue
      }
      // An error at the end of the query (length 0) marks the last character, so it stays visible.
      const from = Math.min(Math.max(error.position, 0), length)
      const to = Math.min(from + Math.max(error.length, 0), length)
      marks = Decoration.set(to > from ? [errorMark.range(from, to)] : [errorMark.range(Math.max(from - 1, 0), Math.max(from, 1))])
    }
    return marks
  },
  provide: (field) => EditorView.decorations.from(field),
})

// One line only: pasted line breaks become spaces.
const singleLine = EditorState.transactionFilter.of((tr) => {
  if (!tr.docChanged || tr.newDoc.lines === 1) return tr
  const changes: ChangeSpec[] = []
  tr.changes.iterChanges((from, to, _fromB, _toB, inserted) => changes.push({ from, to, insert: inserted.sliceString(0, undefined, ' ') }))
  return { changes, selection: tr.selection, scrollIntoView: tr.scrollIntoView }
})

const theme = EditorView.theme({
  '&': { backgroundColor: 'transparent', minWidth: '0', flex: '1' },
  '&.cm-focused': { outline: 'none' },
  '.cm-scroller': { fontFamily: 'var(--font-mono, ui-monospace, monospace)', lineHeight: '1.75rem', overflowX: 'auto', scrollbarWidth: 'none' },
  '.cm-content': { padding: '0.25rem 0', caretColor: 'var(--foreground)' },
  '.cm-line': { padding: '0 0.75rem' },
  '.cm-placeholder': { color: 'var(--muted-foreground)' },
  '.cm-tql-error': { textDecoration: 'underline wavy var(--destructive)', textUnderlineOffset: '3px', backgroundColor: 'color-mix(in oklch, var(--destructive) 12%, transparent)' },
  '.cm-tooltip': { backgroundColor: 'var(--popover)', color: 'var(--popover-foreground)', border: '1px solid var(--border)', borderRadius: 'calc(var(--radius) * 0.8)', overflow: 'hidden' },
  '.cm-tooltip.cm-tooltip-autocomplete > ul': { fontFamily: 'var(--font-mono, ui-monospace, monospace)', maxHeight: '18rem' },
  '.cm-tooltip.cm-tooltip-autocomplete > ul > li': { padding: '0.125rem 0.5rem' },
  '.cm-tooltip.cm-tooltip-autocomplete > ul > li[aria-selected]': { backgroundColor: 'var(--accent)', color: 'var(--accent-foreground)' },
  '.cm-completionDetail': { color: 'var(--muted-foreground)', fontStyle: 'normal', marginLeft: '1em' },
  '.cm-completionMatchedText': { textDecoration: 'none', fontWeight: '600' },
})

/**
 * Single-line TQL editor: highlighting, autocomplete of built-ins, property names and common values (from
 * `GET /api/properties`), Enter runs `onSubmit`, and `error` is underlined in place. Uncontrolled: `value` is the
 * initial text (remount with a `key` to reset it); edits are reported through `onChange`.
 */
export function QueryEditor({
  value,
  onChange,
  onSubmit,
  error,
  label,
  placeholder,
  describedBy,
  target = 'events',
}: {
  value: string
  onChange: (text: string) => void
  onSubmit: (text: string) => void
  error: QueryError | null
  label: string
  placeholder?: string
  describedBy?: string
  /** `spans`: span built-ins, no event property catalog (it samples events). */
  target?: 'events' | 'spans'
}) {
  const host = useRef<HTMLDivElement>(null)
  const view = useRef<EditorView | null>(null)
  const { data: eventCatalog } = useQuery({ ...propertiesQuery, enabled: target === 'events' })
  const catalog = target === 'events' ? eventCatalog : undefined
  // Read by the long-lived editor extensions, so they always see the latest values.
  const latest = useRef({ catalog, onChange, onSubmit })
  useEffect(() => {
    latest.current = { catalog, onChange, onSubmit }
  })

  // Created once per mount; `value` only seeds it (see above).
  useEffect(() => {
    const editor = new EditorView({
      parent: host.current!,
      state: EditorState.create({
        // Line breaks (from a URL) become spaces one for one, so server error offsets still line up.
        doc: value.replace(/[\r\n]/g, ' '),
        extensions: [
          singleLine,
          history(),
          closeBrackets(),
          tqlLanguage,
          syntaxHighlighting(tqlHighlightStyle),
          // Nothing is preselected, so Enter runs the text as typed; after arrowing to a suggestion, Enter accepts it
          // (the completion keymap takes precedence over Enter-to-run below).
          autocompletion({ override: [tqlCompletions(() => latest.current.catalog, target === 'spans' ? spanBuiltIns : builtIns)], icons: false, selectOnOpen: false }),
          keymap.of([
            ...closeBracketsKeymap,
            { key: 'Enter', run: (v) => (latest.current.onSubmit(v.state.doc.toString()), true) },
            ...historyKeymap,
            ...defaultKeymap,
          ]),
          placeholderText(placeholder ?? ''),
          errorField,
          theme,
          EditorView.contentAttributes.of({
            'aria-label': label,
            'aria-multiline': 'false',
            spellcheck: 'false',
            autocapitalize: 'off',
            autocorrect: 'off',
          }),
          EditorView.updateListener.of((update) => {
            if (update.docChanged) latest.current.onChange(update.state.doc.toString())
          }),
        ],
      }),
    })
    view.current = editor
    return () => {
      editor.destroy()
      view.current = null
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps -- seeded once; remount to reset
  }, [])

  useEffect(() => {
    view.current?.dispatch({ effects: setError.of(error) })
  }, [error])

  useEffect(() => {
    const content = view.current?.contentDOM
    if (!content) return
    if (error) content.setAttribute('aria-invalid', 'true')
    else content.removeAttribute('aria-invalid')
    if (describedBy) content.setAttribute('aria-describedby', describedBy)
    else content.removeAttribute('aria-describedby')
  }, [error, describedBy])

  return (
    <div
      ref={host}
      data-invalid={error ? true : undefined}
      className="flex h-9 min-w-0 flex-1 items-center rounded-md border border-input bg-transparent text-base shadow-xs transition-[color,box-shadow] focus-within:border-ring focus-within:ring-[3px] focus-within:ring-ring/50 data-invalid:border-destructive data-invalid:ring-destructive/20 md:text-sm dark:bg-input/30 dark:data-invalid:ring-destructive/40"
    />
  )
}
