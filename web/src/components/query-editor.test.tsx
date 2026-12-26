import { useState } from 'react'
import { currentCompletions, startCompletion } from '@codemirror/autocomplete'
import { QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { QueryEditor, type QueryError, type QueryHistory } from '@/components/query-editor'
import { createQueryClient } from '@/lib/query-client'
import type { PropertyCatalog } from '@/lib/api'
import { editorBox, editorText, editorView, setEditorText } from '@/test/editor'

const catalog: PropertyCatalog = {
  sampled: 2,
  attributes: [{ path: ['http.method'], values: ['GET', 'POST'] }],
  resource: [],
}

function renderEditor({
  value = '',
  error = null as QueryError | null,
  onSubmit = vi.fn<(text: string) => void>(),
  history = undefined as QueryHistory | undefined,
} = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => (String(input) === '/api/computed-fields' ? Response.json([]) : Response.json(catalog)))
  vi.stubGlobal('fetch', fetchMock)
  const onChange = vi.fn<(text: string) => void>()
  function Host() {
    const [current] = useState(error)
    return <QueryEditor label="Filter" value={value} onChange={onChange} onSubmit={onSubmit} error={current} history={history} />
  }
  render(
    <QueryClientProvider client={createQueryClient({ onUnauthorized: () => {}, retry: false })}>
      <Host />
    </QueryClientProvider>,
  )
  return { fetchMock, onChange, onSubmit }
}

// Keys pressed right after the list opens are ignored (CodeMirror's interactionDelay), so wait that out.
const settle = () => new Promise((resolve) => setTimeout(resolve, 100))

describe('QueryEditor', () => {
  it('highlights keywords, strings, numbers, properties, built-ins and operators', async () => {
    renderEditor({ value: "@Level = 'Error' and `http.method` != 5 or not has(x) and a like 'b%' or a matches '^b'" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    // The parser runs in the background.
    await waitFor(() => expect(text('.tql-builtin')).toEqual(['@Level']))
    expect(text('.tql-string')).toEqual(["'Error'", "'b%'", "'^b'"])
    expect(text('.tql-keyword')).toEqual(['and', 'or', 'not', 'and', 'like', 'or', 'matches'])
    expect(text('.tql-property')).toEqual(['`http.method`', 'x', 'a', 'a'])
    expect(text('.tql-number')).toEqual(['5'])
    expect(text('.tql-operator')).toEqual(['=', '!='])
    expect(text('.tql-function')).toEqual(['has'])
  })

  it('highlights dashboard variables, and in after one as a keyword', async () => {
    renderEditor({ value: 'select count(*) where @Service = {{service}} and {{ env }} in [1] group by @Service' })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-variable')).toEqual(['{{service}}', '{{ env }}']))
    expect(text('.tql-keyword')).toEqual(['select', 'where', 'and', 'in', 'group', 'by'])
  })

  it('highlights arithmetic and if, then, else only where they are keywords', async () => {
    renderEditor({ value: "if Bytes / 1024 > 5 then 'big' else 'small' = Size or if = 1 or (if Then.x = 2 then a else b + 1) > 2 or (if -a > 1 then 1 else 0) = 1" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-keyword')).toEqual(['if', 'then', 'else', 'or', 'or', 'if', 'then', 'else', 'or', 'if', 'then', 'else']))
    expect(text('.tql-operator')).toEqual(['/', '>', '=', '=', '=', '+', '>', '-', '>', '='])
    expect(text('.tql-property')).toEqual(['Bytes', 'Size', 'if', 'Then.x', 'a', 'b', 'a'])
  })

  it('highlights an if that ends a line as a keyword', async () => {
    renderEditor({ value: 'if\nBytes > 1 then 1 else 0 = 1' })

    const box = editorBox()
    await waitFor(() => expect([...box.querySelectorAll('.tql-keyword')].map((e) => e.textContent)).toEqual(['if', 'then', 'else']))
  })

  it('highlights in and not in only as operators after an operand', async () => {
    renderEditor({ value: "a in [1, 'x'] or b not in [null] or not in = 2" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-keyword')).toEqual(['in', 'or', 'not', 'in', 'or', 'not']))
    expect(text('.tql-property')).toEqual(['a', 'b', 'in'])
    expect(text('.tql-number')).toEqual(['1', '2'])
    expect(text('.tql-atom')).toEqual(['null'])
  })

  it('keeps attributes named in or like as properties after where and by', async () => {
    renderEditor({ value: "select count(*) where in in [1] and like like 'x' group by in" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-property')).toEqual(['in', 'like', 'in']))
    expect(text('.tql-keyword')).toEqual(['select', 'where', 'in', 'and', 'like', 'group', 'by'])
  })

  it('highlights having, order by, asc, desc and limit in a select, and first and last as aggregates', async () => {
    renderEditor({ value: 'select count(*), first(@Message) group by order having count(*) > 1 order by count(*) desc, order asc limit 10' })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-keyword')).toEqual(['select', 'group', 'by', 'having', 'order', 'by', 'desc', 'asc', 'limit']))
    expect(text('.tql-function')).toEqual(['count', 'first', 'count', 'count'])
    expect(text('.tql-property')).toEqual(['order', 'order'])
  })

  it('highlights a filter on an attribute called select as one', async () => {
    renderEditor({ value: "select like 'x' or not in in [1]" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-property')).toEqual(['select', 'in']))
    expect(text('.tql-keyword')).toEqual(['like', 'or', 'not', 'in'])
  })

  it('keeps an attribute called in after where not as one', async () => {
    renderEditor({ value: 'select count(*) where not in in [1]' })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-property')).toEqual(['in']))
    expect(text('.tql-keyword')).toEqual(['select', 'where', 'not', 'in'])
  })

  it('highlights the stages of a piped query and the words each takes', async () => {
    renderEditor({
      value:
        "@Level = 'Error' | parse @Message 'took (\\d+)ms' as ms | eval n = to_number(ms) | stats count(*) as c, avg(n) by @Service as s " +
        "| where c > 1 and s != 'a|b' | sort c desc | lookup t on k = s ci | fields s as `as`, c | limit 5",
    })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-builtin')).toEqual(['@Level', '@Message', '@Service']))
    expect(text('.tql-keyword')).toEqual(['parse', 'as', 'eval', 'stats', 'as', 'by', 'as', 'where', 'and', 'sort', 'desc', 'lookup', 'on', 'ci', 'fields', 'as', 'limit'])
    expect(text('.tql-function')).toEqual(['to_number', 'count', 'avg'])
    expect(text('.tql-operator')).toEqual(['=', '|', '|', '=', '|', '*', '|', '>', '!=', '|', '|', '=', '|', '|'])
    expect(text('.tql-property')).toEqual(['ms', 'n', 'ms', 'c', 'n', 's', 'c', 's', 'c', 't', 'k', 's', 's', '`as`', 'c'])
  })

  it('highlights a join, the stages of its query, then its on', async () => {
    renderEditor({ value: "| join inner (@Level = 'Error' | stats count(*) as n by @Service as s) on s = @Service | where on > 1 | join (| stats count(*) as all)" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-builtin')).toEqual(['@Level', '@Service', '@Service']))
    expect(text('.tql-keyword')).toEqual(['join', 'inner', 'stats', 'as', 'by', 'as', 'on', 'where', 'join', 'stats', 'as'])
    expect(text('.tql-property')).toEqual(['n', 's', 's', 'on', 'all'])
  })

  it('keeps stage names as properties where they are no stage', async () => {
    renderEditor({ value: "stats = 1 and `where` = 'x | sort' | where sort = 1 | `stats`" })

    const box = editorBox()
    const text = (selector: string) => [...box.querySelectorAll(selector)].map((e) => e.textContent)
    await waitFor(() => expect(text('.tql-keyword')).toEqual(['and', 'where']))
    expect(text('.tql-property')).toEqual(['stats', '`where`', 'sort', '`stats`'])
  })

  it('completes the stages of a piped query after |, then what each takes', async () => {
    renderEditor()
    await screen.findByRole('textbox', { name: 'Filter' })
    const view = editorView()

    setEditorText("@Level = 'Error' | st")
    startCompletion(view)
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toEqual(['stats']))
    await settle()
    await userEvent.setup().keyboard('{ArrowDown}{Enter}')
    expect(editorText()).toBe("@Level = 'Error' | stats ")

    setEditorText("@Level = 'Error' | stats count(*) ")
    startCompletion(view)
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toEqual(['as', 'by']))
  })

  it('steps through recent queries with up and down, back to the typed text', async () => {
    const { onChange, onSubmit } = renderEditor({ value: 'draft', history: { queries: ['b = 2', 'draft', 'a = 1'], onClear: vi.fn<() => void>() } })
    const user = userEvent.setup()
    editorView().focus()

    // The recent query equal to the shown text is skipped.
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('b = 2')
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('a = 1')
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('a = 1')
    expect(onChange).toHaveBeenLastCalledWith('a = 1')
    await user.keyboard('{ArrowDown}')
    expect(editorText()).toBe('b = 2')
    await user.keyboard('{ArrowDown}')
    expect(editorText()).toBe('draft')
    await user.keyboard('{ArrowDown}')
    expect(editorText()).toBe('draft')

    // Enter runs the recalled query; editing it starts over from the edited text.
    await user.keyboard('{ArrowUp}{Enter}')
    expect(onSubmit).toHaveBeenLastCalledWith('b = 2')
    editorView().dispatch({ changes: { from: 5, insert: '0' } })
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('b = 2')
    await user.keyboard('{ArrowDown}')
    expect(editorText()).toBe('b = 20')
  })

  it('recalls line breaks as spaces and copes with the list shrinking meanwhile', async () => {
    vi.stubGlobal('fetch', vi.fn<typeof fetch>(async (input) => (String(input) === '/api/computed-fields' ? Response.json([]) : Response.json(catalog))))
    let setQueries: (queries: string[]) => void = () => {}
    function Host() {
      const [queries, set] = useState<string[]>(["'a\r\nb'", 'c = 1'])
      setQueries = set
      return <QueryEditor label="Filter" value="draft" onChange={() => {}} onSubmit={() => {}} error={null} history={{ queries, onClear: () => {} }} />
    }
    render(
      <QueryClientProvider client={createQueryClient({ onUnauthorized: () => {}, retry: false })}>
        <Host />
      </QueryClientProvider>,
    )
    const user = userEvent.setup()
    editorView().focus()

    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe("'a  b'")
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('c = 1')

    act(() => setQueries([]))
    await user.keyboard('{ArrowDown}')
    expect(editorText()).toBe('draft')

    // A reordered list (after running the shown query with Apply) keeps the place of the query shown.
    act(() => setQueries(['c = 1', 'd = 2', 'e = 3']))
    await user.keyboard('{ArrowUp}{ArrowUp}')
    expect(editorText()).toBe('d = 2')
    act(() => setQueries(['d = 2', 'c = 1', 'e = 3']))
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('c = 1')
    await user.keyboard('{ArrowDown}{ArrowDown}')
    expect(editorText()).toBe('draft')
  })

  it('leaves up and down to the suggestions while they are open', async () => {
    renderEditor({ history: { queries: ['a = 1'], onClear: vi.fn<() => void>() } })
    await screen.findByRole('textbox', { name: 'Filter' })
    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled())
    setEditorText('htt')
    startCompletion(editorView())
    await waitFor(() => expect(currentCompletions(editorView().state).length).toBeGreaterThan(0))
    const user = userEvent.setup()

    // Right after the list opens the completion keymap ignores keys, and history must too.
    await user.keyboard('{ArrowUp}')
    expect(editorText()).toBe('htt')
    setEditorText('htt')
    startCompletion(editorView())
    await waitFor(() => expect(currentCompletions(editorView().state).length).toBeGreaterThan(0))
    await settle()
    await user.keyboard('{ArrowDown}')

    expect(editorText()).toBe('htt')
    expect(editorView().dom.querySelector('.cm-tooltip-autocomplete li[aria-selected]')).not.toBeNull()
  })

  it('skips the recent query equal to the typed text, ignoring surrounding spaces', async () => {
    renderEditor({ value: ' x = 1 ', history: { queries: ['x = 1', 'y = 2'], onClear: vi.fn<() => void>() } })
    editorView().focus()

    await userEvent.setup().keyboard('{ArrowUp}')

    expect(editorText()).toBe('y = 2')
  })

  it('leaves up and down alone without recent queries', async () => {
    renderEditor({ value: 'x = 1', history: { queries: [], onClear: vi.fn<() => void>() } })
    editorView().focus()

    await userEvent.setup().keyboard('{ArrowUp}{ArrowDown}')

    expect(editorText()).toBe('x = 1')
  })

  it('runs a recent query picked from the menu, and clears them', async () => {
    const onClear = vi.fn<() => void>()
    const { onSubmit } = renderEditor({ value: 'draft', history: { queries: ["@Level = 'Error'", 'select count(*)'], onClear } })
    const user = userEvent.setup()

    await user.click(screen.getByRole('button', { name: 'Recent queries' }))
    expect(screen.getAllByRole('menuitem').map((item) => item.textContent)).toEqual(["@Level = 'Error'", 'select count(*)', 'Clear history'])
    await user.click(screen.getByRole('menuitem', { name: 'select count(*)' }))

    expect(onSubmit).toHaveBeenCalledWith('select count(*)')
    expect(editorText()).toBe('select count(*)')
    // Back in the query box, so ↑/↓ and Enter work straight away.
    await waitFor(() => expect(editorView().hasFocus).toBe(true))

    await user.click(screen.getByRole('button', { name: 'Recent queries' }))
    await user.click(screen.getByRole('menuitem', { name: 'Clear history' }))
    expect(onClear).toHaveBeenCalled()
  })

  it('returns focus to the menu button when the menu is dismissed', async () => {
    renderEditor({ history: { queries: ['a = 1'], onClear: vi.fn<() => void>() } })
    const user = userEvent.setup()

    await user.click(screen.getByRole('button', { name: 'Recent queries' }))
    await user.keyboard('{Escape}')

    await waitFor(() => expect(screen.getByRole('button', { name: 'Recent queries' })).toHaveFocus())
  })

  it('can’t clear while runs are still being saved', async () => {
    renderEditor({ history: { queries: ['a = 1'], onClear: vi.fn<() => void>(), clearDisabled: true } })

    await userEvent.setup().click(screen.getByRole('button', { name: 'Recent queries' }))

    expect(screen.getByRole('menuitem', { name: 'Clear history' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('says where recent queries come from before there are any, and has no menu without history', async () => {
    renderEditor({ history: { queries: [], onClear: vi.fn<() => void>() } })

    await userEvent.setup().click(screen.getByRole('button', { name: 'Recent queries' }))

    expect(screen.getByText('Queries you run appear here.')).toBeInTheDocument()
    expect(screen.queryByRole('menuitem', { name: 'Clear history' })).not.toBeInTheDocument()
    cleanup()
    renderEditor()
    expect(screen.queryByRole('button', { name: 'Recent queries' })).not.toBeInTheDocument()
  })

  it('can clear stored queries that can’t be recalled', async () => {
    const onClear = vi.fn<() => void>()
    renderEditor({ history: { queries: [], onClear, hasStored: true } })
    const user = userEvent.setup()

    await user.click(screen.getByRole('button', { name: 'Recent queries' }))
    expect(screen.getByText('No recent queries to show.')).toBeInTheDocument()
    await user.click(screen.getByRole('menuitem', { name: 'Clear history' }))

    expect(onClear).toHaveBeenCalled()
  })

  it('runs the query on Enter and reports edits', async () => {
    const { onChange, onSubmit } = renderEditor({ value: 'a = 1' })

    setEditorText("`http.method` = 'GET'")
    await userEvent.setup().keyboard('{Enter}')

    expect(onChange).toHaveBeenLastCalledWith("`http.method` = 'GET'")
    expect(onSubmit).toHaveBeenCalledWith("`http.method` = 'GET'")
    expect(editorText()).toBe("`http.method` = 'GET'")
  })

  it('runs the text as typed on Enter while suggestions are open', async () => {
    const { fetchMock, onSubmit } = renderEditor()
    await waitFor(() => expect(fetchMock).toHaveBeenCalled())
    const view = editorView()

    setEditorText('`http.method` = ')
    startCompletion(view)
    await waitFor(() => expect(currentCompletions(view.state)).toHaveLength(2))
    await settle()
    await userEvent.setup().keyboard('{Enter}')

    expect(onSubmit).toHaveBeenCalledWith('`http.method` = ')
    expect(editorText()).toBe('`http.method` = ')
  })

  it('keeps error offsets for a URL filter with line breaks', () => {
    renderEditor({ value: 'a = 1\r\nand b', error: { position: 11, length: 1 } })

    expect(editorText()).toBe('a = 1  and b')
    expect(screen.getByTestId('filter-error-span')).toHaveTextContent('b')
  })

  it('stays on one line: pasted line breaks become spaces', () => {
    renderEditor()

    editorView().dispatch({ changes: { from: 0, insert: 'a = 1\nand\r\nb = 2' } })

    expect(editorText()).toBe('a = 1 and b = 2')
  })

  it('underlines the parse error in place', () => {
    renderEditor({ value: "@Level = 'Error' and Elapsed", error: { position: 21, length: 7 } })

    expect(screen.getByTestId('filter-error-span')).toHaveTextContent('Elapsed')
    expect(editorBox()).toHaveAttribute('aria-invalid', 'true')
  })

  it('marks the last character for an error at the end of the query', () => {
    renderEditor({ value: 'a =', error: { position: 3, length: 0 } })

    expect(screen.getByTestId('filter-error-span')).toHaveTextContent('=')
  })

  it('autocompletes property names from /api/properties, quoting them, then their values; Enter accepts', async () => {
    const { fetchMock, onSubmit } = renderEditor()
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/properties', expect.anything()))
    const user = userEvent.setup()
    const view = editorView()

    setEditorText('http')
    startCompletion(view)
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toContain('http.method'))
    await waitFor(() => expect(screen.getByRole('listbox')).toHaveTextContent('http.method'))
    await settle()
    await user.keyboard('{ArrowDown}{Enter}')

    expect(editorText()).toBe('`http.method`')
    expect(onSubmit).not.toHaveBeenCalled()

    setEditorText('`http.method` = ')
    startCompletion(view)
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toEqual(["'GET'", "'POST'"]))
    await settle()
    await user.keyboard('{ArrowDown}{ArrowDown}{Enter}')

    expect(editorText()).toBe("`http.method` = 'POST'")
    await user.keyboard('{Enter}')
    expect(onSubmit).toHaveBeenCalledWith("`http.method` = 'POST'")
  })
})
