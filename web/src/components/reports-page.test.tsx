import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { Channel, Dashboard, Report, ReportConfig, Signal } from '@/lib/api'

const daily: Report = {
  id: 4,
  title: 'Daily ops',
  kind: 'dashboard',
  dashboardId: 7,
  dashboardTitle: 'Ops',
  variables: { env: ['prod'] },
  query: null,
  signals: [],
  format: 'pdf',
  cron: '0 8 * * 1-5',
  intervalMinutes: null,
  timeZone: 'Europe/Berlin',
  timeRange: 'previous-day',
  schedule: 'At 08:00, Monday through Friday (Europe/Berlin)',
  recipients: 'ops@example.com',
  channels: [2],
  enabled: true,
  ownerName: 'admin',
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
  version: 3,
  lastRunAt: '2026-12-17T07:00:04Z',
  lastStatus: 'partial',
  lastError: 'Couldn’t send to “On call”: connection refused.',
  nextRunAt: '2026-12-18T07:00:00Z',
  running: false,
  sending: false,
}

const errorsCsv: Report = {
  ...daily,
  id: 5,
  title: 'Hourly errors',
  kind: 'query',
  dashboardId: null,
  dashboardTitle: null,
  variables: {},
  query: "select count(*) where @Level = 'Error' group by @Service",
  signals: [1],
  format: 'csv',
  cron: null,
  intervalMinutes: 60,
  timeZone: 'UTC',
  timeRange: '1h',
  schedule: 'Every 60 minutes',
  channels: [],
  enabled: false,
  lastRunAt: null,
  lastStatus: null,
  lastError: null,
  nextRunAt: null,
}

const ops: Dashboard = {
  id: 7,
  title: 'Ops',
  timeRange: '24h',
  refreshInterval: null,
  variables: [
    { name: 'env', label: 'Environment', kind: 'list', options: ['prod', 'staging'], query: null, multi: false, includeAll: false, default: ['prod'] },
    { name: 'service', label: null, kind: 'list', options: ['api', 'web', 'worker'], query: null, multi: true, includeAll: true, default: [] },
  ],
  panels: [],
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
  version: 1,
}

const sites: Dashboard = {
  ...ops,
  id: 8,
  title: 'Sites',
  variables: [
    { name: 'city', label: 'City', kind: 'query', options: [], query: 'select distinct City', multi: true, includeAll: true, default: [] },
    { name: 'site', label: 'Site', kind: 'query', options: [], query: 'select distinct Site', multi: false, includeAll: false, default: [] },
  ],
}

const signal: Signal = { id: 1, title: 'Errors', filter: "@Level = 'Error'", group: null, createdAt: '2026-12-01T00:00:00Z', updatedAt: '2026-12-01T00:00:00Z' }

const channel = (id: number, name: string, kind: Channel['kind']): Channel => ({
  id,
  name,
  kind,
  url: null,
  secret: null,
  recipients: kind === 'email' ? 'oncall@example.com' : null,
  ruleIds: [],
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
})

const config: ReportConfig = {
  emailConfigured: true,
  schedulerEnabled: true,
  maxReports: 200,
  maxRows: 10000,
  maxAttachmentBytes: 10485760,
  missedRunWindowMinutes: 720,
  minIntervalMinutes: 5,
  periods: ['today', 'previous-day', 'this-week', 'previous-week', 'this-month', 'previous-month'],
}

type Handler = (body: unknown) => Response

function stub({
  reports = [daily, errorsCsv],
  auth = signedIn,
  routes = {},
  reportConfig = config,
}: { reports?: Report[]; auth?: () => Response; routes?: Record<string, Handler>; reportConfig?: ReportConfig } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (method !== 'GET') return new Response(null, { status: 404 })
    if (url === '/api/reports') return Response.json(reports)
    if (url === '/api/reports/config') return Response.json(reportConfig)
    if (url === '/api/dashboards') return Response.json([ops, sites])
    if (url === '/api/signals') return Response.json([signal])
    if (url === '/api/alerts/channels') return Response.json([channel(2, 'On call', 'email'), channel(3, 'Hook', 'webhook')])
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const sent = (fetchMock: ReturnType<typeof stub>, method: string, url: string) =>
  fetchMock.mock.calls
    .filter(([input, init]) => String(input) === url && init?.method === method)
    .map(([, init]) => (init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined))

afterEach(() => vi.restoreAllMocks())

describe('Reports', () => {
  it('lists reports with what they send, their schedule and latest run', async () => {
    stub()

    renderApp('/reports')

    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    expect(screen.getByRole('link', { name: 'Reports' })).toHaveAttribute('aria-current', 'page')
    expect(row).toHaveTextContent('Ops (PDF)')
    expect(row).toHaveTextContent('Covers previous-day')
    expect(row).toHaveTextContent('At 08:00, Monday through Friday (Europe/Berlin)')
    expect(within(row).getByText('Partly sent')).toBeInTheDocument()
    expect(within(row).getByText('Couldn’t send to “On call”: connection refused.')).toBeInTheDocument()
    expect(within(row).getByRole('link', { name: 'Open what Daily ops sends' })).toHaveAttribute('href', expect.stringContaining('/dashboards/7'))

    const other = screen.getByRole('cell', { name: /^Hourly errors/ }).closest('tr')!
    expect(within(other).getByText('Disabled')).toBeInTheDocument()
    expect(within(other).getByText('Not run yet')).toBeInTheDocument()
    expect(other).toHaveTextContent('CSV')
    expect(within(other).getByRole('link', { name: 'Open what Hourly errors sends' })).toHaveAttribute('href', expect.stringContaining('/events?'))
  })

  it('marks a report without an owner as needing one while sign-in is on', async () => {
    stub({ reports: [{ ...daily, ownerName: null }, errorsCsv] })

    renderApp('/reports')

    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    expect(within(row).getByText('Needs owner')).toBeInTheDocument()
    expect(row).not.toHaveTextContent('Reads as')
    const other = screen.getByRole('cell', { name: /^Hourly errors/ }).closest('tr')!
    expect(within(other).queryByText('Needs owner')).not.toBeInTheDocument()
    expect(other).toHaveTextContent('Reads as admin')
  })

  it('doesn’t mark reports without an owner while sign-in is off: they read as the server', async () => {
    stub({ reports: [{ ...daily, ownerName: null }], auth: () => Response.json({ enabled: false, setupRequired: false, user: null }) })

    renderApp('/reports')

    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    expect(within(row).queryByText('Needs owner')).not.toBeInTheDocument()
  })

  it('opens a metric query’s report on Metrics', async () => {
    const query = 'metric rate(http.server.requests) group by time(1m)'
    stub({ reports: [{ ...errorsCsv, query, signals: [] }] })

    renderApp('/reports')

    const link = await screen.findByRole('link', { name: 'Open what Hourly errors sends' })
    const url = new URL(link.getAttribute('href')!, 'http://localhost')
    expect(url.pathname).toBe('/metrics')
    expect(url.searchParams.get('query')).toBe(query)
  })

  it('shows Viewers the reports without the controls to change or send them', async () => {
    stub({ auth: () => signedInAs('Viewer'), reports: [{ ...daily, recipients: null, lastError: null }] })

    renderApp('/reports')

    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    expect(within(row).queryByRole('button', { name: 'Send Daily ops now' })).not.toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Edit Daily ops' })).not.toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Delete Daily ops' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New report' })).not.toBeInTheDocument()
  })

  it('creates a dashboard report with variable values, a schedule, recipients and an email channel', async () => {
    const user = userEvent.setup()
    let attempts = 0
    const fetchMock = stub({
      reports: [],
      routes: {
        'POST /api/reports': () =>
          ++attempts === 1
            ? Response.json({ title: 'Invalid report', errors: { cron: ['This cron expression never runs.'] } }, { status: 400 })
            : Response.json({ ...daily, id: 9 }, { status: 201 }),
      },
    })

    renderApp('/reports')
    await user.click(await screen.findByRole('button', { name: 'New report' }))
    const form = await screen.findByRole('form', { name: 'New report' })

    // Checked before sending.
    await user.click(within(form).getByRole('button', { name: 'Create report' }))
    expect(within(form).getByText('Enter a title.')).toBeInTheDocument()
    expect(within(form).getByText('Choose a dashboard.')).toBeInTheDocument()
    expect(sent(fetchMock, 'POST', '/api/reports')).toHaveLength(0)

    await user.type(within(form).getByLabelText('Title'), 'Weekly ops')
    await user.selectOptions(within(form).getByLabelText('Dashboard'), 'Ops')
    await user.selectOptions(within(form).getByLabelText('Format'), 'PNG')
    await user.selectOptions(within(form).getByLabelText('Environment'), 'values')
    await user.selectOptions(within(form).getByLabelText('Environment value'), 'staging')
    await user.selectOptions(within(form).getByLabelText('service'), 'all')
    await user.clear(within(form).getByLabelText('Cron expression'))
    await user.type(within(form).getByLabelText('Cron expression'), '0 0 31 2 *')
    await user.clear(within(form).getByLabelText('Time zone'))
    await user.type(within(form).getByLabelText('Time zone'), 'Europe/Berlin')
    await user.clear(within(form).getByLabelText('Time range'))
    await user.type(within(form).getByLabelText('Time range'), 'previous-week')
    await user.type(within(form).getByLabelText('Recipients'), 'ops@example.com')
    // Only email channels are offered.
    expect(within(form).queryByRole('checkbox', { name: 'Hook' })).not.toBeInTheDocument()
    await user.click(within(form).getByRole('checkbox', { name: 'On call' }))

    await user.click(within(form).getByRole('button', { name: 'Create report' }))
    expect(await within(form).findByText('This cron expression never runs.')).toBeInTheDocument()

    await user.clear(within(form).getByLabelText('Cron expression'))
    await user.type(within(form).getByLabelText('Cron expression'), '0 8 * * 1')
    await user.click(within(form).getByRole('button', { name: 'Create report' }))
    await waitFor(() => expect(screen.queryByRole('form', { name: 'New report' })).not.toBeInTheDocument())

    expect(sent(fetchMock, 'POST', '/api/reports').at(-1)).toEqual({
      title: 'Weekly ops',
      kind: 'dashboard',
      dashboardId: 7,
      variables: { env: ['staging'], service: [] },
      query: null,
      signals: [],
      format: 'png',
      cron: '0 8 * * 1',
      intervalMinutes: null,
      timeZone: 'Europe/Berlin',
      timeRange: 'previous-week',
      recipients: 'ops@example.com',
      channels: [2],
      enabled: true,
    })
  })

  it('opens a query report filled in from an Events link, and previews its CSV', async () => {
    const user = userEvent.setup()
    const csv = btoa('@Service,count(*)\napi,3\nweb,1\n')
    const fetchMock = stub({
      reports: [],
      routes: {
        'POST /api/reports/preview': () =>
          Response.json({
            fileName: 'errors-20261218T0800.csv',
            contentType: 'text/csv; charset=utf-8',
            content: csv,
            notes: ['Cut to the first 10,000 rows.'],
            from: '2026-12-18T07:00:00Z',
            to: '2026-12-18T08:00:00Z',
          }),
      },
    })

    const query = "select count(*) group by @Service"
    renderApp(`/reports?new=query&query=${encodeURIComponent(query)}&signals=1&range=1h`)

    const form = await screen.findByRole('form', { name: 'New report' })
    expect(within(form).getByRole('radio', { name: 'A query’s results (CSV)' })).toBeChecked()
    expect(within(form).getByLabelText('Query')).toHaveValue(query)
    expect(within(form).getByRole('checkbox', { name: 'Errors' })).toBeChecked()
    expect(within(form).getByLabelText('Time range')).toHaveValue('1h')

    await user.type(within(form).getByLabelText('Title'), 'Errors by service')
    await user.click(within(form).getByRole('button', { name: 'Preview' }))

    const preview = await within(form).findByRole('region', { name: 'Preview' })
    expect(preview).toHaveTextContent('errors-20261218T0800.csv')
    expect(preview).toHaveTextContent('Cut to the first 10,000 rows.')
    expect(preview).toHaveTextContent('api,3')
    // Preview doesn't need recipients, and saves nothing.
    expect(sent(fetchMock, 'POST', '/api/reports/preview')[0]).toMatchObject({ kind: 'query', query, signals: [1], format: 'csv', recipients: null })
    expect(sent(fetchMock, 'POST', '/api/reports')).toHaveLength(0)
  })

  it('fills a dashboard report in from its link and shows why a preview couldn’t be made', async () => {
    const user = userEvent.setup()
    stub({
      reports: [],
      routes: {
        'POST /api/reports/preview': () => Response.json({ title: 'The PNG would be 80 MB: send it as a PDF.' }, { status: 400 }),
      },
    })

    renderApp(`/reports?new=dashboard&dashboardId=7&vars=${encodeURIComponent(JSON.stringify({ service: ['api', 'web'] }))}`)

    const form = await screen.findByRole('form', { name: 'New report' })
    expect(within(form).getByLabelText('Title')).toHaveValue('Ops')
    expect(within(form).getByLabelText('Dashboard')).toHaveValue('7')
    expect(within(form).getByLabelText('Time range')).toHaveValue('24h')
    expect(within(form).getByLabelText('Environment')).toHaveValue('default')
    expect(within(form).getByLabelText('service')).toHaveValue('values')
    expect(within(form).getByRole('checkbox', { name: 'api' })).toBeChecked()
    expect(within(form).getByRole('checkbox', { name: 'worker' })).not.toBeChecked()

    await user.click(within(form).getByRole('button', { name: 'Preview' }))
    expect(await within(form).findByRole('alert')).toHaveTextContent('The PNG would be 80 MB: send it as a PDF.')
  })

  it('keeps commas in a query variable’s values, and asks for one when none is given', async () => {
    const user = userEvent.setup()
    const report: Report = { ...daily, dashboardId: 8, dashboardTitle: 'Sites', variables: { city: ['London, UK', 'Paris'], site: ['HQ, main'] } }
    const fetchMock = stub({ reports: [report], routes: { 'PUT /api/reports/4': () => Response.json(report) } })
    const variables = (call: number) => (sent(fetchMock, 'PUT', '/api/reports/4')[call] as { variables: unknown }).variables

    renderApp('/reports')
    await user.click(await screen.findByRole('button', { name: 'Edit Daily ops' }))
    let form = await screen.findByRole('form', { name: 'Edit Daily ops' })
    expect(within(form).getByLabelText('City values')).toHaveValue('London, UK\nParis')
    expect(within(form).getByLabelText('Site value')).toHaveValue('HQ, main')
    await user.click(within(form).getByRole('button', { name: 'Save report' }))
    await waitFor(() => expect(screen.queryByRole('form', { name: 'Edit Daily ops' })).not.toBeInTheDocument())
    expect(variables(0)).toEqual({ city: ['London, UK', 'Paris'], site: ['HQ, main'] })

    await user.click(screen.getByRole('button', { name: 'Edit Daily ops' }))
    form = await screen.findByRole('form', { name: 'Edit Daily ops' })
    await user.type(within(form).getByLabelText('City values'), '\nBath, UK\n')
    await user.clear(within(form).getByLabelText('Site value'))
    await user.click(within(form).getByRole('button', { name: 'Save report' }))
    expect(within(form).getByText('Give a value.')).toBeInTheDocument()
    expect(sent(fetchMock, 'PUT', '/api/reports/4')).toHaveLength(1)

    await user.type(within(form).getByLabelText('Site value'), 'Depot, north')
    await user.click(within(form).getByRole('button', { name: 'Save report' }))
    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/reports/4')).toHaveLength(2))
    expect(variables(1)).toEqual({ city: ['London, UK', 'Paris', 'Bath, UK'], site: ['Depot, north'] })
  })

  it('sends a report now and says how it went', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({
      routes: {
        'POST /api/reports/4/send': () => Response.json({ status: 'partial', error: 'Couldn’t send to “On call”: mailbox full.', at: '2026-12-18T08:00:00Z' }),
      },
    })

    renderApp('/reports')
    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    await user.click(within(row).getByRole('button', { name: 'Send Daily ops now' }))

    expect(await within(row).findByRole('alert')).toHaveTextContent('Partly sent: Couldn’t send to “On call”: mailbox full.')
    expect(sent(fetchMock, 'POST', '/api/reports/4/send')).toHaveLength(1)
  })

  it('offers to send a report while its schedule runs it, but not while it’s being sent by hand', async () => {
    stub({ reports: [{ ...daily, running: true }, { ...errorsCsv, running: true, sending: true }] })

    renderApp('/reports')

    expect(await screen.findByRole('button', { name: 'Send Daily ops now' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Send Hourly errors now' })).toBeDisabled()
  })

  it('doesn’t say a report wasn’t sent when it may have arrived', async () => {
    const user = userEvent.setup()
    const error = 'Recipients: No response within 30s. It may have been sent in full by then, and arrived: it isn’t sent again.'
    stub({ routes: { 'POST /api/reports/4/send': () => Response.json({ status: 'failed', error, at: '2026-12-18T08:00:00Z' }) } })

    renderApp('/reports')
    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    await user.click(within(row).getByRole('button', { name: 'Send Daily ops now' }))
    expect((await within(row).findByRole('alert')).textContent).toBe(`Failed: ${error}`)
  })

  it('edits a report, keeping its values and sending its version', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ routes: { 'PUT /api/reports/5': () => Response.json(errorsCsv) } })

    renderApp('/reports')
    await user.click(await screen.findByRole('button', { name: 'Edit Hourly errors' }))
    const form = await screen.findByRole('form', { name: 'Edit Hourly errors' })
    expect(within(form).getByRole('radio', { name: 'Every few minutes or hours' })).toBeChecked()
    await user.clear(within(form).getByLabelText('Every (minutes)'))
    await user.type(within(form).getByLabelText('Every (minutes)'), '30')
    await user.click(within(form).getByRole('checkbox', { name: 'Enabled' }))
    await user.click(within(form).getByRole('button', { name: 'Save report' }))

    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/reports/5')).toHaveLength(1))
    expect(sent(fetchMock, 'PUT', '/api/reports/5')[0]).toMatchObject({
      kind: 'query',
      query: errorsCsv.query,
      signals: [1],
      cron: null,
      intervalMinutes: 30,
      recipients: 'ops@example.com',
      enabled: true,
      version: 3,
    })
  })

  it('needs the dashboards as they are now to edit a report, so its variables aren’t lost', async () => {
    const user = userEvent.setup()
    let dashboards: () => Response = () => new Response(null, { status: 500 })
    const fetchMock = stub({ routes: { 'GET /api/dashboards': () => dashboards(), 'PUT /api/reports/4': () => Response.json(daily) } })

    const { queryClient } = renderApp('/reports')
    const edit = await screen.findByRole('button', { name: 'Edit Daily ops' })
    // A copy from before the dashboard had variables.
    queryClient.setQueryData(['dashboards'], [{ ...ops, variables: [] }], { updatedAt: Date.now() - 1000 })
    await user.click(edit)
    expect(await screen.findByText(/Couldn’t load the dashboards/)).toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Edit Daily ops' })).not.toBeInTheDocument()

    dashboards = () => Response.json([ops, sites])
    await user.click(screen.getByRole('button', { name: 'Try again' }))
    const form = await screen.findByRole('form', { name: 'Edit Daily ops' })
    expect(within(form).getByLabelText('Environment value')).toHaveValue('prod')
    await user.click(within(form).getByRole('button', { name: 'Save report' }))
    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/reports/4')).toHaveLength(1))
    expect(sent(fetchMock, 'PUT', '/api/reports/4')[0]).toMatchObject({ variables: { env: ['prod'] } })
  })

  it('fits a report’s values to its dashboard’s variables as they are now', async () => {
    const user = userEvent.setup()
    const services = ops.variables![1]
    const changed: Dashboard = {
      ...ops,
      variables: [
        // "old" was an option of each.
        { ...services, name: 'some' },
        { ...services, name: 'none' },
        // Took several values, and offered All.
        { ...services, name: 'one', multi: false, includeAll: false },
        { ...services, name: 'all', includeAll: false, default: ['web'] },
      ],
    }
    const report: Report = { ...daily, variables: { some: ['api', 'old'], none: ['old'], one: ['web', 'api'], all: [] } }
    const fetchMock = stub({
      reports: [report],
      routes: { 'GET /api/dashboards': () => Response.json([changed]), 'PUT /api/reports/4': () => Response.json(report) },
    })

    renderApp('/reports')
    await user.click(await screen.findByRole('button', { name: 'Edit Daily ops' }))
    const form = await screen.findByRole('form', { name: 'Edit Daily ops' })
    expect(within(form).getByLabelText('none')).toHaveValue('default')
    expect(within(form).getByLabelText('one value')).toHaveValue('web')
    expect(within(form).getByLabelText('all')).toHaveValue('default')
    await user.click(within(form).getByRole('checkbox', { name: 'Enabled' }))
    await user.click(within(form).getByRole('button', { name: 'Save report' }))

    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/reports/4')).toHaveLength(1))
    expect(sent(fetchMock, 'PUT', '/api/reports/4')[0]).toMatchObject({ enabled: false, variables: { some: ['api'], one: ['web'] } })
    expect((sent(fetchMock, 'PUT', '/api/reports/4')[0] as { variables: object }).variables).toEqual({ some: ['api'], one: ['web'] })
  })

  it('loads the version saved meanwhile when a save is refused over it', async () => {
    const user = userEvent.setup()
    const theirs: Report = { ...daily, title: 'Daily ops (EU)', variables: { env: ['staging'] }, version: 4 }
    const reports = [daily]
    let refused = false
    let offline = true
    const fetchMock = stub({
      routes: {
        // The list can't be fetched again until later.
        'GET /api/reports': () => (refused && offline ? new Response(null, { status: 500 }) : Response.json(reports)),
        'PUT /api/reports/4': () => {
          if (refused) return Response.json(theirs)
          refused = true
          reports[0] = theirs
          return Response.json({ title: 'Someone else saved this report since this edit started. Load their version, then edit again.' }, { status: 409 })
        },
      },
    })

    renderApp('/reports')
    await user.click(await screen.findByRole('button', { name: 'Edit Daily ops' }))
    const form = await screen.findByRole('form', { name: 'Edit Daily ops' })
    await user.type(within(form).getByLabelText('Title'), '!')
    await user.click(within(form).getByRole('button', { name: 'Save report' }))
    expect(await within(form).findByRole('alert')).toHaveTextContent('Someone else saved this report')
    expect(within(form).getByLabelText('Title')).toHaveValue('Daily ops!')

    await user.click(await within(form).findByRole('button', { name: /^Load their version/ }))
    await waitFor(() => expect(within(form).getByRole('alert')).toHaveTextContent('Couldn’t load their version. Try again.'))
    expect(within(form).getByLabelText('Title')).toHaveValue('Daily ops!')

    offline = false
    await user.click(await within(form).findByRole('button', { name: /^Load their version/ }))
    const again = await screen.findByRole('form', { name: 'Edit Daily ops (EU)' })
    expect(within(again).getByLabelText('Title')).toHaveValue('Daily ops (EU)')
    expect(within(again).getByLabelText('Environment value')).toHaveValue('staging')
    expect(within(again).queryByRole('alert')).not.toBeInTheDocument()
    await user.click(within(again).getByRole('button', { name: 'Save report' }))
    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/reports/4')).toHaveLength(2))
    expect(sent(fetchMock, 'PUT', '/api/reports/4')[1]).toMatchObject({ title: 'Daily ops (EU)', version: 4 })
  })

  /** A new report's form, opened from a link, whose save waits for `answer`. */
  async function savingFromLink(user: ReturnType<typeof userEvent.setup>) {
    let answer: (response: Response) => void = () => {}
    const fetchMock = stub({ routes: { 'POST /api/reports': () => new Promise<Response>((resolve) => (answer = resolve)) as unknown as Response } })
    const { router } = renderApp('/reports?new=dashboard&dashboardId=7')
    const form = await screen.findByRole('form', { name: 'New report' })
    await user.type(within(form).getByLabelText('Recipients'), 'ops@example.com')
    await user.click(within(form).getByRole('button', { name: 'Create report' }))
    await waitFor(() => expect(sent(fetchMock, 'POST', '/api/reports')).toHaveLength(1))
    const lists = fetchMock.mock.calls.length
    return {
      router,
      answered: async () => {
        answer(Response.json({ ...daily, id: 9 }, { status: 201 }))
        // The list is fetched again once the save's answer was handled.
        await waitFor(() => expect(fetchMock.mock.calls.length).toBeGreaterThan(lists))
        await new Promise((resolve) => setTimeout(resolve, 20))
      },
    }
  }

  it.each([
    ['being opened', async () => {}],
    ['shown', () => waitFor(() => expect(screen.queryByRole('form', { name: 'New report' })).not.toBeInTheDocument())],
  ])('doesn’t come back from another page (%s) when a save left behind ends', async (_, ready) => {
    const user = userEvent.setup()
    const { router, answered } = await savingFromLink(user)
    await user.click(screen.getByRole('link', { name: 'Traces' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    await ready()

    await answered()
    expect(router.state.location.pathname).toBe('/traces')
  })

  it('keeps a form opened since when a save left behind ends', async () => {
    const user = userEvent.setup()
    const { router, answered } = await savingFromLink(user)
    await user.click(screen.getByRole('link', { name: 'Reports' }))
    await waitFor(() => expect(router.state.location.searchStr).toBe(''))
    await user.click(await screen.findByRole('button', { name: 'New report' }))
    await user.type(within(await screen.findByRole('form', { name: 'New report' })).getByLabelText('Title'), 'Another')

    await answered()
    expect(within(screen.getByRole('form', { name: 'New report' })).getByLabelText('Title')).toHaveValue('Another')
  })

  it.each([
    ['a gateway timeout', () => new Response('<html>504</html>', { status: 504 }), /may still be going out/],
    ['a dropped connection', () => Promise.reject(new TypeError('Failed to fetch')) as unknown as Response, /may still be going out/],
    ['one being sent already', () => Response.json({ title: 'This report is being sent already.' }, { status: 409 }), /^This report is being sent already\.$/],
  ])('says what is known of a report when the answer is %s', async (_, answer, text) => {
    const user = userEvent.setup()
    stub({ routes: { 'POST /api/reports/4/send': answer } })

    renderApp('/reports')
    const row = (await screen.findByRole('cell', { name: /^Daily ops/ })).closest('tr')!
    await user.click(within(row).getByRole('button', { name: 'Send Daily ops now' }))
    expect(await within(row).findByRole('alert')).toHaveTextContent(text)
  })

  it('says when email isn’t set up', async () => {
    stub({ reportConfig: { ...config, emailConfigured: false } })

    renderApp('/reports')

    expect(await screen.findByText(/Email isn’t set up on this server/)).toBeInTheDocument()
  })
})
