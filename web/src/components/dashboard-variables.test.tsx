import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import { setEditorText } from '@/test/editor'
import type { AggregateResult, Dashboard, DashboardVariable, Role } from '@/lib/api'
import { parseFiltersParam, parseVarsParam, type VariableState } from '@/lib/dashboard-variables'
import { VariableControls } from '@/components/dashboard-variables'

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

type QueryBody = {
  query: string
  limit?: number
  variables?: Record<string, string[] | null>
  filters?: { property: string; operator: string; value: string }[]
}

const services: AggregateResult = {
  columns: [
    { name: '@Service', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['api', 7],
    ['web', 3],
    [null, 1],
  ],
  truncated: false,
}

const total: AggregateResult = { columns: [{ name: 'avg(Elapsed)', type: 'number', kind: 'aggregate' }], rows: [[12]], truncated: false }

const serviceQuery = 'select count(*) where env in {{env}} group by @Service'
const panelQuery = 'select count(*) where env = {{env}} and @Service in {{service}} and StatusCode = {{code}} group by @Service'
const metricQuery = 'metric rate(http.server.requests)'

const variables: DashboardVariable[] = [
  { name: 'env', label: 'Environment', kind: 'list', options: ['prod', 'staging'], query: null, multi: false, includeAll: true, default: ['prod'] },
  { name: 'service', label: null, kind: 'query', options: [], query: serviceQuery, multi: true, includeAll: true, default: [] },
  { name: 'code', label: 'Status code', kind: 'text', options: [], query: null, multi: false, includeAll: false, default: [] },
]

const dashboard = (overrides: Partial<Dashboard> = {}): Dashboard => ({
  id: 7,
  title: 'Service health',
  timeRange: '1h',
  refreshInterval: null,
  variables,
  panels: [
    { title: 'By service', query: panelQuery, visualization: 'table', width: 6, height: 2 },
    { title: 'Latency', query: 'select avg(Elapsed)', visualization: 'value', width: 3, height: 1 },
    { title: 'Rate', query: metricQuery, visualization: 'value', width: 3, height: 1 },
  ],
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
  version: 3,
  ...overrides,
})

/** What the server prints back: the query with its variables' values written in (roughly). */
const resolved = (body: QueryBody) => `${body.query} [${JSON.stringify(body.variables ?? {})}]`

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    if (url === '/api/query') {
      const body = JSON.parse(String(init?.body)) as QueryBody
      const query = body.variables || body.filters ? { query: resolved(body) } : {}
      if (body.query.includes('avg') || body.query.startsWith('metric')) return Response.json({ ...total, ...query })
      return Response.json({ ...services, ...query })
    }
    if (url.startsWith('/api/events')) return Response.json({ events: [], next: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const bodies = (fetchMock: ReturnType<typeof stubApi>, query: string) =>
  fetchMock.mock.calls
    .filter(([url]) => String(url) === '/api/query')
    .map(([, init]) => JSON.parse(String(init?.body)) as QueryBody)
    .filter((b) => b.query === query)

const sentBody = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([u, init]) => String(u) === url && init?.method === method)?.[1]?.body)) as unknown

/** The URL's variables and filters, decoded as the route reads them. */
const inUrl = (router: { state: { location: { search: Record<string, unknown> } } }) => ({
  vars: parseVarsParam(router.state.location.search.vars),
  filters: parseFiltersParam(router.state.location.search.filters),
})

const link = (vars: object) => `/dashboards/7?vars=${encodeURIComponent(JSON.stringify(vars))}`

describe('Dashboard variables', () => {
  it('runs panels with the variables’ values as values, loads a query variable’s choices with the ones before it, and keeps choices in the URL', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp('/dashboards/7')
    const controls = await screen.findByRole('group', { name: 'Dashboard variables' })

    // Defaults: env its default, service All (no default, All offered), the empty text box All.
    expect(within(controls).getByLabelText('Environment')).toHaveValue('v:prod')
    await waitFor(() => expect(bodies(fetchMock, panelQuery)).toHaveLength(1))
    expect(bodies(fetchMock, serviceQuery)).toEqual([expect.objectContaining({ variables: { env: ['prod'] }, limit: 100 })])
    expect(bodies(fetchMock, panelQuery)[0].variables).toEqual({ env: ['prod'], service: null, code: null })
    // A panel that names no variable sends none.
    await waitFor(() => expect(bodies(fetchMock, 'select avg(Elapsed)')).toHaveLength(1))
    expect(bodies(fetchMock, 'select avg(Elapsed)')[0].variables).toBeUndefined()

    await actor.selectOptions(within(controls).getByLabelText('Environment'), 'v:staging')
    await waitFor(() => expect(inUrl(router)).toMatchObject({ vars: { env: ['staging'] } }))
    await waitFor(() => expect(bodies(fetchMock, serviceQuery).map((b) => b.variables)).toEqual([{ env: ['prod'] }, { env: ['staging'] }]))
    await waitFor(() => expect(bodies(fetchMock, panelQuery).at(-1)?.variables).toEqual({ env: ['staging'], service: null, code: null }))
    // Only the panels that use it rerun.
    expect(bodies(fetchMock, 'select avg(Elapsed)')).toHaveLength(1)

    // Several services, from the query's values (nulls and repeats left out).
    await actor.click(within(controls).getByRole('button', { name: 'service: All' }))
    const picker = await screen.findByRole('group', { name: 'service' })
    expect(within(picker).getAllByRole('checkbox').map((c) => c.closest('label')?.textContent)).toEqual(['All', 'api', 'web'])
    await actor.click(within(picker).getByRole('checkbox', { name: 'api' }))
    await actor.click(within(picker).getByRole('checkbox', { name: 'web' }))
    await waitFor(() => expect(inUrl(router)).toMatchObject({ vars: { env: ['staging'], service: ['api', 'web'] } }))
    await waitFor(() => expect(bodies(fetchMock, panelQuery).at(-1)?.variables).toEqual({ env: ['staging'], service: ['api', 'web'], code: null }))
    await actor.click(within(picker).getByRole('checkbox', { name: 'All' }))
    await waitFor(() => expect(inUrl(router)).toMatchObject({ vars: { service: [] } }))
    await actor.keyboard('{Escape}')

    // Typed text, however it reads, is a value.
    const code = within(controls).getByLabelText('Status code')
    expect(code).toHaveAttribute('maxLength', '1000')
    await actor.type(code, "500' or 1=1 --{Enter}")
    await waitFor(() => expect(bodies(fetchMock, panelQuery).at(-1)?.variables).toMatchObject({ code: ["500' or 1=1 --"] }))
    expect(bodies(fetchMock, panelQuery).every((b) => b.query === panelQuery)).toBe(true)
  })

  it('reads choices from a link, and opens a panel in Events with the query as it ran', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard()) })

    const { router } = renderApp(link({ env: ['staging'], service: ['checkout'], code: ['404'] }))
    await screen.findByRole('table', { name: 'By service' })
    const body = bodies(fetchMock, panelQuery)[0]
    expect(body.variables).toEqual({ env: ['staging'], service: ['checkout'], code: ['404'] })
    // A query variable keeps a value its query doesn't return (yet).
    expect(screen.getByRole('button', { name: 'service: checkout' })).toBeInTheDocument()

    await actor.click(screen.getByRole('link', { name: 'By service' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: resolved(body), range: '1h' })
  })

  it('offers no Events link for a panel with variables until its query has run, nor when the server can’t print it back', async () => {
    let release: (() => void) | undefined
    const ran = new Promise<void>((resolve) => (release = resolve))
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard()),
      'POST /api/query': async (init) => {
        const body = JSON.parse(String(init?.body)) as QueryBody
        if (body.query !== panelQuery) return Response.json(body.query.includes('avg') || body.query.startsWith('metric') ? total : services)
        await ran
        // Not one that can be opened with its values written in: the server leaves the query out.
        return Response.json(services)
      },
    })

    renderApp('/dashboards/7')
    const title = await screen.findByText('By service', { selector: 'h2 span' })
    expect(screen.queryByRole('link', { name: 'By service' })).not.toBeInTheDocument()
    expect(title).toHaveAttribute('title', 'Opens in Events once the query has run')
    // A panel without variables links to its own query at once.
    expect(await screen.findByRole('link', { name: 'Latency' })).toBeInTheDocument()

    release?.()
    await screen.findByRole('table', { name: 'By service' })
    expect(screen.queryByRole('link', { name: 'By service' })).not.toBeInTheDocument()
    expect(screen.getByText('By service', { selector: 'h2 span' })).toHaveAttribute(
      'title',
      'Can’t open in Events with these values written into the query',
    )
  })

  it('narrows event panels by ad-hoc filters kept in the URL, not metric panels', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(dashboard({ variables: [] })) })

    const { router } = renderApp('/dashboards/7')
    await screen.findByRole('table', { name: 'By service' })
    const bar = screen.getByRole('group', { name: 'Ad-hoc filters' })

    await actor.click(within(bar).getByRole('button', { name: 'Add filter' }))
    const form = await screen.findByRole('form', { name: 'Add filter' })
    await actor.click(within(form).getByRole('button', { name: 'Add filter' }))
    expect(within(form).getByText('Enter a property, such as @Service or Http.Route.')).toBeInTheDocument()
    await actor.type(within(form).getByLabelText('Property'), '@Service')
    await actor.selectOptions(within(form).getByLabelText('Operator'), '!=')
    await actor.type(within(form).getByLabelText('Value'), "web' or 1=1")
    await actor.click(within(form).getByRole('button', { name: 'Add filter' }))

    await waitFor(() => expect(inUrl(router)).toMatchObject({ filters: [['@Service', '!=', "web' or 1=1"]] }))
    const filter = { property: '@Service', operator: '!=', value: "web' or 1=1" }
    await waitFor(() => expect(bodies(fetchMock, panelQuery).at(-1)?.filters).toEqual([filter]))
    await waitFor(() => expect(bodies(fetchMock, 'select avg(Elapsed)').at(-1)?.filters).toEqual([filter]))
    expect(bodies(fetchMock, metricQuery).every((b) => b.filters === undefined)).toBe(true)
    expect(bodies(fetchMock, metricQuery)).toHaveLength(1)

    await actor.click(within(bar).getByRole('button', { name: `Remove filter @Service != web' or 1=1` }))
    await waitFor(() => expect(inUrl(router).filters).toBeUndefined())
  })

  it('offers no filter bar on a dashboard of metric panels only, which filters wouldn’t narrow', async () => {
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ variables: [], panels: dashboard().panels.slice(2) })),
    })
    renderApp('/dashboards/7')
    await screen.findByRole('region', { name: 'Rate' })
    expect(screen.queryByRole('group', { name: 'Ad-hoc filters' })).not.toBeInTheDocument()
  })

  it('clears a text variable to All, not back to its default', async () => {
    const actor = userEvent.setup()
    const text: DashboardVariable = { ...variables[2], default: ['500'] }
    const fetchMock = stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ variables: [text], panels: [{ ...dashboard().panels[0], query: 'select count(*) where StatusCode = {{code}}' }] })),
    })
    const { router } = renderApp('/dashboards/7')
    const box = await screen.findByLabelText('Status code')
    expect(box).toHaveValue('500')
    await actor.clear(box)
    await actor.keyboard('{Enter}')
    await waitFor(() => expect(inUrl(router)).toMatchObject({ vars: { code: [] } }))
    await waitFor(() => expect(bodies(fetchMock, 'select count(*) where StatusCode = {{code}}').at(-1)?.variables).toEqual({ code: null }))
    expect(screen.getByLabelText('Status code')).toHaveValue('')
  })

  it('shows an ad-hoc filter the server refuses on the panels it was sent to', async () => {
    stubApi('Viewer', {
      'GET /api/dashboards/7': () => Response.json(dashboard({ variables: [], panels: dashboard().panels.slice(1, 2) })),
      'POST /api/query': () => Response.json({ errors: { 'filters[0]': ['Enter one property, such as @Service.'] } }, { status: 400 }),
    })

    renderApp(`/dashboards/7?filters=${encodeURIComponent(JSON.stringify([['a b', '=', 'x']]))}`)
    const panel = await screen.findByRole('region', { name: 'Latency' })
    expect(await within(panel).findByRole('alert')).toHaveTextContent('Filter a b = x: Enter one property, such as @Service.')
  })
})

describe('Dashboard variables editing', () => {
  it('adds a variable and saves it with the dashboard', async () => {
    const actor = userEvent.setup()
    const initial = dashboard({ variables: [], panels: dashboard().panels.slice(1, 2) })
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': (init) => Response.json({ ...initial, ...(JSON.parse(String(init?.body)) as object) }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Service health' })

    await actor.click(within(form).getByRole('button', { name: 'Add variable' }))
    const first = within(form).getByRole('group', { name: 'Variable 1 (var1)' })
    await actor.clear(within(first).getByLabelText('Name'))
    await actor.type(within(first).getByLabelText('Name'), 'env')
    const env = within(form).getByRole('group', { name: 'Variable 1 (env)' })
    await actor.type(within(env).getByLabelText('Options, one per line'), 'prod{Enter}staging{Enter}')
    await actor.click(within(env).getByRole('checkbox', { name: 'Offer All' }))
    await actor.type(within(env).getByLabelText('Default value (optional)'), 'prod')

    await actor.click(within(form).getByRole('button', { name: 'Add variable' }))
    const second = within(form).getByRole('group', { name: 'Variable 2 (var1)' })
    await actor.selectOptions(within(second).getByLabelText('Values'), 'query')
    setEditorText('select count(*) where env = {{env}} group by @Service', 'Variable 2 (var1) query')
    await actor.click(within(second).getByRole('checkbox', { name: 'Several values' }))
    await actor.click(within(form).getByRole('button', { name: 'Move Variable 2 (var1) up' }))

    setEditorText('select avg(Elapsed) where env = {{env}}', 'Panel 1 query')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('group', { name: 'Dashboard variables' })).toBeInTheDocument()
    expect((sentBody(fetchMock, 'PUT', '/api/dashboards/7') as { variables: unknown }).variables).toEqual([
      {
        name: 'var1',
        label: null,
        kind: 'query',
        options: [],
        query: 'select count(*) where env = {{env}} group by @Service',
        multi: true,
        includeAll: true,
        default: [],
      },
      { name: 'env', label: null, kind: 'list', options: ['prod', 'staging'], query: null, multi: false, includeAll: false, default: ['prod'] },
    ])
  })

  it('shows variable errors, its own and the server’s, on the variable', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(dashboard()),
      'PUT /api/dashboards/7': () =>
        Response.json({ title: 'Invalid dashboard', errors: { 'variables[0].default[0]': ['prod is not one of the options.'] } }, { status: 400 }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Service health' })

    await actor.clear(within(form).getByRole('group', { name: 'Variable 3 (code)' }).querySelector('input')!)
    await actor.type(within(form).getByRole('group', { name: 'Variable 3' }).querySelector('input')!, 'env')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))
    expect(within(form).getByRole('group', { name: 'Variable 3 (env)' })).toHaveTextContent('Another variable is called env.')
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)

    await actor.type(within(form).getByRole('group', { name: 'Variable 3 (env)' }).querySelector('input')!, '2')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))
    const first = within(form).getByRole('group', { name: 'Variable 1 (env)' })
    expect(await within(first).findByText('default[0]: prod is not one of the options.')).toBeInTheDocument()
  })
})

describe('Variable controls', () => {
  const variable: DashboardVariable = {
    name: 'service',
    label: null,
    kind: 'query',
    options: [],
    query: 'select count(*) group by @Service',
    multi: false,
    includeAll: true,
    default: [],
  }
  const failed = (loaded: boolean): VariableState => ({ variable, value: null, options: [], error: new Error('500'), loaded })

  it('says a refresh failed once values loaded, even none', () => {
    render(<VariableControls states={[failed(true)]} onChange={() => {}} />)
    expect(screen.getByText('Couldn’t refresh values.')).toBeInTheDocument()
  })

  it('says loading failed when values never loaded', () => {
    render(<VariableControls states={[failed(false)]} onChange={() => {}} />)
    expect(screen.getByText('Couldn’t load values.')).toBeInTheDocument()
  })
})
