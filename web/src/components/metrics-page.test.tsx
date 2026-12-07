import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { AggregateResult, MetricInfo } from '@/lib/api'

// uPlot draws on a canvas jsdom doesn't have; count the charts instead.
const plots = vi.hoisted(() => [] as unknown[])
vi.mock('uplot', () => ({
  default: class {
    constructor(options: unknown) {
      plots.push(options)
    }
    setSize() {}
    destroy() {}
  },
}))

afterEach(() => {
  plots.length = 0
})

const requests: MetricInfo = {
  name: 'http.server.requests',
  type: 'sum',
  unit: '{request}',
  description: 'Requests served',
  temporality: 'Cumulative',
  monotonic: true,
  points: 120,
  lastSeen: '2026-12-03T12:00:00Z',
}
const latency: MetricInfo = { ...requests, name: 'http.server.request.duration', type: 'histogram', unit: 's', description: null, monotonic: true }
const memory: MetricInfo = { ...requests, name: 'process.memory.usage', type: 'gauge', unit: 'By', temporality: 'Unspecified', monotonic: false }

const series: AggregateResult = {
  columns: [
    { name: 'time(30s)', type: 'time', kind: 'group' },
    { name: 'rate(http.server.requests)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['2026-12-03T11:59:00+00:00', 2.5],
    ['2026-12-03T11:59:30+00:00', 3],
  ],
  truncated: false,
}

type QueryBody = { query: string; from?: string; to?: string; signals?: number[] }

function stubApi(
  query: (body: QueryBody) => Response = () => Response.json(series),
  metrics: MetricInfo[] = [latency, requests, memory],
  truncated = false,
) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/metrics?')) return Response.json({ metrics, truncated })
    if (url.startsWith('/api/metrics/attributes?')) return Response.json({ attributes: ['http.route', 'status code'], resource: ['host.name'] })
    if (url === '/api/query') return query(JSON.parse(String(init?.body)) as QueryBody)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const queries = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls.filter(([input]) => String(input) === '/api/query').map(([, init]) => JSON.parse(String(init?.body)) as QueryBody)

describe('Metrics page', () => {
  it('lists the metrics in the range with their type and unit', async () => {
    const fetchMock = stubApi()

    renderApp('/metrics')

    const list = await screen.findByRole('navigation', { name: 'Metrics' })
    const items = await within(list).findAllByRole('button')
    expect(items.map((b) => b.textContent)).toEqual([
      'http.server.request.durationhistogram · cumulatives',
      'http.server.requestssum · cumulative, monotonic{request}',
      'process.memory.usagegaugeBy',
    ])
    const url = new URL(String(fetchMock.mock.calls.find(([input]) => String(input).startsWith('/api/metrics?'))![0]), 'http://localhost')
    expect(url.searchParams.get('from')).not.toBeNull()
    expect(screen.getByText(/Pick a metric/)).toBeInTheDocument()

    await userEvent.setup().type(within(list).getByRole('searchbox', { name: 'Find a metric' }), 'memory')
    expect(within(list).getAllByRole('button').map((b) => b.textContent)).toEqual(['process.memory.usagegaugeBy'])
  })

  it('charts a picked metric with its default function and keeps the query in the URL', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/metrics')

    await user.click(await screen.findByRole('button', { name: /^http\.server\.requests/ }))

    await waitFor(() => expect(queries(fetchMock).at(-1)?.query).toBe('metric rate(http.server.requests) group by time(30s)'))
    expect(router.state.location.search).toMatchObject({ query: 'metric rate(http.server.requests) group by time(30s)', range: '1h' })
    await waitFor(() => expect(plots).toHaveLength(1))
    expect(screen.getByRole('button', { name: /^http\.server\.requests/ })).toHaveAttribute('aria-current', 'true')
    expect(screen.getByRole('textbox', { name: 'Metric query' })).toHaveValue('metric rate(http.server.requests) group by time(30s)')
  })

  it('builds the query from the function, group, step and filter', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp(`/metrics?query=${encodeURIComponent('metric rate(http.server.requests) group by time(30s)')}&range=1h`)

    const builder = await screen.findByRole('form', { name: 'Query builder' })
    expect(within(builder).getByRole('combobox', { name: 'Function' })).toHaveValue('rate')
    await user.selectOptions(within(builder).getByRole('combobox', { name: 'Function' }), 'increase')
    await waitFor(() => expect(router.state.location.search.query).toBe('metric increase(http.server.requests) group by time(30s)'))

    const groups = await screen.findByRole('combobox', { name: 'Group by' })
    await waitFor(() => expect(within(groups).getAllByRole('option').map((o) => o.textContent)).toEqual(['Nothing', '@Service', '@Environment', 'http.route', '`status code`', '@Resource.host.name']))
    await user.selectOptions(groups, '`status code`')
    await user.selectOptions(screen.getByRole('combobox', { name: 'Every' }), '5m')
    await user.type(screen.getByRole('textbox', { name: 'Where' }), "@Service = 'checkout'")
    await user.click(screen.getByRole('button', { name: 'Filter' }))

    const expected = "metric increase(http.server.requests) where @Service = 'checkout' group by time(5m), `status code`"
    await waitFor(() => expect(router.state.location.search.query).toBe(expected))
    await waitFor(() => expect(queries(fetchMock).at(-1)?.query).toBe(expected))
  })

  it('offers percentiles for histograms', async () => {
    stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/metrics')

    await user.click(await screen.findByRole('button', { name: /^http\.server\.request\.duration/ }))
    const percentile = await screen.findByRole('combobox', { name: 'Percentile' })
    expect(percentile).toHaveValue('95')
    await user.selectOptions(percentile, '99')
    await waitFor(() => expect(router.state.location.search.query).toBe('metric percentile(http.server.request.duration, 99) group by time(30s)'))

    await user.selectOptions(screen.getByRole('combobox', { name: 'Function' }), 'avg')
    await waitFor(() => expect(router.state.location.search.query).toBe('metric avg(http.server.request.duration) group by time(30s)'))
    expect(screen.queryByRole('combobox', { name: 'Percentile' })).not.toBeInTheDocument()
  })

  it('runs a query typed by hand and shows where it is invalid', async () => {
    stubApi((body) =>
      body.query.includes('where (')
        ? Response.json({ errors: { query: ["Expected a value after 'where'."] }, position: 37, length: 1 }, { status: 400 })
        : Response.json(series),
    )
    const user = userEvent.setup()
    renderApp('/metrics')

    const box = await screen.findByRole('textbox', { name: 'Metric query' })
    await user.type(box, 'metric last(process.memory.usage) where (')
    await user.click(screen.getByRole('button', { name: 'Run' }))

    expect(await screen.findByRole('alert')).toHaveTextContent("Expected a value after 'where'. (at character 38)")
    // Not one the builder can edit.
    expect(screen.queryByRole('form', { name: 'Query builder' })).not.toBeInTheDocument()
  })

  it('builds for the type seen last when a name has several, and says when the list is cut short', async () => {
    // Sent as a gauge earlier, as a histogram since: the histogram's functions apply.
    const earlier: MetricInfo = { ...latency, type: 'gauge', temporality: 'Unspecified', lastSeen: '2026-12-03T11:00:00Z' }
    stubApi(undefined, [earlier, latency], true)

    renderApp(`/metrics?query=${encodeURIComponent('metric percentile(http.server.request.duration, 95) group by time(30s)')}&range=1h`)

    expect(await screen.findByRole('combobox', { name: 'Percentile' })).toHaveValue('95')
    expect(screen.getByText(/Only the first 2 metrics are listed/)).toBeInTheDocument()
  })

  it('says when there are no metrics yet', async () => {
    stubApi(undefined, [])

    renderApp('/metrics')

    expect(await screen.findByText(/No metrics in this time range/)).toHaveTextContent('POST /v1/metrics')
  })
})
