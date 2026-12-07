import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import type { Options } from 'uplot'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { PerformanceRow, RequestStats, ServiceLatency, ServiceOperations, ServicePerformance, ServiceSeries } from '@/lib/api'

// uPlot draws on a canvas jsdom doesn't have; record what the charts are given instead.
const plots = vi.hoisted(() => [] as { options: Options; data: (number | null)[][] }[])
vi.mock('uplot', () => ({
  default: class {
    constructor(options: Options, data: (number | null)[][]) {
      plots.push({ options, data })
    }
    setSize() {}
    destroy() {}
  },
}))

const from = '2026-12-03T12:00:00Z'
const to = '2026-12-03T13:00:00Z'
const previousFrom = '2026-12-03T11:00:00Z'

const stats = (requests: number, errors: number, p95Ns: number | null): RequestStats => ({
  requests,
  rate: requests / 3600,
  errors,
  errorRate: requests ? errors / requests : null,
  p50Ns: p95Ns === null ? null : p95Ns / 2,
  p95Ns,
  p99Ns: p95Ns === null ? null : p95Ns * 2,
})

const services: ServicePerformance = {
  from,
  to,
  previousFrom,
  truncated: false,
  services: [
    { name: 'checkout', current: stats(7200, 72, 180e6), previous: stats(3600, 0, 120e6) },
    { name: null, current: stats(10, 0, 1e6), previous: stats(0, 0, null) },
    { name: 'legacy', current: stats(0, 0, null), previous: stats(5, 1, 7e6) },
    { name: '', current: stats(2, 0, 1e6), previous: stats(0, 0, null) },
    { name: 'team/api', current: stats(1, 0, 1e6), previous: stats(0, 0, null) },
  ],
}

const operations: ServiceOperations = {
  from,
  to,
  previousFrom,
  service: 'checkout',
  truncated: false,
  total: { name: 'checkout', current: stats(7200, 72, 180e6), previous: stats(3600, 0, 120e6) },
  selected: null,
  operations: [
    { name: 'GET /orders/{id}', current: stats(7000, 70, 150e6), previous: stats(3500, 0, 100e6) },
    { name: 'POST /pay', current: stats(200, 2, 900e6), previous: stats(100, 0, 800e6) },
  ],
}

// An operation past the ones listed.
const hidden: PerformanceRow = { name: 'GET /rare', current: stats(3, 1, 4_200e6), previous: stats(0, 0, null) }

const latency: ServiceLatency = {
  from,
  to,
  previousFrom,
  service: 'checkout',
  operation: null,
  buckets: [
    { minNs: 10_000_000, maxNs: 20_000_000, current: 100, previous: 50 },
    { minNs: 20_000_000, maxNs: 50_000_000, current: 0, previous: 10 },
    { minNs: 50_000_000, maxNs: 100_000_000, current: 7, previous: 0 },
  ],
}

const series: ServiceSeries = {
  from,
  to,
  stepSeconds: 60,
  service: 'checkout',
  operation: null,
  points: [{ start: '2026-12-03T12:01:00Z', stats: stats(120, 6, 40e6) }],
}

const later = (time: string, minutes: number) => (minutes ? new Date(Date.parse(time) + minutes * 60_000).toISOString() : time)

/** With `moving`, each read of the operations list without a range reads a minute later (a relative range moving on). */
function stubApi({ moving = false } = {}) {
  let reads = 0
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname === '/api/auth/state') return signedIn()
    if (url.pathname === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.pathname === '/api/traces/services') return Response.json(services)
    if (url.pathname.endsWith('/operations')) {
      // The asked-for operation's numbers, listed or not.
      const operation = url.searchParams.get('operation')
      const shift = moving && !url.searchParams.has('from') ? reads++ : 0
      return Response.json({
        ...operations,
        from: later(from, shift),
        to: later(to, shift),
        previousFrom: later(previousFrom, shift),
        selected: operation === null ? null : ([...operations.operations, hidden].find((o) => o.name === operation) ?? null),
      })
    }
    if (url.pathname.endsWith('/latency')) return Response.json({ ...latency, operation: url.searchParams.get('operation') })
    if (url.pathname.endsWith('/series')) return Response.json(series)
    if (url.pathname === '/api/traces') return Response.json({ traces: [], truncated: false })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const requested = (fetchMock: ReturnType<typeof stubApi>, suffix: string) =>
  fetchMock.mock.calls
    .map(([input]) => new URL(String(input), 'http://localhost'))
    .filter((u) => u.pathname.endsWith(suffix))

describe('Services page', () => {
  it('lists services with their change since the previous period, for the range the server picks', async () => {
    const fetchMock = stubApi()

    renderApp('/services')

    const table = await screen.findByRole('table', { name: 'Services' })
    const rows = within(table).getAllByRole('row')
    const cells = (row: HTMLElement) => within(row).getAllByRole('cell').map((c) => c.firstElementChild?.textContent ?? c.textContent)
    expect(cells(rows[1])).toEqual(['checkout', '7,200', '2.00/s', '72', '1.0%', '90.0 ms', '180 ms', '360 ms'])
    expect(within(rows[1]).getAllByText(/^(\+100%|new|\+50%)$/).map((t) => t.textContent)).toEqual(['+100%', '+100%', 'new', 'new', '+50%', '+50%', '+50%'])
    // Spans without a service aren't a page of their own.
    expect(within(rows[2]).getByText('unknown')).toBeInTheDocument()
    expect(within(rows[2]).queryByRole('link')).toBeNull()
    expect(cells(rows[3]).slice(0, 2)).toEqual(['legacy', '0'])
    expect(within(rows[3]).getAllByText('−100%')).toHaveLength(3)
    // Worse latency is marked, with the previous value for screen readers.
    expect(within(rows[1]).getAllByText('+50%')[0].parentElement).toHaveClass('text-destructive')
    expect(rows[1]).toHaveTextContent('since the previous period (120 ms)')

    const url = requested(fetchMock, '/api/traces/services').at(-1)!
    expect([url.searchParams.has('from'), url.searchParams.get('sort')]).toEqual([false, 'requests'])
    expect(screen.getByRole('button', { name: 'Time range: Last hour' })).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Main' })).toHaveTextContent('Services')
  })

  it('sorts on the server, and opens a service in the range read', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/services')
    const table = await screen.findByRole('table', { name: 'Services' })

    await user.click(within(table).getByRole('button', { name: 'p95' }))
    await waitFor(() => expect(requested(fetchMock, '/api/traces/services').at(-1)!.searchParams.get('sort')).toBe('p95'))
    expect(router.state.location.search).toMatchObject({ sort: 'p95' })

    await user.click(within(await screen.findByRole('table', { name: 'Services' })).getByRole('link', { name: 'checkout' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/services/checkout'))
    expect(router.state.location.search).toMatchObject({ from, to })
  })

  it('links a service with a slash in its name to its own page, and an empty name to none', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/services')
    const rows = within(await screen.findByRole('table', { name: 'Services' })).getAllByRole('row')

    expect(within(rows[4]).getByText('(empty)')).toBeInTheDocument()
    expect(within(rows[4]).queryByRole('link')).toBeNull()

    // The '/' escaped in the path, read back by the page, and escaped again to the server.
    const link = within(rows[5]).getByRole('link', { name: 'team/api' })
    expect(link.getAttribute('href')).toMatch(/^\/services\/team%2Fapi(\?|$)/)
    await user.click(link)
    await waitFor(() => expect(router.state.location.pathname).toBe('/services/team%2Fapi'))
    expect(await screen.findByRole('heading', { name: 'team/api' })).toBeInTheDocument()
    await waitFor(() => expect(requested(fetchMock, '/operations').at(-1)?.pathname).toBe('/api/traces/services/team%2Fapi/operations'))
  })
})

describe('Service page', () => {
  it('refreshes every panel, also on a fixed range', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    renderApp(`/services/checkout?from=${from}&to=${to}`)
    await screen.findByRole('region', { name: 'Latency histogram' })
    const counts = () => ['/operations', '/latency', '/series'].map((suffix) => requested(fetchMock, suffix).length)
    await waitFor(() => expect(counts()).toEqual([1, 1, 1]))

    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    // The charts and histogram are read again although their range (and so their keys) didn't change.
    await waitFor(() => expect(counts()).toEqual([2, 2, 2]))
    expect(await screen.findByRole('region', { name: 'Latency histogram' })).toBeInTheDocument()
  })

  it('refreshes a relative range over the new window only', async () => {
    const fetchMock = stubApi({ moving: true })
    const user = userEvent.setup()
    renderApp('/services/checkout?operation=GET%20%2Frare')
    await screen.findByRole('region', { name: 'Latency histogram' })
    const panels = ['/latency', '/series']
    const ends = (suffix: string) => requested(fetchMock, suffix).map((u) => Date.parse(u.searchParams.get('to')!))
    const selected = () => requested(fetchMock, '/operations').filter((u) => u.searchParams.has('operation'))
    await waitFor(() => expect([...panels.map((p) => ends(p)), selected().map((u) => Date.parse(u.searchParams.get('to')!))]).toEqual([[Date.parse(to)], [Date.parse(to)], [Date.parse(to)]]))

    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    // The list reads the window as it is now; the panels and the unlisted operation's numbers read that window, and not the old one again.
    const next = Date.parse(later(to, 1))
    await waitFor(() => expect(panels.map((p) => ends(p))).toEqual([[Date.parse(to), next], [Date.parse(to), next]]))
    await waitFor(() => expect(selected().map((u) => Date.parse(u.searchParams.get('to')!))).toEqual([Date.parse(to), next]))
    expect(requested(fetchMock, '/operations').filter((u) => !u.searchParams.has('operation'))).toHaveLength(2)
    expect(await screen.findByText('1 error')).toBeInTheDocument()
  })

  it('shows the numbers of an operation past the ones listed', async () => {
    const fetchMock = stubApi()
    renderApp(`/services/checkout?operation=${encodeURIComponent('GET /rare')}`)

    expect(await screen.findByText('1 error')).toBeInTheDocument()
    expect(screen.queryByText(/^No numbers/)).toBeNull()
    // The list is read without it; its own numbers on their own, over the range the list read.
    const [list, ...rest] = requested(fetchMock, '/operations')
    expect(list.searchParams.has('operation')).toBe(false)
    expect(rest).toHaveLength(1)
    expect(rest[0].searchParams.get('operation')).toBe('GET /rare')
    expect(rest[0].searchParams.get('limit')).toBe('1')
    expect(Date.parse(rest[0].searchParams.get('to')!)).toBe(Date.parse(to))
  })

  it('reads a blank operation as every operation', async () => {
    const fetchMock = stubApi()
    const { router } = renderApp('/services/checkout?operation=')

    expect(await screen.findByRole('table', { name: 'Operations' })).toBeInTheDocument()
    expect(router.state.location.search.operation).toBeUndefined()
    expect(requested(fetchMock, '/operations').at(-1)!.searchParams.has('operation')).toBe(false)
    expect(screen.queryByRole('button', { name: 'Show all operations' })).toBeNull()
  })

  it('shows the numbers, charts, histogram and operations over the range the operations list read', async () => {
    plots.length = 0
    const fetchMock = stubApi()

    renderApp('/services/checkout')

    expect(await screen.findByRole('heading', { name: 'checkout' })).toBeInTheDocument()
    const ops = await screen.findByRole('table', { name: 'Operations' })
    expect(within(ops).getAllByRole('row')[1]).toHaveTextContent('GET /orders/{id}7,000')
    // The charts and histogram read the range the server picked for the list.
    expect(await screen.findByRole('region', { name: 'Latency histogram' })).toBeInTheDocument()
    for (const suffix of ['/latency', '/series']) {
      const url = requested(fetchMock, suffix).at(-1)!
      expect([url.searchParams.get('from'), url.searchParams.get('to')].map((t) => Date.parse(t!))).toEqual([Date.parse(from), Date.parse(to)])
    }
    await waitFor(() => expect(plots).toHaveLength(3))
    // A step without requests is a zero rate and a gap in latency.
    expect(plots[0].data[1].slice(0, 3)).toEqual([0, 120 / 3600, 0])
    expect(plots[2].data[1].slice(0, 2)).toEqual([null, 20])
  })

  it('links a latency bucket to its traces, slowest first', async () => {
    stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/services/checkout')

    await user.click(await screen.findByRole('link', { name: /^10 ms – 20 ms: 100 requests, 50 in the previous period/ }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    expect(router.state.location.search).toMatchObject({
      filter: "@Service = 'checkout' and @Duration >= 10 and @Duration < 20",
      sort: 'duration',
      from,
      to,
    })
  })

  it('narrows to an operation, and orders the operations slowest first', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/services/checkout')
    const ops = await screen.findByRole('table', { name: 'Operations' })

    await user.click(within(ops).getByRole('button', { name: 'POST /pay' }))
    await waitFor(() => expect(router.state.location.search).toMatchObject({ operation: 'POST /pay' }))
    await waitFor(() => expect(requested(fetchMock, '/latency').at(-1)!.searchParams.get('operation')).toBe('POST /pay'))
    await waitFor(() => expect(requested(fetchMock, '/series').at(-1)!.searchParams.get('operation')).toBe('POST /pay'))
    // A listed operation: its row has its numbers, so the list isn't read again (nor its numbers on their own).
    expect(requested(fetchMock, '/operations')).toHaveLength(1)
    const bucket = await screen.findByRole('link', { name: /^10 ms – 20 ms/ })
    expect(new URL(bucket.getAttribute('href')!, 'http://localhost').searchParams.get('filter')).toBe(
      "@Service = 'checkout' and @Name = 'POST /pay' and @Duration >= 10 and @Duration < 20",
    )
    // The tiles show the operation's numbers (its p95, also in its row).
    expect(screen.getAllByText('900 ms')).toHaveLength(2)

    await user.click(screen.getByRole('button', { name: 'Slowest' }))
    await waitFor(() => expect(requested(fetchMock, '/operations').at(-1)!.searchParams.get('sort')).toBe('p95'))
    expect(screen.getByRole('button', { name: 'Slowest' })).toHaveAttribute('aria-pressed', 'true')

    await user.click(screen.getByRole('button', { name: 'Show all operations' }))
    await waitFor(() => expect(router.state.location.search.operation).toBeUndefined())
  })
})
