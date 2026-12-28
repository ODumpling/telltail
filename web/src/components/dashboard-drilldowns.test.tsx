import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { AggregateResult, Dashboard, DashboardPanel } from '@/lib/api'

type Chart = {
  over: HTMLElement
  cursor: { idx: number | null; left?: number | null; top: number | null }
  options: { hooks?: { setCursor?: ((u: Chart) => void)[] } }
}

// uPlot draws on a canvas jsdom doesn't have: a stand-in with its overlay (the plot area that takes clicks), its cursor,
// its hooks and scales where bucket i is drawn at 100i px across and a value v at 100 - v px up.
const charts = vi.hoisted(() => [] as Chart[])
vi.mock('uplot', () => ({
  default: class {
    over: HTMLElement
    cursor: Chart['cursor'] = { idx: null, left: null, top: null }
    options: Chart['options']
    series: { show: boolean }[]
    data: unknown[][]
    constructor(options: Chart['options'] & { series: unknown[] }, data: unknown[][], element: HTMLElement) {
      this.over = element.appendChild(document.createElement('div'))
      this.over.className = 'u-over'
      this.options = options
      this.series = options.series.map(() => ({ show: true }))
      this.data = data
      charts.push(this)
    }
    valToPos(value: number, scale: string) {
      return scale === 'x' ? this.data[0].indexOf(value) * 100 : 100 - value
    }
    setSize() {}
    destroy() {}
  },
}))

// What sign-in says the user's access policies refuse (none: no policy applies).
let refusedReads: string[] | undefined

afterEach(() => {
  charts.length = 0
  refusedReads = undefined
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
  'select count(*), count(Elapsed)': {
    columns: [
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
      { name: 'count(Elapsed)', type: 'number', kind: 'aggregate' },
    ],
    rows: [[12, 5]],
    truncated: false,
    drilldown: { where: null, keys: [null, null], bucket: null },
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
    drilldown: { where: null, keys: [null, 'Elapsed - Elapsed % 100', null], bucket: 300_000 },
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
  'metric max(cpu) group by country': {
    columns: [
      { name: 'country', type: 'string', kind: 'group' },
      { name: 'max(cpu)', type: 'number', kind: 'aggregate' },
    ],
    rows: [['FR', 0.5]],
    truncated: false,
    drilldown: { where: null, keys: ['country', null], bucket: null, metric: 'metric max(cpu)', groupBy: 'country' },
  },
  // 2^64, past the 64-bit integers: it equals every stored number that rounds alike (2^64 - 1 too).
  'select count(*) group by time(5m), UserId': {
    columns: [
      { name: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'UserId', type: 'json', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [[t0, 2 ** 64, 3]],
    truncated: false,
    drilldown: { where: null, keys: [null, 'UserId', null], bucket: 300_000 },
  },
  'select count(*) group by UserId': {
    columns: [
      { name: 'UserId', type: 'json', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [[2 ** 64, 4]],
    truncated: false,
    drilldown: { where: null, keys: ['UserId', null], bucket: null },
  },
  // Its signals used now(): the server wrote them into the where as they ran, and gave the instant.
  'select count(*) group by Status': {
    columns: [
      { name: 'Status', type: 'json', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [[500, 2]],
    truncated: false,
    drilldown: {
      where: "@Timestamp >= '2026-12-03T09:36:00.0000000Z'",
      keys: ['Status', null],
      bucket: null,
      now: '2026-12-03T10:06:00.000Z',
      // The range ran up to that instant (it had no end).
      to: '2026-12-03T10:06:00.000Z',
      signalsInWhere: true,
    },
  },
  'select count(*) group by Nation': {
    columns: [
      { name: 'Nation', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      ['US', 3],
      ['us', 2],
    ],
    truncated: false,
    drilldown: { where: null, keys: ['Nation', null], bucket: null },
  },
  'select count(*) group by Country': {
    columns: [
      { name: 'Country', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    // US twice (by code and in lower case): one country of two groups.
    rows: [
      ['FR', 5],
      ['US', 3],
      ['us', 2],
    ],
    truncated: false,
    drilldown: { where: null, keys: ['Country', null], bucket: null },
  },
}

const panel = (title: string, query: string, visualization: DashboardPanel['visualization'], options?: DashboardPanel['options']): DashboardPanel => ({
  title,
  query,
  visualization,
  width: 6,
  height: 2,
  ...(options && { options }),
})

const show = (...panels: DashboardPanel[]) => showAt(`${range}&signals=4`, ...panels)

function showAt(search: string, ...panels: DashboardPanel[]) {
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
      if (url === '/api/auth/state')
        return refusedReads
          ? Response.json({
              enabled: true,
              setupRequired: false,
              user: { userName: 'vic', role: 'Viewer', access: { policies: ['P'], filtersRows: true, hidden: [], refused: refusedReads, problem: null } },
            })
          : signedInAs('Viewer')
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
  return renderApp(`/dashboards/7?${search}`)
}

const bounds = { from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:07:00.000Z' }

describe('Dashboard drilldowns', () => {
  it('opens a chart point’s events: its bucket, and the line nearest the pointer', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    const chart = await screen.findByRole('img', { name: 'Chart: Errors' })
    expect(chart).toHaveAttribute('title', 'Click a point to view its events')
    await waitFor(() => expect(charts).toHaveLength(1))

    // The bucket at 10:00, 1px from web's point (30, drawn at 70px).
    charts[0].cursor = { idx: 0, left: 0, top: 71 }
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
    charts[0].cursor = { idx: 1, left: 100, top: 10 }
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

  it('opens the whole bucket when the pointer is level with a line’s point but 80px beside it', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))

    // Level with web's point (30, drawn at 70px) in the bucket at 10:00 (drawn at 0px), 80px across from it.
    charts[0].cursor = { idx: 0, left: 80, top: 70 }
    fireEvent.click(charts[0].over)

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "@Level = 'Error'", signals: 4, from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:05:00.000Z' })
  })

  it('says on a point, a slice and a cell where its group may include adjacent values', async () => {
    const { container } = show(
      panel('Users', 'select count(*) group by time(5m), UserId', 'chart'),
      panel('Shares', 'select count(*) group by UserId', 'pie'),
      panel('Heat', 'select count(*) group by time(5m), UserId', 'heatmap'),
    )
    await screen.findByRole('img', { name: /Heatmap: Heat/ })
    await screen.findByRole('list', { name: 'Legend' })
    await waitFor(() => expect(charts).toHaveLength(1))
    const adjacent = /UserId may include adjacent values: integers this large can’t be told apart/

    // The plot's tooltip follows the pointer: the point under it.
    charts[0].cursor = { idx: 0, left: 0, top: 97 }
    charts[0].options.hooks?.setCursor?.forEach((hook) => hook(charts[0]))
    expect(charts[0].over.title).toMatch(adjacent)
    expect(charts[0].over.title).toMatch(/: View events/)
    charts[0].cursor = { idx: null, left: null, top: null }
    charts[0].options.hooks?.setCursor?.forEach((hook) => hook(charts[0]))
    expect(charts[0].over).not.toHaveAttribute('title')

    expect(container.querySelector('[data-slice] title')?.textContent).toMatch(adjacent)
    expect(container.querySelector('rect title')?.textContent).toMatch(adjacent)
  })

  it('opens over the instant it ran when its range has no end, without signals written into its where', async () => {
    const { router } = showAt('from=2026-12-03T10:00:00.000Z&signals=4', panel('Statuses', 'select count(*) group by Status', 'table'))
    const table = await screen.findByRole('table', { name: 'Statuses' })

    fireEvent.click(within(table).getByRole('link', { name: '500: View events' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({
      filter: "@Timestamp >= '2026-12-03T09:36:00.0000000Z' and Status = 500",
      signalsInFilter: true,
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:06:00.000Z',
    })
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

  // Opus r6: a value showing count(*) said its events were wider than count(Elapsed), which it doesn't show.
  it('notes a count(P) on a single value only when it is the one shown', async () => {
    show(panel('Counts', 'select count(*), count(Elapsed)', 'value'))
    await screen.findByText('12')
    expect(screen.getByRole('group', { name: /^Counts \(/ })).toHaveAttribute('title', 'View events')
  })

  it('opens a heatmap cell’s bucket and key', async () => {
    const { router, container } = show(panel('Latency', 'select count(*) group by time(5m), Elapsed - Elapsed % 100', 'heatmap'))
    await screen.findByRole('img', { name: /Heatmap: Latency/ })

    // Rows from the top: (none), then 100; the cell at 10:00 holds 100's.
    fireEvent.click(container.querySelector('rect[x="0"]')!)
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({
      filter: 'Elapsed - Elapsed % 100 = 100',
      signals: 4,
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:05:00.000Z',
    })
  })

  it('opens a metric line in the metrics explorer, narrowed to it over the panel’s range', async () => {
    const { router } = show(panel('Requests', 'metric rate(requests) group by time(5m), host', 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))
    // Its points open series, not events.
    expect(screen.getByRole('img', { name: 'Chart: Requests' })).toHaveAttribute('title', 'Click a point to view its series in Metrics')

    // 1px from its only line's point (4, drawn at 96px).
    charts[0].cursor = { idx: 0, left: 0, top: 95 }
    fireEvent.click(charts[0].over)

    await waitFor(() => expect(router.state.location.pathname).toBe('/metrics'))
    expect(router.state.location.search).toEqual({ query: "metric rate(requests) where host = 'h1' group by time(5m), host", ...bounds })
  })

  it('opens a relative range’s groups over the bounds the result ran over, not the preset read again', async () => {
    const { router } = showAt('range=1h', panel('By service', 'select count(*) group by @Service, Status', 'table'))
    const table = await screen.findByRole('table', { name: 'By service' })
    // The title still opens the panel's query over the live range.
    expect(screen.getByRole('link', { name: /By service/ })).toHaveAttribute('href', expect.stringContaining('range=1h'))

    fireEvent.click(within(table).getByRole('link', { name: "it's · 500: View events" }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    const { range: preset, from, to } = router.state.location.search as { range?: string; from: string; to: string }
    expect(preset).toBeUndefined()
    expect(Date.parse(to) - Date.parse(from)).toBe(60 * 60_000)
    expect(Math.abs(Date.now() - Date.parse(to))).toBeLessThan(60_000)
  })

  it('opens the row a single value shows: its groups and time bucket', async () => {
    const actor = userEvent.setup()
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'value'))
    const result = await screen.findByRole('group', { name: /^Errors \(/ })
    await waitFor(() => expect(result).toHaveAttribute('title', 'View events'))

    await actor.click(await screen.findByText('2'))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({
      filter: "@Level = 'Error' and @Service = 'api'",
      signals: 4,
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:05:00.000Z',
    })
  })

  it('opens the row a gauge shows, from a click or Enter', async () => {
    const actor = userEvent.setup()
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'gauge'))
    const result = await screen.findByRole('group', { name: /^Errors \(/ })
    await waitFor(() => expect(result).toHaveAttribute('title', 'View events'))
    const expected = { filter: "@Level = 'Error' and @Service = 'api'", signals: 4, from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:05:00.000Z' }

    await actor.click(within(result).getByLabelText('Gauge: Errors'))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual(expected)

    router.history.back()
    const again = await screen.findByRole('group', { name: /^Errors \(/ })
    await waitFor(() => expect(again).toHaveAccessibleDescription(/Press Enter to view its events\./))
    again.focus()
    await actor.keyboard('{Enter}')
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual(expected)
  })

  it('opens nothing from an "Other" bar or slice, or a country of several groups, rather than the panel’s query', async () => {
    const { router, container } = show(
      panel('Routes', 'select count(*) group by Route', 'bar', { limit: 1 }),
      panel('Shares', 'select count(*) group by Route', 'pie', { limit: 1 }),
      panel('Countries', 'select count(*) group by Country', 'map'),
    )
    const bars = await screen.findByRole('group', { name: /Bar: Routes/ })
    await screen.findByRole('img', { name: /Map: Countries/ })

    fireEvent.click(within(bars).getByText('Other'))
    fireEvent.click(container.querySelector('[data-slice="Other"]')!)
    fireEvent.click(container.querySelector('path[data-country="US"]')!)
    // In the list of the largest places too: a list that wraps, its place of several groups not a link.
    const places = screen.getByRole('list', { name: 'Largest places' })
    const unitedStates = within(places).getByText(/^United States/)
    expect(unitedStates).toHaveAttribute('title', expect.stringContaining('many groups'))
    fireEvent.click(unitedStates)
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(router.state.location.pathname).toBe('/dashboards/7')

    // A country of one group opens it, from the map or its name in the list of the largest (the keyboard route).
    const france = screen.getByRole('link', { name: /^France 5/ })
    expect(france).toHaveAttribute('title', expect.stringContaining('View events'))
    expect(screen.queryByRole('link', { name: /^United States/ })).not.toBeInTheDocument()
    fireEvent.click(container.querySelector('path[data-country="FR"]')!)
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toEqual({ filter: "Country = 'FR'", signals: 4, ...bounds })
  })

  it('says its groups link to their events only where they are links (not a chart’s points or a heatmap’s cells)', async () => {
    show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'), panel('By service', 'select count(*) group by @Service, Status', 'table'))
    const chart = await screen.findByRole('group', { name: /^Errors \(/ })
    const table = await screen.findByRole('group', { name: /^By service \(/ })
    await waitFor(() => expect(table).toHaveAccessibleDescription(/Its groups link to their events\./))
    expect(chart).toHaveAccessibleDescription(/Press Enter to open in Events\.$/)
  })

  it('says a map’s largest places link to their events only when one does', async () => {
    show(panel('Countries', 'select count(*) group by Country', 'map'), panel('One country', 'select count(*) group by Nation', 'map'))
    const map = await screen.findByRole('group', { name: /^Countries \(/ })
    const several = await screen.findByRole('group', { name: /^One country \(/ })
    await screen.findByRole('img', { name: /Map: One country/ })
    await waitFor(() => expect(map).toHaveAccessibleDescription(/Its largest places link to their events\./))
    expect(map).not.toHaveAccessibleDescription(/Its groups link/)
    // Its only place is of several groups: no links.
    expect(several).not.toHaveAccessibleDescription(/link to their events/)
  })

  // Opus r5: a metric map's places open series in Metrics, and its summary says so.
  it('says a metric map’s largest places link to their series in Metrics', async () => {
    show(panel('CPU', 'metric max(cpu) group by country', 'map'))
    const map = await screen.findByRole('group', { name: /^CPU \(/ })
    await screen.findByRole('img', { name: /Map: CPU/ })
    await waitFor(() => expect(map).toHaveAccessibleDescription(/Its largest places link to their series in Metrics\./))
  })

  // Council r1 (Opus): a metric panel's groups open nothing when the user's policies keep metrics from them.
  it.each([
    [undefined, 1],
    [['metrics'], 0],
  ])('links a metric table’s rows to their series only when metrics are allowed (refused: %j)', async (refused, links) => {
    refusedReads = refused
    show(panel('CPU', 'metric max(cpu) group by country', 'table'))
    const table = await screen.findByRole('table')
    await within(table).findByText('FR')
    await waitFor(() => expect(within(table).queryAllByRole('link')).toHaveLength(links))
  })

  it('opens nothing after a drag across the chart (zooming it)', async () => {
    const { router } = show(panel('Errors', "select count(*) where @Level = 'Error' group by time(5m), @Service", 'chart'))
    await waitFor(() => expect(charts).toHaveLength(1))

    charts[0].cursor = { idx: 0, left: 0, top: 71 }
    fireEvent.mouseDown(charts[0].over, { clientX: 10, clientY: 10 })
    fireEvent.click(charts[0].over, { clientX: 80, clientY: 10 })

    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(router.state.location.pathname).toBe('/dashboards/7')
  })
})
