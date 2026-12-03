import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { Span } from '@/lib/api'
import { buildWaterfall, epochMicros, formatDuration } from '@/lib/trace'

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

function stubApi(trace: () => Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/traces/')) return trace()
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

  it('says when the trace is unknown', async () => {
    stubApi(() => new Response(null, { status: 404 }))

    renderApp(`/traces/${traceId}`)

    expect(await screen.findByRole('heading', { name: 'Trace not found' })).toBeInTheDocument()
  })

  it('rejects a malformed id without asking the server', async () => {
    const fetchMock = stubApi(() => Response.json({}))

    renderApp('/traces/not-a-trace')

    expect(await screen.findByRole('heading', { name: 'Not a trace id' })).toBeInTheDocument()
    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/api/traces/'), expect.anything())
  })

  it('opens a trace by id from the Traces page', async () => {
    stubApi(() => Response.json({ traceId, spans, truncated: false }))
    const user = userEvent.setup()
    const { router } = renderApp('/traces')

    await user.type(await screen.findByRole('textbox', { name: 'Trace ID' }), 'nope{Enter}')
    expect(screen.getByRole('alert')).toHaveTextContent('32 hexadecimal digits')

    await user.clear(screen.getByRole('textbox', { name: 'Trace ID' }))
    await user.type(screen.getByRole('textbox', { name: 'Trace ID' }), `${traceId.toUpperCase()}{Enter}`)

    await waitFor(() => expect(router.state.location.pathname).toBe(`/traces/${traceId}`))
    expect(await screen.findByRole('list', { name: 'Spans' })).toBeInTheDocument()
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

  it('keeps sub-millisecond precision and formats durations compactly', () => {
    expect(epochMicros('2026-12-03T12:00:00.1234567+00:00') - epochMicros('2026-12-03T12:00:00Z')).toBe(123_456)
    expect([850, 12_345, 250_000_000, 1_250_000_000].map(formatDuration)).toEqual(['850 ns', '12.3 µs', '250 ms', '1.25 s'])
  })
})
