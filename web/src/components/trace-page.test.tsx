import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { LogEvent, Span } from '@/lib/api'
import { buildWaterfall, epochMicros, formatDuration, logsBySpan, logsFilter, logsWindow } from '@/lib/trace'

const traceId = '4bf92f3577b34da6a3ce929d0e0e4736'

function span(overrides: Partial<Span>): Span {
  return {
    traceId,
    spanId: '0000000000000001',
    parentSpanId: null,
    name: 'op',
    kind: 'Internal',
    start: '2026-12-03T12:00:00Z',
    durationNs: 1_000_000,
    status: 'Unset',
    statusMessage: null,
    ingestedAt: '2026-12-03T12:00:01Z',
    service: 'checkout',
    environment: null,
    attributes: {},
    events: [],
    links: [],
    resource: {},
    apiKeyId: null,
    ...overrides,
  }
}

const spans: Span[] = [
  span({ spanId: 'a', name: 'GET /orders/{id}', kind: 'Server', durationNs: 250_000_000, attributes: { 'http.route': '/orders/{id}' } }),
  span({
    spanId: 'c',
    parentSpanId: 'a',
    name: 'charge card',
    service: 'payments',
    start: '2026-12-03T12:00:00.100Z',
    durationNs: 100_000_000,
    status: 'Error',
    statusMessage: 'card declined',
    events: [
      {
        name: 'exception',
        timestamp: '2026-12-03T12:00:00.150Z',
        attributes: { 'exception.type': 'CardDeclinedException', 'exception.stacktrace': 'at Charge()\nat Main()' },
      },
    ],
  }),
  span({ spanId: 'b', parentSpanId: 'a', name: 'SELECT orders', kind: 'Client', start: '2026-12-03T12:00:00.010Z', durationNs: 50_000_000 }),
  span({ spanId: 'd', parentSpanId: 'b', name: 'connect', start: '2026-12-03T12:00:00.011Z', durationNs: 2_500 }),
]

function log(overrides: Partial<LogEvent>): LogEvent {
  return {
    id: crypto.randomUUID(),
    timestamp: '2026-12-03T12:00:00Z',
    ingestedAt: '2026-12-03T12:00:01Z',
    level: 'Information',
    messageTemplate: '',
    message: '',
    templateHash: 0,
    exception: null,
    service: 'checkout',
    environment: null,
    traceId,
    spanId: null,
    attributes: {},
    resource: {},
    apiKeyId: null,
    ...overrides,
  }
}

// Newest first, as the server returns them.
const logs: LogEvent[] = [
  log({ spanId: 'c', timestamp: '2026-12-03T12:00:00.180Z', level: 'Error', message: 'Card declined for order 42' }),
  log({ spanId: 'c', timestamp: '2026-12-03T12:00:00.120Z', message: 'Charging card' }),
  log({ spanId: 'b', timestamp: '2026-12-03T12:00:00.020Z', message: 'Query took 40 ms' }),
  log({ timestamp: '2026-12-03T12:00:00.001Z', message: 'No span' }),
]

function stubApi(trace: () => Response, events: () => Response = () => Response.json({ events: [], next: null })) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/traces/')) return trace()
    if (url.startsWith('/api/events?')) return events()
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('Trace page', () => {
  it('shows the spans as a waterfall in tree order with timing, and the selected span’s details', async () => {
    const fetchMock = stubApi(() => Response.json({ traceId, spans, truncated: false }))
    const user = userEvent.setup()

    renderApp(`/traces/${traceId}`)

    const list = await screen.findByRole('list', { name: 'Spans' })
    const rows = within(list).getAllByRole('button')
    expect(rows.map((row) => row.getAttribute('aria-label'))).toEqual([
      'GET /orders/{id}, checkout, 250 ms',
      'SELECT orders, checkout, 50.0 ms',
      'connect, checkout, 2.50 µs',
      'charge card, payments, 100 ms, error',
    ])
    expect(fetchMock).toHaveBeenCalledWith(`/api/traces/${traceId}`, expect.anything())
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('checkout: GET /orders/{id}')
    expect(within(screen.getByRole('list', { name: 'Services' })).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'checkout',
      'payments',
    ])

    // The root is selected first; its details show its attributes.
    const details = screen.getByRole('complementary', { name: 'Span details' })
    expect(rows[0]).toHaveAttribute('aria-pressed', 'true')
    expect(within(details).getByText('/orders/{id}')).toBeInTheDocument()

    await user.click(rows[3])

    expect(rows[3]).toHaveAttribute('aria-pressed', 'true')
    expect(within(details).getByRole('heading', { name: 'charge card' })).toBeInTheDocument()
    expect(within(details).getByText('card declined')).toBeInTheDocument()
    expect(within(details).getByText('exception')).toBeInTheDocument()
    expect(within(details).getByText('+50.0 ms')).toBeInTheDocument()
    expect(within(details).getByText(/at Charge\(\)\s+at Main\(\)/)).toBeInTheDocument()
  })

  it('counts each span’s logs, lists them in the span’s details and links to them in Events over the trace’s time', async () => {
    const fetchMock = stubApi(
      () => Response.json({ traceId, spans, truncated: false }),
      () => Response.json({ events: logs, next: null }),
    )
    const user = userEvent.setup()
    const window = { from: '2026-12-03T11:55:00.000Z', to: '2026-12-03T12:05:00.250Z' }

    const { router } = renderApp(`/traces/${traceId}`)

    const list = await screen.findByRole('list', { name: 'Spans' })
    await within(list).findByRole('button', { name: /^charge card, .*, 2 logs$/ })
    expect(within(list).getAllByRole('button').map((row) => row.getAttribute('aria-label'))).toEqual([
      'GET /orders/{id}, checkout, 250 ms',
      'SELECT orders, checkout, 50.0 ms, 1 log',
      'connect, checkout, 2.50 µs',
      'charge card, payments, 100 ms, error, 2 logs',
    ])
    // One search for the whole trace, bounded by its time plus the margin.
    const searches = fetchMock.mock.calls.map(([input]) => String(input)).filter((url) => url.startsWith('/api/events?'))
    expect(searches).toHaveLength(1)
    const params = new URL(searches[0], 'http://x').searchParams
    expect(Object.fromEntries(params)).toMatchObject({ filter: `@TraceId = '${traceId}'`, ...window })
    const header = screen.getByRole('heading', { level: 1 }).closest('header')!
    expect(within(header).getByText('Logs').nextElementSibling).toHaveTextContent('4 · View in Events')

    await user.click(within(list).getByRole('button', { name: /^charge card/ }))
    const spanLogs = screen.getByRole('region', { name: 'Span logs' })
    const entries = within(spanLogs).getAllByRole('listitem')
    expect(entries.map((li) => li.textContent)).toEqual(['+20.0 msInformationCharging card', '+80.0 msErrorCard declined for order 42'])

    await user.click(within(entries[1]).getByRole('link'))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({
      filter: `@TraceId = '${traceId}' and @SpanId = 'c'`,
      ...window,
      event: logs[0].id,
    })
  })

  it('links to all of the trace’s logs in Events', async () => {
    stubApi(() => Response.json({ traceId, spans, truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp(`/traces/${traceId}`)

    const header = (await screen.findByRole('heading', { level: 1 })).closest('header')!
    await user.click(within(header).getByRole('link', { name: 'View in Events' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({
      filter: `@TraceId = '${traceId}'`,
      from: '2026-12-03T11:55:00.000Z',
      to: '2026-12-03T12:05:00.250Z',
    })
  })

  it('links a slow span to its service’s profiles while it ran, and not a fast one', async () => {
    const slow = span({ spanId: '00f067aa0ba902b7', name: 'render', start: '2026-12-03T12:00:00.000250Z', durationNs: 40_000_000 })
    const fast = span({ spanId: '00f067aa0ba902b8', parentSpanId: slow.spanId, name: 'cache get', durationNs: 2_000_000 })
    stubApi(() => Response.json({ traceId, spans: [slow, fast], truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp(`/traces/${traceId}`)

    const details = await screen.findByRole('complementary', { name: 'Span details' })
    await user.click(within(screen.getByRole('list', { name: 'Spans' })).getByRole('button', { name: /^cache get/ }))
    expect(within(details).queryByRole('link', { name: 'View profile' })).not.toBeInTheDocument()
    await user.click(within(screen.getByRole('list', { name: 'Spans' })).getByRole('button', { name: /^render/ }))
    await user.click(within(details).getByRole('link', { name: 'View profile' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/profiles'))
    expect(router.state.location.search).toMatchObject({
      service: 'checkout',
      traceId,
      spanId: '00f067aa0ba902b7',
      from: '2026-12-03T12:00:00.000Z',
      to: '2026-12-03T12:00:00.041Z',
    })
  })

  it('shows the server’s reason when loading the trace hits a limit', async () => {
    stubApi(() => Response.json({ title: 'Query timed out', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.', code: 'query_timeout' }, { status: 503 }))

    renderApp(`/traces/${traceId}`)

    expect(await screen.findByRole('alert')).toHaveTextContent('The query ran longer than 30 seconds and was stopped.')
  })

  it('says when the trace is unknown and offers its logs', async () => {
    stubApi(() => new Response(null, { status: 404 }))

    renderApp(`/traces/${traceId}`)

    expect(await screen.findByRole('heading', { name: 'Trace not found' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Find this trace’s logs' })).toBeInTheDocument()
  })

  it('says the same for a trace with no spans instead of failing to draw it', async () => {
    stubApi(() => Response.json({ traceId, spans: [], truncated: false }))

    renderApp(`/traces/${traceId}`)

    expect(await screen.findByRole('heading', { name: 'Trace not found' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Find this trace’s logs' })).toBeInTheDocument()
  })

  it('shows a failed reload of an empty trace as an error, not as "not found"', async () => {
    let answer = () => Response.json({ traceId, spans: [], truncated: false })
    stubApi(() => answer())
    const { queryClient } = renderApp(`/traces/${traceId}`)
    await screen.findByRole('heading', { name: 'Trace not found' })

    answer = () => Response.json({ title: 'Storage unavailable', detail: 'The store is not answering.' }, { status: 503 })
    await queryClient.refetchQueries({ queryKey: ['traces', traceId] })

    expect(await screen.findByRole('heading', { name: 'Couldn’t load the trace' })).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Trace not found' })).not.toBeInTheDocument()
  })

  it('rejects a malformed id without asking the server', async () => {
    const fetchMock = stubApi(() => Response.json({}))

    renderApp('/traces/not-a-trace')

    expect(await screen.findByRole('heading', { name: 'Not a trace id' })).toBeInTheDocument()
    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/api/traces/'), expect.anything())
  })
})

describe('buildWaterfall', () => {
  it('shows spans whose parent is missing as roots and measures the trace end to end', () => {
    const waterfall = buildWaterfall([
      span({ spanId: 'x', parentSpanId: 'gone', start: '2026-12-03T12:00:00.000500Z', durationNs: 1_000 }),
      span({ spanId: 'y', start: '2026-12-03T12:00:00Z', durationNs: 2_000_000 }),
    ])

    expect(waterfall.rows.map((row) => [row.span.spanId, row.depth, row.offsetUs])).toEqual([
      ['y', 0, 0],
      ['x', 0, 500],
    ])
    expect(waterfall.totalUs).toBe(2_000)
  })

  it('groups logs by span, oldest first, and bounds their search by the trace’s time plus a margin', () => {
    const bySpan = logsBySpan(logs)
    expect([...bySpan.keys()]).toEqual(['b', 'c'])
    expect(bySpan.get('c')!.map((event) => event.message)).toEqual(['Charging card', 'Card declined for order 42'])
    expect(logsWindow({ startUs: epochMicros('2026-12-03T12:00:00.0005Z'), totalUs: 1 })).toEqual({
      from: '2026-12-03T11:55:00.000Z',
      to: '2026-12-03T12:05:00.001Z',
    })
    expect(logsFilter(traceId, 'c')).toBe(`@TraceId = '${traceId}' and @SpanId = 'c'`)
  })

  it('keeps sub-millisecond precision and formats durations compactly', () => {
    expect(epochMicros('2026-12-03T12:00:00.1234567+00:00') - epochMicros('2026-12-03T12:00:00Z')).toBe(123_456)
    expect([850, 12_345, 250_000_000, 1_250_000_000].map(formatDuration)).toEqual(['850 ns', '12.3 µs', '250 ms', '1.25 s'])
  })
})
