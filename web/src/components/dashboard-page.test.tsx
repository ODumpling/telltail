import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import { setEditorText } from '@/test/editor'
import type { AggregateResult, Dashboard, Role } from '@/lib/api'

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
  ...overrides,
})

type QueryBody = { query: string; from?: string; to?: string }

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

  it('opens a panel’s query in Events with the dashboard’s time range', async () => {
    const actor = userEvent.setup()
    stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7?range=24h')

    await actor.click(await screen.findByRole('link', { name: 'By service' }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: 'select count(*) group by @Service', range: '24h' })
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
      panels: [
        { title: 'Slowest', query: 'select max(Elapsed)', visualization: 'value', width: 12, height: 1 },
        { title: 'By service', query: 'select count(*) group by @Service', visualization: 'table', width: 4, height: 2 },
      ],
    })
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

    setEditorText('select count(*)', 'Panel 1 query')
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
