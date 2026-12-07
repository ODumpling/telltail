import { useEffect, useRef } from 'react'
import { autocompletion, closeBrackets, closeBracketsKeymap, completionStatus } from '@codemirror/autocomplete'
import { defaultKeymap, history as undoHistory, historyKeymap } from '@codemirror/commands'
import { syntaxHighlighting } from '@codemirror/language'
import { Annotation, EditorState, StateEffect, StateField, type ChangeSpec } from '@codemirror/state'
import { Decoration, EditorView, keymap, placeholder as placeholderText, type DecorationSet } from '@codemirror/view'
import { useQuery } from '@tanstack/react-query'
import { History } from 'lucide-react'
import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { computedFieldsQuery, propertiesQuery } from '@/lib/api'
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

/** Marks text put in by recalling a recent query, so it doesn't count as an edit. */
const recalled = Annotation.define<boolean>()

/**
 * Recent queries the editor can recall (newest first), and how to forget them (`clearDisabled` while runs are saved).
 * `hasStored`: there are stored queries to clear even if none can be recalled.
 */
export type QueryHistory = { queries: readonly string[]; onClear: () => void; clearDisabled?: boolean; hasStored?: boolean }

/**
 * When, and on which page, a query was last run from the recent-queries menu. Running one usually remounts the query box
 * (pages key it by filter), so the new editor on that page takes the focus the menu would have returned to its button.
 */
let ranFromMenu = { at: 0, path: '' }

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
 *
 * With `history`, ↑ and ↓ step through the recent queries (back to what was typed), and a menu lists them to run one
 * or clear them.
 */
export function QueryEditor({
  value,
  onChange,
  onSubmit,
  error,
  label,
  placeholder,
  describedBy,
  invalid = false,
  target = 'events',
  history,
}: {
  value: string
  onChange: (text: string) => void
  onSubmit: (text: string) => void
  error: QueryError | null
  label: string
  placeholder?: string
  describedBy?: string
  /** Marks the text invalid (`aria-invalid`, red border) without a position, e.g. for an error shown below it. */
  invalid?: boolean
  /** `spans`: span built-ins, no event property catalog (it samples events). */
  target?: 'events' | 'spans'
  history?: QueryHistory
}) {
  const host = useRef<HTMLDivElement>(null)
  const view = useRef<EditorView | null>(null)
  const { data: eventCatalog } = useQuery({ ...propertiesQuery, enabled: target === 'events' })
  const catalog = target === 'events' ? eventCatalog : undefined
  // Span filters can't use computed fields.
  const { data: computedFields } = useQuery({ ...computedFieldsQuery, enabled: target === 'events' })
  // A field that stands for an attribute (not a built-in, @...) is one typeof() takes.
  const computed = target === 'events' ? computedFields?.map((f) => ({ name: f.name, attribute: f.type === 'property' && !f.definition.startsWith('@') })) : undefined
  // Read by the long-lived editor extensions, so they always see the latest values.
  const latest = useRef({ catalog, computed, onChange, onSubmit, history })
  useEffect(() => {
    latest.current = { catalog, computed, onChange, onSubmit, history }
  })
  // Which recent query ↑/↓ shows (-1: the typed text, kept in `draft`). Any edit starts over from the typed text.
  const recall = useRef({ index: -1, draft: '' })
  // A run elsewhere (Apply, the menu) reorders the recent queries: keep ↑/↓ at the query shown, in its new place.
  const recentKey = history?.queries.join('\n')
  useEffect(() => {
    const state = recall.current
    if (state.index === -1 || !view.current) return
    const queries = (latest.current.history?.queries ?? []).filter((query) => query !== state.draft.trim())
    const shown = queries.indexOf(view.current.state.doc.toString())
    if (shown !== -1) state.index = shown
  }, [recentKey])
  // Shows a query picked from the menu and runs it.
  const runRecent = useRef<(query: string) => void>(() => undefined)

  // Created once per mount; `value` only seeds it (see above).
  useEffect(() => {
    /** Shows `text` (line breaks as spaces, as when seeded) with the cursor at the end; returns what is shown. */
    const replace = (editor: EditorView, text: string, annotation = true) => {
      const line = text.replace(/[\r\n]/g, ' ')
      editor.dispatch({
        changes: { from: 0, to: editor.state.doc.length, insert: line },
        selection: { anchor: line.length },
        scrollIntoView: true,
        ...(annotation && { annotations: recalled.of(true) }),
      })
      return line
    }

    /** ↑ (`older`) or ↓: the next recent query, other than the typed text; false leaves the key alone. */
    const step = (editor: EditorView, older: boolean) => {
      // Suggestions showing (even in the moment the completion keymap still ignores keys): the arrows aren't for history.
      if (completionStatus(editor.state) !== null) return false
      const state = recall.current
      const draft = state.index === -1 ? editor.state.doc.toString() : state.draft
      // Recent queries are stored trimmed.
      const queries = (latest.current.history?.queries ?? []).filter((query) => query !== draft.trim())
      if (older) {
        if (queries.length === 0) return false
        if (state.index + 1 >= queries.length) return true
        state.draft = draft
        state.index += 1
        replace(editor, queries[state.index])
        return true
      }
      if (state.index === -1) return false
      // The list may have shrunk meanwhile (cleared, or refreshed after a run elsewhere).
      state.index = Math.min(state.index, queries.length) - 1
      replace(editor, state.index === -1 ? state.draft : queries[state.index])
      return true
    }

    const editor = new EditorView({
      parent: host.current!,
      state: EditorState.create({
        // Line breaks (from a URL) become spaces one for one, so server error offsets still line up.
        doc: value.replace(/[\r\n]/g, ' '),
        extensions: [
          singleLine,
          undoHistory(),
          closeBrackets(),
          tqlLanguage,
          syntaxHighlighting(tqlHighlightStyle),
          // Nothing is preselected, so Enter runs the text as typed; after arrowing to a suggestion, Enter accepts it
          // (the completion keymap takes precedence over Enter-to-run below).
          autocompletion({ override: [tqlCompletions(() => latest.current.catalog, target === 'spans' ? spanBuiltIns : builtIns, () => latest.current.computed)], icons: false, selectOnOpen: false }),
          keymap.of([
            ...closeBracketsKeymap,
            {
              key: 'Enter',
              run: (v) => {
                // The run reorders the recent queries: ↑ starts over from the newest.
                recall.current.index = -1
                latest.current.onSubmit(v.state.doc.toString())
                return true
              },
            },
            // The completion keymap runs first, so ↑/↓ pick suggestions while that list is open.
            { key: 'ArrowUp', run: (v) => step(v, true) },
            { key: 'ArrowDown', run: (v) => step(v, false) },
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
            if (!update.docChanged) return
            if (!update.transactions.some((tr) => tr.annotation(recalled))) recall.current.index = -1
            latest.current.onChange(update.state.doc.toString())
          }),
        ],
      }),
    })
    view.current = editor
    if (Date.now() - ranFromMenu.at < 1000 && ranFromMenu.path === window.location.pathname) {
      ranFromMenu = { at: 0, path: '' }
      editor.focus()
    }
    runRecent.current = (query: string) => {
      ranFromMenu = { at: Date.now(), path: window.location.pathname }
      recall.current.index = -1
      latest.current.onSubmit(replace(editor, query, false))
    }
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
    if (error || invalid) content.setAttribute('aria-invalid', 'true')
    else content.removeAttribute('aria-invalid')
    if (describedBy) content.setAttribute('aria-describedby', describedBy)
    else content.removeAttribute('aria-describedby')
  }, [error, invalid, describedBy])

  return (
    <div
      data-invalid={error || invalid ? true : undefined}
      className="flex h-9 min-w-0 flex-1 items-center rounded-md border border-input bg-transparent text-base shadow-xs transition-[color,box-shadow] focus-within:border-ring focus-within:ring-[3px] focus-within:ring-ring/50 data-invalid:border-destructive data-invalid:ring-destructive/20 md:text-sm dark:bg-input/30 dark:data-invalid:ring-destructive/40"
    >
      <div ref={host} className="flex h-full min-w-0 flex-1 items-center" />
      {history && <RecentQueries history={history} onRun={(query) => runRecent.current(query)} onClose={() => view.current?.focus()} />}
    </div>
  )
}

/** The recent-queries menu at the end of the query box: pick one to run it, or clear them. */
function RecentQueries({ history, onRun, onClose }: { history: QueryHistory; onRun: (query: string) => void; onClose: () => void }) {
  // Whether the menu closed by running a query (focus then goes to the query box), not by Escape or a click outside.
  const ran = useRef(false)
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button type="button" variant="ghost" size="icon-sm" className="mr-0.5 size-7 text-muted-foreground" aria-label="Recent queries" title="Recent queries">
          <History aria-hidden />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent
        align="end"
        className="w-[min(36rem,calc(100vw-2rem))]"
        // After running a query, back to the query box rather than the button, so ↑/↓ and Enter work straight away.
        onCloseAutoFocus={(event) => {
          if (!ran.current) return
          ran.current = false
          event.preventDefault()
          onClose()
        }}
      >
        <DropdownMenuLabel className="flex items-baseline justify-between gap-4">
          Recent queries
          <span className="text-xs font-normal text-muted-foreground">↑ ↓ in the query box</span>
        </DropdownMenuLabel>
        {history.queries.length === 0 ? (
          <DropdownMenuItem disabled>{history.hasStored ? 'No recent queries to show.' : 'Queries you run appear here.'}</DropdownMenuItem>
        ) : (
          history.queries.map((query) => (
            <DropdownMenuItem
              key={query}
              title={query}
              onSelect={() => {
                ran.current = true
                onRun(query)
              }}
            >
              <span className="truncate font-mono text-xs">{query}</span>
            </DropdownMenuItem>
          ))
        )}
        {(history.queries.length > 0 || history.hasStored) && (
          <>
            <DropdownMenuSeparator />
            <DropdownMenuItem onSelect={history.onClear} disabled={history.clearDisabled}>
              Clear history
            </DropdownMenuItem>
          </>
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  )
}
