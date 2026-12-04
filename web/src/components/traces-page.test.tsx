import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import { editorText, setEditorText } from '@/test/editor'
import type { TraceSummary } from '@/lib/api'

const slow: TraceSummary = {
  traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
  start: '2026-12-03T12:00:00Z',
  durationNs: 1_250_000_000,
  rootName: 'GET /orders/{id}',
  rootService: 'checkout',
  spanCount: 12,
  errorCount: 2,
  hasRoot: true,
}
const fast: TraceSummary = {
  ...slow,
  traceId: '0af7651916cd43dd8448eb211c80319c',
  start: '2026-12-03T12:00:05Z',
  durationNs: 3_000_000,
  rootName: 'GET /health',
  spanCount: 1,
  errorCount: 0,
  hasRoot: false,
}

function stubApi(list: (url: URL) => Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/traces?')) return list(new URL(url, 'http://localhost'))
    if (url.startsWith('/api/traces/')) return Response.json({ traceId: slow.traceId, spans: [], truncated: false })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const lastListUrl = (fetchMock: ReturnType<typeof stubApi>) =>
  new URL(String(fetchMock.mock.calls.map(([input]) => String(input)).filter((u) => u.startsWith('/api/traces?')).at(-1)), 'http://localhost')

describe('Traces page', () => {
  it('lists traces with service, root span, duration, span count and errors', async () => {
    stubApi(() => Response.json({ traces: [fast, slow], truncated: true }))

    renderApp('/traces')

    const rows = await screen.findAllByRole('row')
    expect(rows.slice(1).map((row) => within(row).getAllByRole('cell').slice(1).map((c) => c.textContent))).toEqual([
      ['checkout', 'GET /health(root not received)', '3.00 ms', '1', 'OK'],
      ['checkout', 'GET /orders/{id}', '1.25 s', '12', '2 errors'],
    ])
    expect(screen.getByText(/Showing the first 2/)).toBeInTheDocument()
  })

  it('applies the filter and sort from the URL and the controls', async () => {
    const fetchMock = stubApi(() => Response.json({ traces: [slow], truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp("/traces?filter=%40Status%20%3D%20'Error'")

    await screen.findByRole('link', { name: 'GET /orders/{id}' })
    expect(editorText()).toBe("@Status = 'Error'")
    expect(lastListUrl(fetchMock).searchParams.get('filter')).toBe("@Status = 'Error'")
    expect(lastListUrl(fetchMock).searchParams.get('sort')).toBe('start')

    await user.click(screen.getByRole('button', { name: 'Duration' }))
    await waitFor(() => expect(lastListUrl(fetchMock).searchParams.get('sort')).toBe('duration'))
    expect(router.state.location.search).toMatchObject({ sort: 'duration' })
    expect(screen.getByRole('columnheader', { name: 'Duration' })).toHaveAttribute('aria-sort', 'descending')

    setEditorText('@Duration > 500')
    await user.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(lastListUrl(fetchMock).searchParams.get('filter')).toBe('@Duration > 500'))
  })

  it('shows a rejected filter with its message', async () => {
    stubApi(() => Response.json({ errors: { filter: ['Unknown span property @Level'] }, position: 0, length: 6 }, { status: 400 }))

    renderApp("/traces?filter=%40Level%20%3D%20'Error'")

    expect(await screen.findByRole('alert')).toHaveTextContent('Unknown span property @Level')
  })

  it('shows the server’s reason when the list hits a limit', async () => {
    stubApi(() => Response.json({ title: 'Query timed out', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.', code: 'query_timeout' }, { status: 503 }))

    renderApp('/traces')

    expect(await screen.findByRole('alert')).toHaveTextContent('The query ran longer than 30 seconds and was stopped.')
  })

  it('opens the waterfall from a row or a pasted trace id', async () => {
    stubApi(() => Response.json({ traces: [slow], truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp('/traces')

    await user.click(await screen.findByRole('cell', { name: '1.25 s' }))
    await waitFor(() => expect(router.state.location.pathname).toBe(`/traces/${slow.traceId}`))

    await router.navigate({ to: '/traces' })
    await screen.findByRole('link', { name: 'GET /orders/{id}' })
    setEditorText(fast.traceId.toUpperCase())
    await user.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(router.state.location.pathname).toBe(`/traces/${fast.traceId}`))
  })

  it('recalls trace queries, but doesn’t record a pasted trace id', async () => {
    const fetchMock = stubApi(() => Response.json({ traces: [slow], truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp('/traces')
    await screen.findByRole('link', { name: 'GET /orders/{id}' })
    const recorded = () =>
      fetchMock.mock.calls.filter(([input, init]) => String(input) === '/api/query-history' && init?.method === 'POST').map(([, init]) => JSON.parse(String(init!.body)))

    setEditorText(fast.traceId)
    await user.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(router.state.location.pathname).toBe(`/traces/${fast.traceId}`))
    expect(recorded()).toEqual([])
    expect(fetchMock).toHaveBeenCalledWith('/api/query-history?kind=traces', expect.anything())
  })

  it('records an applied span filter', async () => {
    const fetchMock = stubApi(() => Response.json({ traces: [slow], truncated: false }))
    const user = userEvent.setup()
    renderApp('/traces')
    await screen.findByRole('link', { name: 'GET /orders/{id}' })

    setEditorText(' @Duration > 500 ')
    await user.click(screen.getByRole('button', { name: 'Apply' }))

    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith('/api/query-history', expect.objectContaining({ method: 'POST', body: JSON.stringify({ kind: 'traces', query: '@Duration > 500' }) })),
    )
  })
})
