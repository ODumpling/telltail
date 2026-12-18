import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import { InvalidFilterError, QueryLimitError, shouldRetry, type LogEvent } from '@/lib/api'
import { editorBox, editorText, setEditorText } from '@/test/editor'
import { parseSignalsParam } from '@/lib/signals'

function event(overrides: Partial<LogEvent>): LogEvent {
  return {
    id: crypto.randomUUID(),
    timestamp: '2026-12-03T10:00:00Z',
    ingestedAt: '2026-12-03T10:00:00Z',
    level: 'Information',
    messageTemplate: '',
    message: '',
    templateHash: 0,
    exception: null,
    service: null,
    environment: null,
    traceId: null,
    spanId: null,
    attributes: {},
    resource: {},
    apiKeyId: null,
    ...overrides,
  }
}

function stubApi(routes: Record<string, () => Response>) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    const match = Object.keys(routes).find((path) => url.startsWith(path))
    return match ? routes[match]() : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

describe('Events page', () => {
  it('lists the newest events from /api/events', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events': () =>
        Response.json({
          events: [
            event({ level: 'Error', message: 'Payment failed for order 7', timestamp: '2026-12-03T10:00:02Z' }),
            event({ level: 'Information', message: 'User 42 logged in', timestamp: '2026-12-03T10:00:01Z' }),
          ],
        }),
    })

    renderApp('/events')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Payment failed for order 7')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Error')).toBeInTheDocument()
    expect(within(rows[2]).getByText('User 42 logged in')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=500', expect.anything())
  })

  it('schedules the search as a report, with its signals and range', async () => {
    const user = userEvent.setup()
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [event({})] }) })

    const { router } = renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error'")}&signals=3&range=24h`)

    await user.click(await screen.findByRole('link', { name: 'Schedule' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/reports'))
    expect(router.state.location.search).toMatchObject({ new: 'query', query: "@Level = 'Error'", range: '24h' })
    expect(parseSignalsParam(router.state.location.search.signals)).toBe('3')
  })

  it('explains how to send events when there are none', async () => {
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp('/events')

    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
  })

  it('reports a failed load', async () => {
    stubApi({ '/api/version': version, '/api/events': () => new Response(null, { status: 500 }) })

    renderApp('/events')

    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load events')
  })

  it('shows the server’s reason when a search or query hits a limit', async () => {
    stubApi({
      '/api/version': version,
      '/api/events': () => Response.json({ title: 'Query timed out', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.', code: 'query_timeout' }, { status: 503 }),
      '/api/query': () =>
        Response.json(
          { title: 'Time range too large', detail: 'Queries can cover at most 7 days. Pick a shorter time range.', code: 'range_too_large' },
          { status: 400 },
        ),
    })

    const { unmount } = renderApp('/events')
    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.',
    )
    unmount()

    renderApp('/events?filter=select%20count(*)')
    expect(await screen.findByRole('alert')).toHaveTextContent('Queries can cover at most 7 days. Pick a shorter time range.')
  })

  it('shows the server’s reason when the selected signals are too large to run together', async () => {
    const detail =
      'The selected signals and the filter are too large to run together: 12,034 terms, at most 10,000. Select fewer signals, or shorten their filters or the filter.'
    stubApi({
      '/api/version': version,
      '/api/signals': () => Response.json([]),
      '/api/events': () =>
        Response.json({ title: 'Signals and filter too large', detail, code: 'signals_too_large', errors: { signals: [detail] } }, { status: 400 }),
    })

    renderApp('/events?signals=1,2')

    expect(await screen.findByRole('alert')).toHaveTextContent(detail)
  })

  it('keeps the spacing inside messages', async () => {
    stubApi({
      '/api/version': version,
      '/api/events': () => Response.json({ events: [event({ message: 'GET   /orders    200' })] }),
    })

    renderApp('/events')

    const cell = await screen.findByText('GET   /orders    200', { normalizer: (text) => text })
    expect(cell).toHaveClass('whitespace-pre')
  })

  it.each(['\n', '\r\n', '\u2028', '\u2029'])('shows only the first line of a multiline message (%j)', async (br) => {
    const message = `Unhandled error${br}  at Foo()`
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [event({ message })] }) })

    renderApp('/events')

    const cell = await screen.findByText('Unhandled error …')
    expect(cell).toHaveAttribute('title', message)
  })

})

describe('Events filter', () => {
  it('applies a typed filter through /api/events and the URL', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events?limit=500&filter=': () =>
        Response.json({ events: [event({ level: 'Error', message: 'Payment failed' })] }),
      '/api/events': () => Response.json({ events: [event({ message: 'Everything' })] }),
    })
    const user = userEvent.setup()

    renderApp('/events')
    await screen.findByText('Everything')
    setEditorText("@Level = 'Error'")
    await user.keyboard('{Enter}')

    expect(await screen.findByText('Payment failed')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/events?limit=500&filter=%40Level+%3D+%27Error%27',
      expect.anything(),
    )
    expect(screen.getByText(/Matching events, newest first/)).toBeInTheDocument()
  })

  it('records applied queries by kind and runs one picked from recent queries', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events': () => Response.json({ events: [] }),
      '/api/query-history?kind=events&kind=aggregates': () =>
        Response.json([{ kind: 'events', query: "@Level = 'Error'", ranAt: '2026-12-03T10:00:00Z' }]),
      '/api/query-history': () => Response.json({ kind: 'events', query: 'x', ranAt: '2026-12-03T10:00:00Z' }),
      '/api/query': () => Response.json({ columns: [], rows: [], truncated: false }),
    })
    const user = userEvent.setup()
    const { router } = renderApp('/events')
    await screen.findByText(/No events yet/)
    const recorded = () =>
      fetchMock.mock.calls
        .filter(([input, init]) => String(input) === '/api/query-history' && init?.method === 'POST')
        .map(([, init]) => JSON.parse(String(init!.body)) as unknown)

    setEditorText("'timeout'")
    await user.keyboard('{Enter}')
    await waitFor(() => expect(recorded()).toEqual([{ kind: 'events', query: "'timeout'" }]))
    setEditorText(' select count(*) ')
    await user.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(recorded()).toContainEqual({ kind: 'aggregates', query: 'select count(*)' }))

    await user.click(screen.getByRole('button', { name: 'Recent queries' }))
    await user.click(await screen.findByRole('menuitem', { name: "@Level = 'Error'" }))
    await waitFor(() => expect(router.state.location.search).toMatchObject({ filter: "@Level = 'Error'" }))
    expect(editorText()).toBe("@Level = 'Error'")
    // The box remounted with the new filter, and has the focus back.
    await waitFor(() => expect(editorBox()).toHaveFocus())
  })

  it('loads the filter from the URL and says when nothing matches', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp('/events?filter=Elapsed%20%3E%20500')

    expect(await screen.findByText('No events match this filter.')).toBeInTheDocument()
    expect(editorText()).toBe('Elapsed > 500')
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=500&filter=Elapsed+%3E+500', expect.anything())
  })

  it('says when a drilldown wrote its signals into the filter, until the filter changes', async () => {
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })
    const note = 'The signals this group was counted with use now(), so they are written into the filter as they ran, not selected.'

    renderApp(`/events?filter=${encodeURIComponent("@Timestamp >= '2026-12-03T09:36:00Z' and Status = 500")}&signalsInFilter=true`)

    const user = userEvent.setup()
    expect(await screen.findByText(note)).toBeInTheDocument()
    setEditorText('Status = 500')
    await user.keyboard('{Enter}')
    await waitFor(() => expect(screen.queryByText(note)).not.toBeInTheDocument())
  })

  it('drops the note on signals written into the filter once a signal is picked', async () => {
    const t0 = '2026-12-03T10:00:00Z'
    stubApi({
      '/api/version': version,
      '/api/events': () => Response.json({ events: [] }),
      '/api/signals': () => Response.json([{ id: 4, title: 'Errors', filter: "@Level = 'Error'", group: null, createdAt: t0, updatedAt: t0 }]),
    })
    const note = 'The signals this group was counted with use now(), so they are written into the filter as they ran, not selected.'

    renderApp(`/events?filter=${encodeURIComponent('Status = 500')}&signalsInFilter=true`)

    expect(await screen.findByText(note)).toBeInTheDocument()
    await userEvent.setup().click(await screen.findByRole('checkbox', { name: 'Errors' }))
    await waitFor(() => expect(screen.queryByText(note)).not.toBeInTheDocument())
  })

  it.each(['true', '123', 'null', '1e3', '%22x%22'])('keeps a typed ?filter=%s as filter text', async (filter) => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp(`/events?filter=${filter}`)

    expect(await screen.findByText('No events match this filter.')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith(`/api/events?limit=500&filter=${filter}`, expect.anything())
  })

  it('shows a parse error inline, pointing at the problem', async () => {
    stubApi({
      '/api/version': version,
      '/api/events': () =>
        Response.json(
          {
            title: 'Invalid filter',
            status: 400,
            errors: { filter: ['Expected a comparison for Elapsed, such as Elapsed = \'value\'.'] },
            position: 21,
            length: 7,
          },
          { status: 400 },
        ),
    })

    renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error' and Elapsed")}`)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Expected a comparison for Elapsed')
    expect(alert).toHaveTextContent('(at character 22)')
    expect(screen.getByTestId('filter-error-span')).toHaveTextContent('Elapsed')
    const input = editorBox()
    expect(input).toHaveAttribute('aria-invalid', 'true')
    expect(input).toHaveAccessibleDescription(/Expected a comparison for Elapsed/)
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('does not retry a rejected filter, but retries other failures', () => {
    expect(shouldRetry(0, new InvalidFilterError('bad', 0, 1))).toBe(false)
    expect(shouldRetry(0, new QueryLimitError('too slow', 'query_timeout'))).toBe(false)
    expect(shouldRetry(0, new Error('500'))).toBe(true)
    expect(shouldRetry(3, new Error('500'))).toBe(false)
  })

  it('clears the filter when the box is emptied', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })
    const user = userEvent.setup()

    renderApp('/events?filter=a%20%3D%201')
    await screen.findByText('No events match this filter.')
    setEditorText('')
    await user.click(screen.getByRole('button', { name: 'Apply' }))

    await waitFor(() => expect(fetchMock).toHaveBeenLastCalledWith('/api/events?limit=500', expect.anything()))
    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
  })
})

const page = (events: LogEvent[], next: string | null = null) => () => Response.json({ events, next })
const lastEventsUrl = (fetchMock: ReturnType<typeof stubApi>) =>
  new URL(String(fetchMock.mock.calls.filter(([url]) => String(url).startsWith('/api/events')).at(-1)![0]), 'http://x')

describe('Events paging', () => {
  const many = (n: number, offset = 0) =>
    Array.from({ length: n }, (_, i) => event({ message: `event ${offset + i}` }))

  it('renders only the visible rows and loads the next page near the end', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events?limit=500&after=c1': page(many(10, 500)),
      '/api/events': page(many(500), 'c1'),
    })

    renderApp('/events')

    expect(await screen.findByText('event 0')).toBeInTheDocument()
    expect(screen.getAllByRole('row').length).toBeLessThan(100)
    expect(screen.getByRole('table')).toHaveAttribute('aria-rowcount', '-1')
    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('after='), expect.anything())

    const body = screen.getAllByRole('rowgroup')[1]
    body.scrollTop = 500 * 36 - 800
    fireEvent.scroll(body)

    expect(await screen.findByText('event 509')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=500&after=c1', expect.anything())
    expect(screen.getByRole('table')).toHaveAttribute('aria-rowcount', '511')
    expect(screen.getByText(/510 loaded\./)).toBeInTheDocument()
  })

  it('offers a retry when the next page fails', async () => {
    let fail = true
    stubApi({
      '/api/version': version,
      '/api/events?limit=500&after=c1': () => (fail ? new Response(null, { status: 500 }) : page(many(1, 9))()),
      '/api/events': page(many(5), 'c1'),
    })
    const user = userEvent.setup()

    renderApp('/events')

    expect(await screen.findByText('Couldn’t load more events.')).toBeInTheDocument()
    expect(screen.getByText('event 4')).toBeInTheDocument()
    fail = false
    await user.click(screen.getByRole('button', { name: 'Try again' }))
    expect(await screen.findByText('event 9')).toBeInTheDocument()
  })
})

describe('Events time range', () => {
  it('applies a relative preset through the URL and resolves it when searching', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': page([]) })
    const user = userEvent.setup()

    const { router } = renderApp('/events?filter=a')
    await screen.findByText('No events match this filter.')
    await user.click(screen.getByRole('button', { name: 'Time range: All time' }))
    await user.click(screen.getByRole('button', { name: 'Last hour' }))

    expect(await screen.findByText('No events match this filter in this time range.')).toBeInTheDocument()
    expect(router.state.location.search).toEqual({ filter: 'a', range: '1h' })
    const url = lastEventsUrl(fetchMock)
    expect(url.searchParams.get('filter')).toBe('a')
    expect(Date.parse(url.searchParams.get('to')!) - Date.parse(url.searchParams.get('from')!)).toBe(3_600_000)
    expect(screen.getByRole('button', { name: 'Time range: Last hour' })).toBeInTheDocument()
  })

  it('reads an absolute range from the URL', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': page([]) })

    renderApp('/events?from=2026-12-03T10:00:00.000Z&to=2026-12-03T11:00:00.000Z&range=1h')

    expect(await screen.findByText('No events in this time range.')).toBeInTheDocument()
    const url = lastEventsUrl(fetchMock)
    expect(url.searchParams.get('from')).toBe('2026-12-03T10:00:00.000Z')
    expect(url.searchParams.get('to')).toBe('2026-12-03T11:00:00.000Z')
    expect(screen.getByRole('button', { name: /^Time range: .+ → .+$/ })).toBeInTheDocument()
  })

  it.each(['?range=2h', '?from=yesterday', '?range=123'])('ignores an invalid %s', async (query) => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': page([]) })

    renderApp(`/events${query}`)

    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=500', expect.anything())
  })

  it('applies an absolute range and rejects an empty one', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': page([]) })
    const user = userEvent.setup()

    const { router } = renderApp('/events?range=15m')
    await screen.findByText('No events in this time range.')
    await user.click(screen.getByRole('button', { name: 'Time range: Last 15 minutes' }))
    const from = screen.getByLabelText('From')
    const to = screen.getByLabelText('To')
    expect(from).not.toHaveValue('')

    await user.clear(from)
    await user.type(from, '2026-12-03T12:00')
    await user.clear(to)
    await user.type(to, '2026-12-03T11:00')
    await user.click(screen.getByRole('button', { name: 'Apply range' }))
    expect(screen.getByRole('alert')).toHaveTextContent('Start must be before end.')

    await user.clear(to)
    await user.click(screen.getByRole('button', { name: 'Apply range' }))

    const expectedFrom = new Date('2026-12-03T12:00').toISOString()
    await waitFor(() => expect(router.state.location.search).toEqual({ from: expectedFrom }))
    expect(lastEventsUrl(fetchMock).searchParams.get('from')).toBe(expectedFrom)
    expect(lastEventsUrl(fetchMock).searchParams.has('to')).toBe(false)
    expect(screen.getByRole('button', { name: /^Time range: Since / })).toBeInTheDocument()
  })
})
