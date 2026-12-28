import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import { setEditorText } from '@/test/editor'
import type { AggregateResult, Dashboard, DashboardPanel, Role, Signal } from '@/lib/api'
import { parseVarsParam } from '@/lib/dashboard-variables'
import { maxSelectedSignals } from '@/lib/signals'

// uPlot draws on a canvas jsdom doesn't have; count the charts instead.
const plots = vi.hoisted(() => [] as unknown[])
vi.mock('uplot', () => ({
  default: class {
    constructor(options: unknown, _data: unknown, element: HTMLElement) {
      plots.push(options)
      // uPlot's legend markup: a click on a series row toggles it.
      element.insertAdjacentHTML('beforeend', '<table class="u-legend"><tr class="u-series"><th><div class="u-marker"></div><div class="u-label">count</div></th></tr></table>')
    }
    setSize() {}
    destroy() {}
  },
}))

afterEach(() => {
  plots.length = 0
  vi.useRealTimers()
})

type Handler = (init: RequestInit | undefined) => Response

const overTime: AggregateResult = {
  columns: [
    { name: 'time(5m)', type: 'time', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['2026-12-03T10:00:00+00:00', 2],
    ['2026-12-03T10:05:00+00:00', 5],
  ],
  truncated: false,
}

const byService: AggregateResult = {
  columns: [
    { name: '@Service', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['api', 7],
    ['web', 3],
  ],
  truncated: false,
}

const total: AggregateResult = { columns: [{ name: 'avg(Elapsed)', type: 'number', kind: 'aggregate' }], rows: [[1234.5678]], truncated: false }

const dashboard = (overrides: Partial<Dashboard> = {}): Dashboard => ({
  id: 7,
  title: 'Service health',
  timeRange: '1h',
  refreshInterval: null,
  panels: [
    { title: 'Errors over time', query: 'select count(*) group by time(5m)', visualization: 'chart', width: 8, height: 2 },
    { title: 'By service', query: 'select count(*) group by @Service', visualization: 'table', width: 4, height: 2 },
    { title: 'Latency', query: 'select avg(Elapsed)', visualization: 'value', width: 3, height: 1 },
    { title: 'Broken', query: 'select sum(x) where (', visualization: 'chart', width: 3, height: 1 },
  ],
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
  version: 3,
  ...overrides,
})

type QueryBody = { query: string; from?: string; to?: string; signals?: number[] }

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    if (url === '/api/query') {
      const { query } = JSON.parse(String(init?.body)) as QueryBody
      if (query.includes('time(5m)')) return Response.json(overTime)
      if (query.includes('@Service')) return Response.json(byService)
      if (query.includes('avg')) return Response.json(total)
      return Response.json({ errors: { query: ["Expected ')' here."] }, position: 20, length: 0 }, { status: 400 })
    }
    if (url.startsWith('/api/events')) return Response.json({ events: [], next: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const queryBodies = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls.filter(([url]) => String(url) === '/api/query').map(([, init]) => JSON.parse(String(init?.body)) as QueryBody)

const sentBody = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([u, init]) => String(u) === url && init?.method === method)?.[1]?.body)) as unknown

describe('Dashboard', () => {
  it('runs each panel on its own: chart, table, single value, and an error that leaves the rest working', async () => {
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    renderApp('/dashboards/7')

    expect(await screen.findByRole('heading', { name: 'Service health' })).toBeInTheDocument()
    const chart = screen.getByRole('region', { name: 'Errors over time' })
    expect(await within(chart).findByRole('img', { name: 'Chart: Errors over time' })).toBeInTheDocument()
    await waitFor(() => expect(plots).toHaveLength(1))

    const table = await screen.findByRole('table', { name: 'By service' })
    expect(within(table).getAllByRole('row')).toHaveLength(3)
    expect(within(table).getByText('api')).toBeInTheDocument()

    const value = screen.getByRole('region', { name: 'Latency' })
    expect(await within(value).findByText('1,234.568')).toBeInTheDocument()
    expect(within(value).getByText('avg(Elapsed)')).toBeInTheDocument()

    const broken = screen.getByRole('region', { name: 'Broken' })
    expect(await within(broken).findByRole('alert')).toHaveTextContent("Expected ')' here.")

    // The dashboard's default range: the last hour.
    const bodies = queryBodies(fetchMock)
    expect(bodies).toHaveLength(4)
    for (const body of bodies) expect(Date.parse(body.to!) - Date.parse(body.from!)).toBe(60 * 60_000)

    expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
  })

  it('shows a panel’s timeout with the server’s reason', async () => {
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(2, 3) })),
      'POST /api/query': () => Response.json({ title: 'Query timed out', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.', code: 'query_timeout' }, { status: 503 }),
    })

    renderApp('/dashboards/7')

    const panel = await screen.findByRole('region', { name: 'Latency' })
    expect(await within(panel).findByRole('alert')).toHaveTextContent('The query ran longer than 30 seconds and was stopped.')
  })

  it('marks a panel whose result was read partly from a rollup', async () => {
    const rollup = { id: 3, name: 'Requests', from: '2026-12-03T09:00:00Z', to: '2026-12-03T10:00:00Z' }
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(1, 3) })),
      'POST /api/query': (init) => ((JSON.parse(String(init?.body)) as QueryBody).query.includes('@Service') ? Response.json({ ...byService, rollup }) : Response.json(total)),
    })

    renderApp('/dashboards/7')

    const byServicePanel = await screen.findByRole('region', { name: 'By service' })
    const from = new Date(rollup.from).toLocaleString()
    const to = new Date(rollup.to).toLocaleString()
    expect(await within(byServicePanel).findByText(`Read from rollup Requests from ${from} to ${to}, and from the events for the rest of the range. Its buckets still count events retention has deleted since.`)).toBeInTheDocument()
    const latency = screen.getByRole('region', { name: 'Latency' })
    expect(await within(latency).findByText('1,234.568')).toBeInTheDocument()
    expect(within(latency).queryByText(/rollup/)).not.toBeInTheDocument()
  })

  it('opens a panel’s query in Events with the dashboard’s time range', async () => {
    const actor = userEvent.setup()
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7?range=24h')

    await actor.click(await screen.findByRole('link', { name: 'By service' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: 'select count(*) group by @Service', range: '24h' })
  })

  it('lets Editors schedule the dashboard as a report, with the variables and range it is viewed with', async () => {
    const actor = userEvent.setup()
    stubApi('Editor', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp(`/dashboards/7?range=7d&signals=1&vars=${encodeURIComponent(JSON.stringify({ env: ['prod'] }))}`)

    await actor.click(await screen.findByRole('link', { name: 'Schedule report' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/reports'))
    expect(router.state.location.search).toMatchObject({ new: 'dashboard', dashboardId: 7, range: '7d' })
    expect(parseVarsParam(router.state.location.search.vars)).toEqual({ env: ['prod'] })
    expect(router.state.location.search).not.toHaveProperty('signals')
  })

  it('doesn’t offer Viewers to schedule a report', async () => {
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    renderApp('/dashboards/7')

    expect(await screen.findByRole('heading', { name: 'Service health' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Schedule report' })).not.toBeInTheDocument()
  })

  it('opens a metric panel in Metrics, without the signals, which don’t apply to it', async () => {
    const actor = userEvent.setup()
    const query = 'metric rate(http.server.requests) group by time(5m)'
    const panels: DashboardPanel[] = [{ title: 'Request rate', query, visualization: 'chart', width: 12, height: 2 }]
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard({ panels })) })

    const { router } = renderApp('/dashboards/7?range=24h&signals=3')

    const panel = await screen.findByRole('region', { name: 'Request rate' })
    await within(panel).findByRole('img', { name: 'Chart: Request rate' })
    expect(queryBodies(fetchMock)[0]).toMatchObject({ query })
    expect(queryBodies(fetchMock)[0]?.signals).toBeUndefined()
    expect(within(panel).getByRole('link', { name: 'Request rate' })).toHaveAttribute('title', `Open in Metrics: ${query}`)

    await actor.click(within(panel).getByRole('link', { name: 'Request rate' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/metrics'))
    expect(router.state.location.search).toEqual({ query, range: '24h' })
  })

  it('doesn’t open a metric panel in Metrics for a user an access policy keeps metrics from', async () => {
    const query = 'metric rate(http.server.requests) group by time(5m)'
    const panels: DashboardPanel[] = [{ title: 'Request rate', query, visualization: 'chart', width: 12, height: 2 }]
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels })),
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: { userName: 'vic', role: 'Viewer', access: { policies: ['P'], filtersRows: true, hidden: [], refused: ['metrics'], problem: null } },
        }),
      'POST /api/query': () =>
        Response.json({ title: 'This isn’t available to you: an access policy limits what you can read.', code: 'access_policy' }, { status: 403 }),
    })

    renderApp('/dashboards/7?range=24h')

    const panel = await screen.findByRole('region', { name: 'Request rate' })
    await waitFor(() => expect(within(panel).getByText('Request rate')).toHaveAttribute('title', 'Metrics isn’t available to you'))
    expect(within(panel).queryByRole('link', { name: 'Request rate' })).not.toBeInTheDocument()
  })

  it.each([
    ['chart', 'Errors over time', 'select count(*) group by time(5m)'],
    ['table', 'By service', 'select count(*) group by @Service'],
    ['value', 'Latency', 'select avg(Elapsed)'],
  ])('opens the query in Events from a click on the %s, not only the title', async (_kind, title, query) => {
    const actor = userEvent.setup()
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7?range=24h')
    const panel = await screen.findByRole('region', { name: title })
    const body =
      title === 'Errors over time'
        ? await within(panel).findByRole('img', { name: `Chart: ${title}` })
        : title === 'By service'
          ? within(await within(panel).findByRole('table', { name: title })).getByText('api')
          : await within(panel).findByText('1,234.568')
    await actor.click(body)

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: query, range: '24h' })
  })

  it('stays put after a drag across the chart (zooming it), not a click', async () => {
    const actor = userEvent.setup()
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7')
    const chart = await screen.findByRole('img', { name: 'Chart: Errors over time' })
    await actor.pointer([
      { keys: '[MouseLeft>]', target: chart, coords: { clientX: 10, clientY: 10 } },
      { target: chart, coords: { clientX: 120, clientY: 10 } },
      { keys: '[/MouseLeft]', target: chart, coords: { clientX: 120, clientY: 10 } },
    ])

    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(router.state.location.pathname).toBe('/dashboards/7')
  })

  it('stays put after a click on the chart legend, which toggles a series', async () => {
    const actor = userEvent.setup()
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7')
    const chart = await screen.findByRole('img', { name: 'Chart: Errors over time' })
    await waitFor(() => expect(within(chart).getByText('count')).toBeInTheDocument())
    await actor.click(within(chart).getByText('count'))

    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(router.state.location.pathname).toBe('/dashboards/7')
  })

  it('narrows every panel by the signals picked, keeps them in the URL and carries them to Events', async () => {
    const actor = userEvent.setup()
    const stamp = '2026-12-03T10:00:00Z'
    const signals: Signal[] = [
      { id: 1, title: 'Errors', filter: "@Level = 'Error'", group: 'Level', createdAt: stamp, updatedAt: stamp },
      { id: 2, title: 'Warnings', filter: "@Level = 'Warning'", group: 'Level', createdAt: stamp, updatedAt: stamp },
      { id: 4, title: 'Api', filter: "@Service = 'api'", group: null, createdAt: stamp, updatedAt: stamp },
    ]
    const fetchMock = stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(0, 2) })),
      'GET /api/signals': () => Response.json(signals),
    })

    const { router } = renderApp('/dashboards/7?signals=2')
    await screen.findByRole('table', { name: 'By service' })
    await waitFor(() => expect(queryBodies(fetchMock).filter((b) => b.signals?.join() === '2')).toHaveLength(2))

    await actor.click(await screen.findByRole('button', { name: 'Level: Warnings' }))
    const picker = await screen.findByRole('group', { name: 'Signals' })
    expect(within(picker).getByRole('group', { name: 'Level' })).toBeInTheDocument()
    await actor.click(within(picker).getByRole('checkbox', { name: 'Errors' }))
    await actor.click(within(picker).getByRole('checkbox', { name: 'Api' }))

    await waitFor(() => expect(router.state.location.search).toMatchObject({ signals: '1,2,4' }))
    await waitFor(() => expect(queryBodies(fetchMock).filter((b) => b.signals?.join() === '1,2,4')).toHaveLength(2))
    expect(screen.getByRole('button', { name: 'Api · Level: Errors or Warnings' })).toBeInTheDocument()

    // A new time range keeps them.
    await actor.keyboard('{Escape}')
    await actor.click(screen.getByRole('button', { name: 'Time range: Last hour' }))
    await actor.click(screen.getByRole('button', { name: 'Last 24 hours' }))
    await waitFor(() => expect(router.state.location.search).toMatchObject({ range: '24h', signals: '1,2,4' }))

    await actor.click(screen.getByRole('link', { name: 'By service' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: 'select count(*) group by @Service', range: '24h', signals: '1,2,4' })
  })

  it('sends selected ids the list lacks, and reruns the panels when a listed one changes', async () => {
    const stamp = '2026-12-03T10:00:00Z'
    let signals: Signal[] = [{ id: 1, title: 'Errors', filter: "@Level = 'Error'", group: null, createdAt: stamp, updatedAt: stamp }]
    const fetchMock = stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(1, 2) })),
      'GET /api/signals': () => Response.json(signals),
    })

    const { queryClient } = renderApp('/dashboards/7?signals=1,99')
    await screen.findByRole('table', { name: 'By service' })
    await waitFor(() => expect(queryBodies(fetchMock).map((b) => b.signals?.join())).toEqual(['1,99']))

    signals = [{ ...signals[0], filter: "@Level = 'Fatal'" }]
    await queryClient.invalidateQueries({ queryKey: ['signals'] })
    await waitFor(() => expect(queryBodies(fetchMock).map((b) => b.signals?.join())).toEqual(['1,99', '1,99']))
  })

  it(`uses the first ${maxSelectedSignals} signals of a link that selects more, and says so`, async () => {
    const fetchMock = stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(1, 2) })),
      'GET /api/signals': () => Response.json([]),
    })
    const ids = Array.from({ length: 55 }, (_, i) => i + 1)

    renderApp(`/dashboards/7?signals=${[...ids].reverse().join(',')}`)
    await screen.findByRole('table', { name: 'By service' })

    expect(screen.getByRole('status')).toHaveTextContent('This link selects 55 signals; only the first 50 narrow the panels.')
    await waitFor(() => expect(queryBodies(fetchMock).map((b) => b.signals)).toEqual([ids.slice(0, 50)]))
    // Its Events link carries the ones used.
    expect(screen.getByRole('link', { name: 'By service' })).toHaveAttribute('href', expect.stringContaining(`signals=${encodeURIComponent(ids.slice(0, 50).join(','))}`))
  })

  it('changes the shared time range in the URL and reruns every panel', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard({ panels: dashboard().panels.slice(0, 2) })) })

    const { router } = renderApp('/dashboards/7')
    await screen.findByRole('table', { name: 'By service' })

    await actor.click(screen.getByRole('button', { name: 'Time range: Last hour' }))
    await actor.click(screen.getByRole('button', { name: 'Last 24 hours' }))
    await waitFor(() => expect(router.state.location.search).toMatchObject({ range: '24h' }))
    await waitFor(() => expect(queryBodies(fetchMock)).toHaveLength(4))
    for (const body of queryBodies(fetchMock).slice(2)) expect(Date.parse(body.to!) - Date.parse(body.from!)).toBe(24 * 60 * 60_000)

    await actor.click(screen.getByRole('button', { name: 'Time range: Last 24 hours' }))
    await actor.click(screen.getByRole('button', { name: 'All time' }))
    await waitFor(() => expect(router.state.location.search).toMatchObject({ range: 'all' }))
    await waitFor(() => expect(queryBodies(fetchMock)).toHaveLength(6))
    for (const body of queryBodies(fetchMock).slice(4)) expect(body.from).toBeUndefined()
  })

  it('reruns panels on the auto-refresh interval', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    const fetchMock = stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ refreshInterval: '30s', panels: dashboard().panels.slice(1, 2) })),
    })

    renderApp('/dashboards/7')
    await screen.findByRole('table', { name: 'By service' })
    expect(screen.getByText('Refreshes every 30s')).toBeInTheDocument()
    expect(queryBodies(fetchMock)).toHaveLength(1)

    await vi.advanceTimersByTimeAsync(30_000)
    await waitFor(() => expect(queryBodies(fetchMock)).toHaveLength(2))
  })

  it('says when the dashboard doesn’t exist', async () => {
    stubApi('Viewer')
    renderApp('/dashboards/99')
    expect(await screen.findByRole('heading', { name: 'Dashboard not found' })).toBeInTheDocument()
  })
})

describe('Dashboard editing', () => {
  it('lists dashboards and lets Editors create one', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards': () => Response.json([dashboard()]),
      'POST /api/dashboards': () => Response.json(dashboard({ id: 8, title: 'New one', panels: [] }), { status: 201 }),
      'GET /api/dashboards/8': () => Response.json(dashboard({ id: 8, title: 'New one', panels: [] })),
    })

    const { router } = renderApp('/dashboards')
    expect(await screen.findByRole('link', { name: 'Service health' })).toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'New dashboard' }))
    await actor.type(screen.getByLabelText('Title'), 'New one')
    await actor.click(screen.getByRole('button', { name: 'Create' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/dashboards/8'))
    expect(sentBody(fetchMock, 'POST', '/api/dashboards')).toEqual({ title: 'New one', timeRange: '24h', refreshInterval: null, panels: [] })
    expect(await screen.findByText(/No panels yet/)).toBeInTheDocument()
  })

  it('hides create from Viewers', async () => {
    stubApi('Viewer', { 'GET /api/dashboards': () => Response.json([dashboard()]) })
    renderApp('/dashboards')
    expect(await screen.findByRole('link', { name: 'Service health' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New dashboard' })).not.toBeInTheDocument()
  })

  it('adds, reorders, resizes and removes panels, then saves the whole layout', async () => {
    const actor = userEvent.setup()
    const initial = dashboard({ panels: dashboard().panels.slice(0, 2) })
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': (init) => Response.json({ ...initial, ...(JSON.parse(String(init?.body)) as object) }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Service health' })

    await actor.clear(within(form).getByLabelText('Dashboard title'))
    await actor.type(within(form).getByLabelText('Dashboard title'), 'Health')
    await actor.selectOptions(within(form).getByLabelText('Auto-refresh'), '1m')
    await actor.selectOptions(within(form).getByLabelText('Default time range'), '')

    await actor.click(within(form).getByRole('button', { name: 'Add panel' }))
    const third = within(form).getByRole('group', { name: 'Panel 3' })
    await actor.clear(within(third).getByLabelText('Title'))
    await actor.type(within(third).getByLabelText('Title'), 'Slowest')
    setEditorText('select max(Elapsed)', 'Panel 3 query')
    await actor.selectOptions(within(third).getByLabelText('Show as'), 'value')
    await actor.selectOptions(within(third).getByLabelText('Width'), '12')
    await actor.selectOptions(within(third).getByLabelText('Height'), '1')

    await actor.click(within(form).getByRole('button', { name: 'Move panel 3 earlier' }))
    await actor.click(within(form).getByRole('button', { name: 'Remove panel 1' }))

    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('heading', { name: 'Health' })).toBeInTheDocument()
    expect(sentBody(fetchMock, 'PUT', '/api/dashboards/7')).toEqual({
      title: 'Health',
      timeRange: null,
      refreshInterval: '1m',
      variables: [],
      panels: [
        { title: 'Slowest', query: 'select max(Elapsed)', visualization: 'value', width: 12, height: 1 },
        { title: 'By service', query: 'select count(*) group by @Service', visualization: 'table', width: 4, height: 2 },
      ],
      version: 3,
    })
  })

  it('refuses to overwrite someone else’s save: says so, keeps the draft, and stays on the version it started from', async () => {
    const actor = userEvent.setup()
    let saved = dashboard()
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(saved),
      'PUT /api/dashboards/7': () =>
        Response.json({ title: 'Someone else saved this dashboard since this edit started. Load their version, then edit again.' }, { status: 409 }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Service health' })
    // Someone else saves while this edit is open.
    saved = dashboard({ title: 'Their title', version: 4 })
    await actor.clear(within(form).getByLabelText('Dashboard title'))
    await actor.type(within(form).getByLabelText('Dashboard title'), 'Mine')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByText(/Someone else saved this dashboard since this edit started. Cancel to load their version/)).toBeInTheDocument()
    expect(within(form).getByLabelText('Dashboard title')).toHaveValue('Mine')
    // Their version is fetched for Cancel; saving again still says which version the edit started from.
    await waitFor(() => expect(fetchMock.mock.calls.filter(([u, init]) => String(u) === '/api/dashboards/7' && !init?.method)).toHaveLength(2))
    await actor.click(within(form).getByRole('button', { name: 'Save' }))
    const puts = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts.map(([, init]) => (JSON.parse(String(init?.body)) as { version: number }).version)).toEqual([3, 3])

    await actor.click(within(form).getByRole('button', { name: 'Cancel' }))
    expect(await screen.findByRole('heading', { name: 'Their title' })).toBeInTheDocument()
  })

  it('shows field errors: a filter is not a panel query, and the server’s parse errors land on their panel', async () => {
    const actor = userEvent.setup()
    const initial = dashboard({ panels: dashboard().panels.slice(0, 2) })
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': () =>
        Response.json({ title: 'Invalid dashboard', errors: { 'panels[1].query': ['Unknown function nope.'] } }, { status: 400 }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Service health' })

    setEditorText("@Level = 'Error'", 'Panel 1 query')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))
    const first = within(form).getByRole('group', { name: 'Panel 1' })
    expect(within(first).getByText(/Enter an aggregate query/)).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)

    // A metric query is a panel query too.
    setEditorText('metric rate(http.server.requests) group by time(1m)', 'Panel 1 query')
    setEditorText('select nope(x)', 'Panel 2 query')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))
    const second = within(form).getByRole('group', { name: 'Panel 2' })
    expect(await within(second).findByText('Unknown function nope.')).toBeInTheDocument()
    expect(screen.getByRole('form', { name: 'Edit Service health' })).toBeInTheDocument()
  })

  it('deletes the dashboard after confirming', async () => {
    const actor = userEvent.setup()
    vi.stubGlobal('confirm', () => true)
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(dashboard()),
      'DELETE /api/dashboards/7': () => new Response(null, { status: 204 }),
      'GET /api/dashboards': () => Response.json([]),
    })

    const { router } = renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    await actor.click(screen.getByRole('button', { name: 'Delete dashboard' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/dashboards'))
    expect(fetchMock.mock.calls.some(([u, init]) => String(u) === '/api/dashboards/7' && init?.method === 'DELETE')).toBe(true)
    expect(await screen.findByText('No dashboards yet. Create one to chart your events.')).toBeInTheDocument()
  })
})
