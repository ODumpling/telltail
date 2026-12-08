import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { AggregateResult, Dashboard, DashboardPanel } from '@/lib/api'

type Chart = { over: HTMLElement; cursor: { idx: number | null; top: number | null } }

// uPlot draws on a canvas jsdom doesn't have: a stand-in with its overlay (the plot area that takes clicks), its cursor
// and a y scale where a value v is drawn at 100 - v px.
const charts = vi.hoisted(() => [] as Chart[])
vi.mock('uplot', () => ({
  default: class {
    over: HTMLElement
    cursor: Chart['cursor'] = { idx: null, top: null }
    series: { show: boolean }[]
    data: unknown[][]
    constructor(options: { series: unknown[] }, data: unknown[][], element: HTMLElement) {
      this.over = element.appendChild(document.createElement('div'))
      this.over.className = 'u-over'
      this.series = options.series.map(() => ({ show: true }))
      this.data = data
      charts.push(this)
    }
    valToPos(value: number) {
      return 100 - value
    }
    setSize() {}
    destroy() {}
  },
}))

afterEach(() => {
  charts.length = 0
})

const t0 = '2026-12-03T10:00:00+00:00'
const t1 = '2026-12-03T10:05:00+00:00'
const range = 'from=2026-12-03T10:00:00.000Z&to=2026-12-03T10:07:00.000Z'

const results: Record<string, AggregateResult> = {
  "select count(*) where @Level = 'Error' group by time(5m), @Service": {
    columns: [
      { name: 'time(5m)', type: 'time', kind: 'group' },
      { name: '@Service', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      [t0, 'api', 2],
      [t0, 'web', 30],
      [t1, 'api', 3],
    ],
    truncated: false,
    drilldown: { where: "@Level = 'Error'", keys: [null, '@Service', null], bucket: 300_000 },
  },
  'select count(*) group by @Service, Status': {
    columns: [
      { name: '@Service', type: 'string', kind: 'group' },
      { name: 'Status', type: 'json', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      ["it's", 500, 7],
      [null, '500', 3],
    ],
    truncated: false,
    drilldown: { where: null, keys: ['@Service', 'Status', null], bucket: null },
  },
  'select count(*) group by Route': {
    columns: [
      { name: 'Route', type: 'json', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      ['/a', 4],
      [{ o: 1 }, 2],
    ],
    truncated: false,
    drilldown: { where: null, keys: ['Route', null], bucket: null },
  },
  "select count(*) where @Level = 'Error'": {
    columns: [{ name: 'count(*)', type: 'number', kind: 'aggregate' }],
    rows: [[12]],
    truncated: false,
    drilldown: { where: "@Level = 'Error'", keys: [null], bucket: null },
  },
  'select count(*) group by time(5m), Elapsed - Elapsed % 100': {
    columns: [
      { name: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'Elapsed - (Elapsed % 100)', type: 'number', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      [t0, 100, 2],
      [t1, null, 1],
    ],
    truncated: false,
    drilldown: { where: null, keys: [null, '(Elapsed - (Elapsed % 100))', null], bucket: 300_000 },
  },
  'metric rate(requests) group by time(5m), host': {
    columns: [
      { name: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'host', type: 'string', kind: 'group' },
      { name: 'rate(requests)', type: 'number', kind: 'aggregate' },
    ],
    rows: [[t0, 'h1', 4]],
    truncated: false,
    drilldown: { where: null, keys: [null, 'host', null], bucket: 300_000, metric: 'metric rate(requests)', groupBy: 'time(5m), host' },
  },
}

const panel = (title: string, query: string, visualization: DashboardPanel['visualization']): DashboardPanel => ({
  title,
  query,
  visualization,
  width: 6,
  height: 2,
})

function show(...panels: DashboardPanel[]) {
  const dashboard: Dashboard = {
    id: 7,
    title: 'Drilldowns',
    timeRange: '1h',
    refreshInterval: null,
    panels,
    createdAt: t0,
    updatedAt: t0,
    version: 1,
  }
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input)
      if (url === '/api/auth/state') return signedInAs('Viewer')
      if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
      if (url === '/api/dashboards/7') return Response.json(dashboard)
      // Signal 4 exists, so Events keeps it in the URL.
      if (url === '/api/signals') return Response.json([{ id: 4, title: 'Errors', filter: "@Level = 'Error'", group: null, createdAt: t0, updatedAt: t0 }])
      if (url === '/api/query') {
        const { query } = JSON.parse(String(init?.body)) as { query: string }
        return Response.json(results[query])
      }
      if (url.startsWith('/api/')) return Response.json(url.startsWith('/api/events') ? { events: [], next: null } : [])
      return new Response(null, { status: 404 })
    }),
  )
  return renderApp(`/dashboards/7?${range}&signals=4`)
}

const bounds = { from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:07:00.000Z' }

describe('Dashboard drilldowns', () => {
  it('opens a chart point’s events: its bucket, and the line nearest the pointer', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    const chart = await screen.findByRole('img', { name: 'Chart: Errors' })
    expect(chart).toHaveAttribute('title', 'Click a point to view its events')
    await waitFor(() => expect(charts).toHaveLength(1))

    // The bucket at 10:00, 1px from web's point (30, drawn at 70px).
    charts[0].cursor = { idx: 0, top: 71 }
    fireEvent.click(charts[0].over)

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({
      filter: "@Level = 'Error' and @Service = 'web'",
      signals: 4,
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:05:00.000Z',
    })
  })

  it('opens the whole bucket away from every line, within the range shown', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))

    // The bucket at 10:05, which the range ends inside (10:07).
    charts[0].cursor = { idx: 1, top: 10 }
    fireEvent.click(charts[0].over)

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "@Level = 'Error'", signals: 4, from: '2026-12-03T10:05:00.000Z', to: '2026-12-03T10:07:00.000Z' })
  })

  it('links each table row to its group’s events, quoting text, typing numbers and filtering no value as null', async () => {
    const actor = userEvent.setup()
    const { router } = show(panel('By service', 'select count(*) group by @Service, Status', 'table'))
    const table = await screen.findByRole('table', { name: 'By service' })

    const first = within(table).getByRole('link', { name: "it's · 500: View events" })
    expect(decodeURIComponent(first.getAttribute('href')!.replaceAll('+', ' '))).toContain("filter=@Service = 'it''s' and Status = 500")
    expect(within(table).getByRole('link', { name: '(none) · 500: View events' })).toBeInTheDocument()

    // A click anywhere on the row follows it.
    await actor.click(within(table).getByText('(none)'))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "@Service = null and Status = '500'", signals: 4, ...bounds })
  })

  it('links each bar, and says which keys a group’s filter can’t narrow by', async () => {
    const actor = userEvent.setup()
    const { router } = show(panel('Routes', 'select count(*) group by Route', 'bar'))
    const bars = await screen.findByRole('group', { name: /Bar: Routes/ })

    const object = within(bars).getByRole('link', { name: /\{"o":1\}/ })
    expect(object).toHaveAttribute('title', '{"o":1}: 2 · View events (not narrowed by Route: it can’t be written as a filter)')

    await actor.click(within(bars).getByRole('link', { name: /\/a/ }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "Route = '/a'", signals: 4, ...bounds })
  })

  it('opens a pie slice’s events from the slice or its legend entry', async () => {
    const { router, container } = show(panel('Routes', 'select count(*) group by Route', 'pie'))
    await screen.findByRole('list', { name: 'Legend' })
    expect(screen.getByRole('link', { name: /\/a/ })).toHaveAttribute('href', expect.stringContaining('Route'))

    fireEvent.click(container.querySelector('[data-slice="/a"]')!)
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "Route = '/a'", signals: 4, ...bounds })
  })

  it('opens a single value’s events (its where), not the query, from a click or Enter', async () => {
    const actor = userEvent.setup()
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error'", 'value'))
    const value = await screen.findByText('12')
    const result = screen.getByRole('group', { name: /^Errors \(/ })
    expect(result).toHaveAttribute('title', 'View events')

    await actor.click(value)
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "@Level = 'Error'", signals: 4, ...bounds })

    router.history.back()
    const again = await screen.findByRole('group', { name: /^Errors \(/ })
    await waitFor(() => expect(again).toHaveAccessibleDescription(/Press Enter to view its events\./))
    again.focus()
    await actor.keyboard('{Enter}')
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "@Level = 'Error'", signals: 4, ...bounds })
  })

  it('opens a heatmap cell’s bucket and key', async () => {
    const { router, container } = show(panel('Latency', 'select count(*) group by time(5m), Elapsed - Elapsed % 100', 'heatmap'))
    await screen.findByRole('img', { name: /Heatmap: Latency/ })

    // Rows from the top: (none), then 100; the cell at 10:00 holds 100's.
    fireEvent.click(container.querySelector('rect[x="0"]')!)
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({
      filter: '(Elapsed - (Elapsed % 100)) = 100',
      signals: 4,
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:05:00.000Z',
    })
  })

  it('opens a metric line in the metrics explorer, narrowed to it over the panel’s range', async () => {
    const { router } = show(panel('Requests', 'metric rate(requests) group by time(5m), host', 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))

    charts[0].cursor = { idx: 0, top: 50 }
    fireEvent.click(charts[0].over)

    await waitFor(() => expect(router.state.location.pathname).toBe('/metrics'))
    expect(router.state.location.search).toEqual({ query: "metric rate(requests) where host = 'h1' group by time(5m), host", ...bounds })
  })

  it('opens nothing after a drag across the chart (zooming it)', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))

    charts[0].cursor = { idx: 0, top: 71 }
    fireEvent.mouseDown(charts[0].over, { clientX: 10, clientY: 10 })
    fireEvent.click(charts[0].over, { clientX: 80, clientY: 10 })

    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(router.state.location.pathname).toBe('/dashboards/7')
  })
})
