import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import type { Options } from 'uplot'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { AlertAnomaly, AlertGroup, AlertHistoryEntry, AlertRule, AnomalyChart, Channel, Role, Signal } from '@/lib/api'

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

type Handler = (init: RequestInit | undefined) => Response

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/signals') return Response.json(signals)
    if (url === '/api/alerts/channels') return Response.json(role === 'Viewer' ? channels.map(hideSecrets) : channels)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const signalFixture = (id: number, title: string, group: string | null): Signal => ({
  id,
  title,
  filter: `Tag = '${title}'`,
  group,
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
})

const signals = [signalFixture(1, 'Errors', 'Level'), signalFixture(2, 'Warnings', 'Level'), signalFixture(3, 'Api', null)]

const rule = (overrides: Partial<AlertRule> = {}): AlertRule => ({
  id: 1,
  title: 'Error spike',
  query: "@Level = 'Error'",
  operator: '>',
  threshold: 3,
  window: '1m',
  interval: '10s',
  suppressFor: '5m',
  muted: false,
  channelIds: [10],
  signalIds: [],
  state: {
    status: 'firing',
    lastEvaluatedAt: '2026-12-03T12:00:00Z',
    lastValue: 5,
    lastError: null,
    firingSince: '2026-12-03T11:59:00Z',
    lastNotifiedAt: '2026-12-03T11:59:00Z',
    notificationError: null,
  },
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
  ...overrides,
})

const channels: Channel[] = [
  {
    id: 10,
    name: 'Ops mail',
    kind: 'email',
    url: null,
    secret: null,
    recipients: 'ops@example.com',
    ruleIds: [1],
    createdAt: '2026-12-03T10:00:00Z',
    updatedAt: '2026-12-03T10:00:00Z',
  },
  {
    id: 11,
    name: 'Team chat',
    kind: 'slack',
    url: 'https://hooks.slack.com/services/T0/B0/token',
    secret: null,
    recipients: null,
    ruleIds: [],
    createdAt: '2026-12-03T10:00:00Z',
    updatedAt: '2026-12-03T10:00:00Z',
  },
]

const hideSecrets = (c: Channel): Channel => ({ ...c, url: null, secret: null, recipients: null })

const history: AlertHistoryEntry[] = [
  { id: 2, at: '2026-12-03T11:59:00Z', kind: 'fired', value: 5, delivery: 'sent', detail: null },
  { id: 1, at: '2026-12-03T11:00:00Z', kind: 'test', value: null, delivery: 'failed', detail: 'Webhook: HTTP 500' },
]

const body = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([u, init]) => String(u) === url && init?.method === method)?.[1]?.body)) as unknown

describe('Alerts', () => {
  it('shows rules with their state and history to Viewers, without edit controls', async () => {
    const actor = userEvent.setup()
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([rule({ muted: true })]),
      'GET /api/alerts/1/history': () => Response.json(history),
    })

    renderApp('/alerts')

    const row = (await screen.findByRole('button', { name: 'Error spike' })).closest('tr')!
    expect(within(row).getByText('Firing')).toBeInTheDocument()
    expect(within(row).getByText('Muted')).toBeInTheDocument()
    expect(within(row).getByText('> 3 in 1m')).toBeInTheDocument()
    expect(within(row).getByText('5')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New rule' })).not.toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: /Edit|Mute|Delete|Send test/ })).not.toBeInTheDocument()

    await actor.click(within(row).getByRole('button', { name: 'Error spike' }))
    const table = await screen.findByRole('table', { name: 'History of Error spike' })
    const rows = within(table).getAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Fired')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Sent')).toBeInTheDocument()
    expect(within(rows[2]).getByText('Webhook: HTTP 500')).toBeInTheDocument()
    expect(screen.getByText('Ops mail (Email)')).toBeInTheDocument()

    const channelTable = screen.getByRole('table', { name: 'Channels' })
    expect(within(channelTable).getByText('Team chat')).toBeInTheDocument()
    expect(within(channelTable).getByText('Slack')).toBeInTheDocument()
    expect(within(channelTable).queryByText(/hooks\.slack\.com|ops@example\.com/)).not.toBeInTheDocument()
    expect(within(channelTable).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New channel' })).not.toBeInTheDocument()
  })

  it('lets Editors create a rule, checking fields first', async () => {
    const actor = userEvent.setup()
    let rules: AlertRule[] = []
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json(rules),
      'POST /api/alerts': (init) => {
        const created = rule({ ...(JSON.parse(String(init?.body)) as Partial<AlertRule>), id: 7 })
        rules = [created]
        return Response.json(created, { status: 201 })
      },
      'GET /api/alerts/7/history': () => Response.json([]),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.clear(within(form).getByLabelText('Threshold'))
    await actor.clear(within(form).getByLabelText('Check every'))
    await actor.type(within(form).getByLabelText('Check every'), 'often')
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))
    expect(within(form).getByText('Enter a title.')).toBeInTheDocument()
    expect(within(form).getByText('Enter a number.')).toBeInTheDocument()
    expect(within(form).getByText('Enter a duration such as 30s, 5m, 1h or 1d.')).toBeInTheDocument()

    await actor.type(within(form).getByLabelText('Title'), 'Errors')
    await actor.type(within(form).getByLabelText('Threshold'), '3')
    await actor.selectOptions(within(form).getByLabelText('Operator'), '>=')
    await actor.clear(within(form).getByLabelText('Window'))
    await actor.type(within(form).getByLabelText('Window'), '1m')
    await actor.clear(within(form).getByLabelText('Check every'))
    await actor.type(within(form).getByLabelText('Check every'), '10s')
    await actor.click(await within(form).findByRole('checkbox', { name: /Team chat/ }))
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))

    expect(await screen.findByRole('button', { name: 'Errors' })).toBeInTheDocument()
    const sent = body(fetchMock, 'POST', '/api/alerts') as Record<string, unknown>
    expect(sent).toMatchObject({
      title: 'Errors',
      query: "@Level = 'Error'",
      operator: '>=',
      threshold: 3,
      window: '1m',
      interval: '10s',
      suppressFor: '30m',
      muted: false,
      channelIds: [11],
    })
    expect(screen.queryByRole('form', { name: 'New alert rule' })).not.toBeInTheDocument()
  })

  it('creates a rule for new or regressed error groups, with only the fields it uses', async () => {
    const actor = userEvent.setup()
    let rules: AlertRule[] = []
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json(rules),
      'POST /api/alerts': (init) => {
        const created = rule({ ...(JSON.parse(String(init?.body)) as Partial<AlertRule>), id: 7 })
        rules = [created]
        return Response.json(created, { status: 201 })
      },
      'GET /api/alerts/7/history': () => Response.json([]),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.type(within(form).getByLabelText('Title'), 'New errors')
    await actor.selectOptions(within(form).getByLabelText('Fires on'), 'errorGroups')

    expect(within(form).queryByLabelText('Query')).not.toBeInTheDocument()
    expect(within(form).queryByLabelText('Threshold')).not.toBeInTheDocument()
    expect(within(form).queryByLabelText('Suppress for')).not.toBeInTheDocument()
    expect(within(form).queryByRole('group', { name: 'Signals' })).not.toBeInTheDocument()
    await actor.type(within(form).getByLabelText('Service'), ' billing ')
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))

    expect(await screen.findByRole('button', { name: 'New errors' })).toBeInTheDocument()
    expect(body(fetchMock, 'POST', '/api/alerts')).toMatchObject({
      title: 'New errors',
      kind: 'errorGroups',
      service: 'billing',
      environment: null,
      interval: '1m',
      signalIds: [],
    })
    expect(screen.getByText('New or regressed error groups in service billing')).toBeInTheDocument()
  })

  it('narrows a rule by grouped signals and shows how they combine', async () => {
    const actor = userEvent.setup()
    let current = rule({ signalIds: [1] })
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([current]),
      'PUT /api/alerts/1': (init) => {
        current = { ...current, ...(JSON.parse(String(init?.body)) as Partial<AlertRule>) }
        return Response.json(current)
      },
      'GET /api/alerts/1/history': () => Response.json([]),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Edit Error spike' }))
    const form = screen.getByRole('form', { name: 'Edit Error spike' })
    const picker = await within(form).findByRole('group', { name: 'Narrow by signals' })
    // Ungrouped first, then each group under its heading.
    expect(within(picker).getAllByRole('checkbox').map((box) => box.closest('label')!.textContent)).toEqual(['Api', 'Errors', 'Warnings'])
    expect(within(picker).getByRole('group', { name: 'Level' })).toBeInTheDocument()
    expect(within(picker).getByRole('checkbox', { name: 'Errors' })).toBeChecked()
    await actor.click(within(picker).getByRole('checkbox', { name: 'Warnings' }))
    await actor.click(within(picker).getByRole('checkbox', { name: 'Api' }))
    await actor.click(within(form).getByRole('button', { name: 'Save rule' }))

    await waitFor(() => expect(body(fetchMock, 'PUT', '/api/alerts/1')).toMatchObject({ signalIds: [1, 2, 3] }))
    const details = await screen.findByRole('region', { name: 'Error spike' })
    expect(within(details).getByText('Api · Level: Errors or Warnings')).toBeInTheDocument()
  })

  it('sends chosen signals as chosen, and won’t save one deleted meanwhile until it is removed', async () => {
    const actor = userEvent.setup()
    let listed = signals
    let rules: AlertRule[] = []
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json(rules),
      'GET /api/signals': () => Response.json(listed),
      'POST /api/alerts': (init) => {
        const sent = JSON.parse(String(init?.body)) as Partial<AlertRule>
        if (sent.signalIds?.includes(2)) {
          // Someone deleted Warnings after the form listed it.
          listed = signals.filter((s) => s.id !== 2)
          return Response.json({ title: 'Invalid alert rule', errors: { signalIds: ['Signal 2 no longer exists.'] } }, { status: 400 })
        }
        rules = [rule({ ...sent, id: 7 })]
        return Response.json(rules[0], { status: 201 })
      },
      'GET /api/alerts/7/history': () => Response.json([]),
    })
    const posts = () => fetchMock.mock.calls.filter(([url, init]) => String(url) === '/api/alerts' && init?.method === 'POST')

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.type(within(form).getByLabelText('Title'), 'Errors')
    await actor.click(await within(form).findByRole('checkbox', { name: 'Warnings' }))
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))

    // Sent as chosen: the server's refusal reaches the user, and the reloaded list shows what is gone.
    expect(await within(form).findByText('Signal 2 no longer exists.')).toBeInTheDocument()
    expect(body(fetchMock, 'POST', '/api/alerts')).toMatchObject({ signalIds: [2] })
    expect(await within(form).findByText('1 chosen signal no longer exists.')).toBeInTheDocument()
    expect(within(form).queryByRole('checkbox', { name: 'Warnings' })).not.toBeInTheDocument()

    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))
    expect(within(form).getByText('Remove the chosen signals that no longer exist, or the rule would match more than chosen.')).toBeInTheDocument()
    expect(posts()).toHaveLength(1)

    await actor.click(within(form).getByRole('button', { name: 'Remove it' }))
    expect(within(form).queryByText('1 chosen signal no longer exists.')).not.toBeInTheDocument()
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))
    expect(await screen.findByRole('button', { name: 'Errors' })).toBeInTheDocument()
    expect(JSON.parse(String(posts()[1][1]?.body))).toMatchObject({ signalIds: [] })
  })

  it('shows server validation errors next to the field', async () => {
    const actor = userEvent.setup()
    stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'POST /api/alerts': () =>
        Response.json(
          { title: 'Invalid alert rule', errors: { query: ['Alert queries return one number; remove group by.'] }, position: 16, length: 13 },
          { status: 400 },
        ),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.type(within(form).getByLabelText('Title'), 'x')
    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))

    expect(await within(form).findByText('Alert queries return one number; remove group by.')).toBeInTheDocument()
    expect(within(form).getByLabelText('Query')).toHaveAttribute('aria-invalid', 'true')
  })

  it('says when an access policy keeps metric rules from the user', async () => {
    const actor = userEvent.setup()
    const access = (refused: string[], problem: string | null) => () =>
      Response.json({
        enabled: true,
        setupRequired: false,
        user: { userName: 'ed', role: 'Editor', access: { policies: ['P'], filtersRows: true, hidden: [], refused, problem } },
      })
    const filtered = 'Metric rules aren’t available to you: an access policy filters on more than where data was sent from'
    // A policy that can't be applied says why instead, as the server does.
    const broken = 'The access policy “P” can’t be applied.'
    for (const [refused, problem, denied, shown] of [
      [['metrics'], null, filtered, true],
      [['metrics'], 'The access policy “P” can’t be applied.', broken, true],
      [['metrics'], 'The access policy “P” can’t be applied.', filtered, false],
      [[], null, filtered, false],
    ] as const) {
      stubApi('Editor', { 'GET /api/alerts': () => Response.json([]), 'GET /api/auth/state': access([...refused], problem) })
      const { unmount } = renderApp('/alerts')
      await actor.click(await screen.findByRole('button', { name: 'New rule' }))
      const form = screen.getByRole('form', { name: 'New alert rule' })
      await actor.clear(within(form).getByLabelText('Query'))
      await actor.type(within(form).getByLabelText('Query'), 'metric sum(cpu)')
      expect({ refused, denied, shown: within(form).queryByText(denied, { exact: false }) !== null }).toEqual({ refused, denied, shown })
      unmount()
    }
  })

  it('edits, mutes and test-sends a rule', async () => {
    const actor = userEvent.setup()
    let current = rule()
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([current]),
      'PUT /api/alerts/1': (init) => {
        current = { ...current, ...(JSON.parse(String(init?.body)) as Partial<AlertRule>) }
        return Response.json(current)
      },
      'PUT /api/alerts/1/muted': (init) => {
        current = { ...current, muted: (JSON.parse(String(init?.body)) as { muted: boolean }).muted }
        return Response.json(current)
      },
      'POST /api/alerts/1/test': () => Response.json({ ...history[1], id: 3 }),
      'GET /api/alerts/1/history': () => Response.json(history),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Edit Error spike' }))
    const form = screen.getByRole('form', { name: 'Edit Error spike' })
    expect(await within(form).findByRole('checkbox', { name: /Ops mail/ })).toBeChecked()
    expect(within(form).getByRole('checkbox', { name: /Team chat/ })).not.toBeChecked()
    await actor.clear(within(form).getByLabelText('Title'))
    await actor.type(within(form).getByLabelText('Title'), 'Renamed')
    await actor.click(within(form).getByRole('button', { name: 'Save rule' }))
    expect(await screen.findByRole('button', { name: 'Renamed' })).toBeInTheDocument()
    expect(body(fetchMock, 'PUT', '/api/alerts/1')).toMatchObject({ title: 'Renamed', threshold: 3, suppressFor: '5m', channelIds: [10] })

    await actor.click(screen.getByRole('button', { name: 'Mute Renamed' }))
    expect(await screen.findByRole('button', { name: 'Unmute Renamed' })).toBeInTheDocument()
    expect(body(fetchMock, 'PUT', '/api/alerts/1/muted')).toEqual({ muted: true })

    await actor.click(screen.getByRole('button', { name: 'Send test for Renamed' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Test failed: Webhook: HTTP 500')
  })

  it('says when saving makes a rule read as the one saving it', async () => {
    const actor = userEvent.setup()
    const rules = [rule({ runAs: 'ed' }), rule({ id: 2, title: 'Mine', runAs: 'editor' })]
    stubApi('Editor', { 'GET /api/alerts': () => Response.json(rules) })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Edit Error spike' }))
    expect(screen.getByRole('form', { name: 'Edit Error spike' })).toHaveTextContent('This rule reads as ed. Saving it makes it read as you')

    await actor.click(screen.getByRole('button', { name: 'Cancel' }))
    await actor.click(screen.getByRole('button', { name: 'Edit Mine' }))
    expect(screen.getByRole('form', { name: 'Edit Mine' })).not.toHaveTextContent('reads as')
  })

  it('lets Editors set up channels once and test or delete them', async () => {
    const actor = userEvent.setup()
    let list = channels
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([rule()]),
      'GET /api/alerts/channels': () => Response.json(list),
      'POST /api/alerts/channels': (init) => {
        const created = { ...channels[1], ...(JSON.parse(String(init?.body)) as Partial<Channel>), id: 12, ruleIds: [] }
        list = [...list, created]
        return Response.json(created, { status: 201 })
      },
      'POST /api/alerts/channels/11/test': () => Response.json({ delivered: false, error: 'Team chat: HTTP 404: no_service' }),
      'DELETE /api/alerts/channels/10': () =>
        Response.json({ title: 'Rules still notify this channel: Error spike. Remove it from them first.' }, { status: 409 }),
    })
    vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/alerts')
    const table = await screen.findByRole('table', { name: 'Channels' })
    expect(within(table).getByText('hooks.slack.com')).toBeInTheDocument()
    expect(within(table).queryByText(/token/)).not.toBeInTheDocument()
    expect(within(table).getByText('ops@example.com')).toBeInTheDocument()
    expect(within(table).getByText('1 rule')).toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'New channel' }))
    const form = screen.getByRole('form', { name: 'New channel' })
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(within(form).getByText('Enter a name.')).toBeInTheDocument()
    expect(within(form).getByText('Enter at least one email address.')).toBeInTheDocument()

    await actor.type(within(form).getByLabelText('Name'), 'Incidents')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'teams')
    expect(within(form).queryByLabelText('Recipients')).not.toBeInTheDocument()
    expect(within(form).queryByLabelText('Signing secret')).not.toBeInTheDocument()
    await actor.type(within(form).getByLabelText('Webhook URL'), 'https://example.webhook.office.com/x')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(await within(table).findByText('Incidents')).toBeInTheDocument()
    expect(body(fetchMock, 'POST', '/api/alerts/channels')).toEqual({
      name: 'Incidents',
      kind: 'teams',
      url: 'https://example.webhook.office.com/x',
      secret: null,
      recipients: null,
    })

    await actor.click(screen.getByRole('button', { name: 'Send test to Team chat' }))
    expect(await screen.findByText('Test failed: Team chat: HTTP 404: no_service')).toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'Delete Ops mail' }))
    expect(await screen.findByText('Rules still notify this channel: Error spike. Remove it from them first.')).toBeInTheDocument()
  })

  it('asks for a signing secret only for webhooks', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'POST /api/alerts/channels': (init) => Response.json({ ...channels[1], ...(JSON.parse(String(init?.body)) as Partial<Channel>), id: 12 }, { status: 201 }),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New channel' }))
    const form = screen.getByRole('form', { name: 'New channel' })
    await actor.type(within(form).getByLabelText('Name'), 'Hook')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'webhook')
    await actor.type(within(form).getByLabelText('Webhook URL'), 'https://hooks.example.com/x')
    await actor.click(within(form).getByRole('button', { name: 'Generate' }))
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))

    await screen.findByRole('button', { name: 'New channel' })
    const sent = body(fetchMock, 'POST', '/api/alerts/channels') as Record<string, unknown>
    expect(sent).toMatchObject({ name: 'Hook', kind: 'webhook', url: 'https://hooks.example.com/x', recipients: null })
    expect(sent.secret).toMatch(/^[0-9a-f]{64}$/)
  })
  it('lets Editors deliver through a plugin instance', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'GET /api/plugins/notifiers': () =>
        Response.json([
          { id: 4, name: 'Pager', pluginName: 'Webhook', enabled: true },
          { id: 5, name: 'Spare', pluginName: null, enabled: false },
        ]),
      'POST /api/alerts/channels': (init) => Response.json({ ...channels[1], ...(JSON.parse(String(init?.body)) as Partial<Channel>), id: 12 }, { status: 201 }),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New channel' }))
    const form = screen.getByRole('form', { name: 'New channel' })
    await actor.type(within(form).getByLabelText('Name'), 'Paging')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'plugin')
    expect(within(form).queryByLabelText('Webhook URL')).not.toBeInTheDocument()
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(within(form).getByText('Choose a plugin instance.')).toBeInTheDocument()
    expect(within(form).getByRole('option', { name: 'Spare (disabled)' })).toBeInTheDocument()
    await actor.selectOptions(within(form).getByLabelText('Plugin instance'), 'Pager (Webhook)')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))

    await screen.findByRole('button', { name: 'New channel' })
    expect(body(fetchMock, 'POST', '/api/alerts/channels')).toEqual({
      name: 'Paging',
      kind: 'plugin',
      url: null,
      secret: null,
      recipients: null,
      pluginInstanceId: 4,
    })
  })
  it('sets up paging channels with a write-only key, a severity and the region', async () => {
    const actor = userEvent.setup()
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'POST /api/alerts/channels': (init) =>
        Response.json({ ...channels[1], ...(JSON.parse(String(init?.body)) as Partial<Channel>), id: 12, hasToken: true }, { status: 201 }),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New channel' }))
    let form = screen.getByRole('form', { name: 'New channel' })
    await actor.type(within(form).getByLabelText('Name'), 'On call')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'pagerduty')
    expect(within(form).queryByLabelText('Webhook URL')).not.toBeInTheDocument()
    expect(within(form).getByLabelText('Severity')).toHaveValue('error')
    expect(within(form).getByLabelText('Title template')).toHaveAttribute('placeholder', '{{summary}}')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(within(form).getByText('Enter the routing key.')).toBeInTheDocument()

    await actor.type(within(form).getByLabelText('Routing key'), 'R0UTING')
    await actor.selectOptions(within(form).getByLabelText('Severity'), 'critical')
    await actor.type(within(form).getByLabelText('Title template'), '{{{{title}} paged')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    await screen.findByRole('button', { name: 'New channel' })
    expect(body(fetchMock, 'POST', '/api/alerts/channels')).toEqual({
      name: 'On call',
      kind: 'pagerduty',
      url: null,
      secret: null,
      recipients: null,
      token: 'R0UTING',
      severity: 'critical',
      project: null,
      issueType: null,
      labels: null,
      username: null,
      titleTemplate: '{{title}} paged',
      bodyTemplate: null,
    })

    fetchMock.mockClear()
    await actor.click(screen.getByRole('button', { name: 'New channel' }))
    form = screen.getByRole('form', { name: 'New channel' })
    await actor.type(within(form).getByLabelText('Name'), 'Genie')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'opsgenie')
    await actor.type(within(form).getByLabelText('API key'), 'k')
    await actor.selectOptions(within(form).getByLabelText('Region'), 'eu')
    await actor.selectOptions(within(form).getByLabelText('Priority'), 'P1')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    await screen.findByRole('button', { name: 'New channel' })
    expect(body(fetchMock, 'POST', '/api/alerts/channels')).toMatchObject({
      kind: 'opsgenie',
      url: 'https://api.eu.opsgenie.com',
      token: 'k',
      severity: 'P1',
    })
  })

  it('edits an issue channel without showing or resending its token', async () => {
    const actor = userEvent.setup()
    const jira: Channel = {
      ...channels[1],
      id: 13,
      name: 'Tickets',
      kind: 'jira',
      url: 'https://example.atlassian.net',
      hasToken: true,
      project: 'OPS',
      issueType: 'Bug',
      labels: 'alerts',
      username: 'bot@example.com',
      titleTemplate: null,
      bodyTemplate: 'Rule {{rule.name}}',
    }
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'GET /api/alerts/channels': () => Response.json([jira]),
      'PUT /api/alerts/channels/13': (init) => Response.json({ ...jira, ...(JSON.parse(String(init?.body)) as Partial<Channel>) }),
    })

    renderApp('/alerts')
    const table = await screen.findByRole('table', { name: 'Channels' })
    expect(within(table).getByText('Jira issues')).toBeInTheDocument()
    expect(within(table).getByText('example.atlassian.net · OPS')).toBeInTheDocument()
    await actor.click(within(table).getByRole('button', { name: 'Edit Tickets' }))
    const form = screen.getByRole('form', { name: 'Edit Tickets' })
    expect(within(form).getByLabelText('API token')).toHaveValue('')
    expect(within(form).getByLabelText('API token')).toHaveAttribute('placeholder', 'Saved; leave empty to keep it')
    expect(within(form).getByLabelText('Project key')).toHaveValue('OPS')
    await actor.clear(within(form).getByLabelText('Labels'))
    await actor.type(within(form).getByLabelText('Labels'), 'alerts, ops')
    await actor.click(within(form).getByRole('button', { name: 'Save channel' }))

    await screen.findByRole('button', { name: 'New channel' })
    expect(body(fetchMock, 'PUT', '/api/alerts/channels/13')).toEqual({
      name: 'Tickets',
      kind: 'jira',
      url: 'https://example.atlassian.net',
      secret: null,
      recipients: null,
      token: null,
      severity: null,
      project: 'OPS',
      issueType: 'Bug',
      labels: 'alerts, ops',
      username: 'bot@example.com',
      titleTemplate: null,
      bodyTemplate: 'Rule {{rule.name}}',
    })
  })

  it('asks for the token again when the address it goes to changes', async () => {
    const actor = userEvent.setup()
    const pager: Channel = {
      ...channels[1],
      id: 14,
      name: 'Pager',
      kind: 'pagerduty',
      url: null,
      hasToken: true,
      severity: 'error',
      project: null,
      issueType: null,
      labels: null,
      username: null,
      titleTemplate: null,
      bodyTemplate: null,
    }
    stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'GET /api/alerts/channels': () => Response.json([pager]),
    })

    renderApp('/alerts')
    const table = await screen.findByRole('table', { name: 'Channels' })
    await actor.click(within(table).getByRole('button', { name: 'Edit Pager' }))
    const form = screen.getByRole('form', { name: 'Edit Pager' })
    const token = within(form).getByLabelText('Routing key')
    // The service's own address typed out is the same address.
    await actor.type(within(form).getByLabelText('Events API URL'), 'https://events.pagerduty.com/v2/enqueue/')
    expect(token).toHaveAttribute('placeholder', 'Saved; leave empty to keep it')

    await actor.clear(within(form).getByLabelText('Events API URL'))
    await actor.type(within(form).getByLabelText('Events API URL'), 'https://events.example.com/v2/enqueue')
    expect(token).toHaveAttribute('placeholder', 'Re-enter the token')
    expect(within(form).getByText(/The address changed: re-enter the token/)).toBeInTheDocument()
    await actor.click(within(form).getByRole('button', { name: 'Save channel' }))
    expect(within(form).getByText('Enter the token again: it is sent to the new address.')).toBeInTheDocument()

    // Another kind starts without the URL meant for this one.
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'slack')
    expect(within(form).getByLabelText('Webhook URL')).toHaveValue('')
  })

  it('flags channels imported from templates that still need their secret', async () => {
    stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'GET /api/alerts/channels': () =>
        Response.json([
          { ...channels[1], url: null, needsSecret: 'url' },
          { ...channels[0], id: 15, name: 'Pager', kind: 'pagerduty', recipients: null, hasToken: false, needsSecret: 'token' },
          { ...channels[0], needsSecret: null },
        ] satisfies Channel[]),
    })

    renderApp('/alerts')
    const table = await screen.findByRole('table', { name: 'Channels' })
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((row) => within(row).getAllByRole('cell')[0].textContent)).toEqual(['Team chatNeeds URL', 'PagerNeeds token', 'Ops mail'])
  })

  it('asks for the repository, site and project of issue channels', async () => {
    const actor = userEvent.setup()
    stubApi('Editor', { 'GET /api/alerts': () => Response.json([]) })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New channel' }))
    const form = screen.getByRole('form', { name: 'New channel' })
    await actor.type(within(form).getByLabelText('Name'), 'Issues')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'github')
    await actor.type(within(form).getByLabelText('Repository'), 'just-a-name')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(within(form).getByText('Enter the repository as owner/name.')).toBeInTheDocument()
    expect(within(form).getByText('Enter a token.')).toBeInTheDocument()

    await actor.selectOptions(within(form).getByLabelText('Kind'), 'jira')
    await actor.click(within(form).getByRole('button', { name: 'Create channel' }))
    expect(within(form).getByText('Enter your Jira site’s address.')).toBeInTheDocument()
    expect(within(form).getByText('Enter an API token or a personal access token.')).toBeInTheDocument()
  })

  it('shows a grouped rule per group, with history by group, and lets Editors mute one group', async () => {
    const actor = userEvent.setup()
    const group = (id: string, name: string, status: 'ok' | 'firing', muted = false): AlertGroup => ({
      id,
      name,
      values: { '@Service': name.slice('@Service = '.length) },
      status,
      lastValue: status === 'firing' ? 12 : 1,
      lastSeenAt: '2026-12-03T12:00:00Z',
      firingSince: status === 'firing' ? '2026-12-03T11:59:00Z' : null,
      lastNotifiedAt: null,
      muted,
    })
    let groups = [group('a'.repeat(32), '@Service = api', 'firing'), group('b'.repeat(32), '@Service = web', 'ok')]
    const grouped = rule({
      query: "select count(*) where @Level = 'Error' group by @Service",
      state: { ...rule().state, groups: { count: 2, firing: 1, capped: true } },
    })
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json([grouped]),
      'GET /api/alerts/1/history': () =>
        Response.json([
          { id: 3, at: '2026-12-03T11:59:00Z', kind: 'fired', value: 12, delivery: 'sent', detail: null, groupId: 'a'.repeat(32), groupName: '@Service = api' },
          { id: 2, at: '2026-12-03T11:58:00Z', kind: 'capped', value: null, delivery: 'none', detail: 'More than 100 groups', groupId: null, groupName: null },
        ]),
      [`GET /api/alerts/1/history?group=${'b'.repeat(32)}`]: () => Response.json([]),
      'GET /api/alerts/1/groups': () => Response.json(groups),
      [`PUT /api/alerts/1/groups/${'a'.repeat(32)}/muted`]: () => {
        groups = [{ ...groups[0], muted: true }, groups[1]]
        return Response.json(groups[0])
      },
      [`DELETE /api/alerts/1/groups/${'b'.repeat(32)}`]: () => {
        groups = groups.filter((g) => g.id !== 'b'.repeat(32))
        return new Response(null, { status: 204 })
      },
    })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)

    renderApp('/alerts')

    const row = (await screen.findByRole('button', { name: 'Error spike' })).closest('tr')!
    expect(within(row).getByText('1 of 2 groups firing')).toBeInTheDocument()
    expect(within(row).getByText('Too many groups')).toBeInTheDocument()

    await actor.click(within(row).getByRole('button', { name: 'Error spike' }))
    const table = await screen.findByRole('table', { name: 'Groups of Error spike' })
    const [, api, web] = within(table).getAllByRole('row')
    expect(within(api).getByText('@Service = api')).toBeInTheDocument()
    expect(within(api).getByText('Firing')).toBeInTheDocument()
    expect(within(api).getByText('12')).toBeInTheDocument()
    expect(within(web).getByText('OK')).toBeInTheDocument()
    expect(screen.getByText(/more groups than are evaluated per rule/)).toBeInTheDocument()

    const history = await screen.findByRole('table', { name: 'History of Error spike' })
    expect(within(history).getAllByText('@Service = api').length).toBe(1)
    expect(within(history).getByText('Too many groups')).toBeInTheDocument()

    await actor.click(within(api).getByRole('button', { name: 'Mute @Service = api' }))
    expect(body(fetchMock, 'PUT', `/api/alerts/1/groups/${'a'.repeat(32)}/muted`)).toEqual({ muted: true })
    expect(await within(table).findByRole('button', { name: 'Unmute @Service = api' })).toBeInTheDocument()

    await actor.selectOptions(screen.getByRole('combobox', { name: 'Show history of' }), '@Service = web')
    expect(await screen.findByText(/Nothing yet/)).toBeInTheDocument()

    // Removing a group asks first; declined, nothing is sent.
    await actor.click(within(web).getByRole('button', { name: 'Remove @Service = web' }))
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('no resolve is sent'))
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
    confirm.mockReturnValue(true)
    await actor.click(within(web).getByRole('button', { name: 'Remove @Service = web' }))
    await waitFor(() => expect(within(table).queryByText('@Service = web')).not.toBeInTheDocument())
    expect(fetchMock.mock.calls.some(([u, init]) => String(u) === `/api/alerts/1/groups/${'b'.repeat(32)}` && init?.method === 'DELETE')).toBe(true)
  })

  it('labels and narrows the history by the groups in it, also ones no longer tracked', async () => {
    const actor = userEvent.setup()
    const old = 'c'.repeat(32)
    const entry = { id: 5, at: '2026-12-03T11:59:00Z', kind: 'resolved', value: 0, delivery: 'sent', detail: null, groupId: old, groupName: '@Service = old' }
    // Ungrouped now: no groups to list, but its history still has the old group's entries.
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([rule()]),
      'GET /api/alerts/1/history': () => Response.json([entry]),
      [`GET /api/alerts/1/history?group=${old}`]: () => Response.json([entry]),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Error spike' }))
    const history = await screen.findByRole('table', { name: 'History of Error spike' })
    expect(within(history).getByRole('columnheader', { name: 'Group' })).toBeInTheDocument()

    await actor.selectOptions(screen.getByRole('combobox', { name: 'Show history of' }), '@Service = old')
    expect(screen.getByRole('combobox', { name: 'Show history of' })).toHaveValue(old)
    expect(await within(await screen.findByRole('table', { name: 'History of Error spike' })).findByText('@Service = old')).toBeInTheDocument()
  })

  // Three hourly windows: the second (54 where 4 is usual) deviates.
  const chart = (overrides: Partial<AnomalyChart> = {}): AnomalyChart => ({
    window: '1h',
    sensitivity: 3,
    direction: 'both',
    minDeviation: 0,
    status: 'ready',
    message: null,
    historyFrom: '2026-11-12T00:00:00Z',
    readyAt: '2026-11-19T00:00:00Z',
    learnedAt: '2026-12-03T12:00:00Z',
    learnedFrom: '2026-11-12T00:00:00Z',
    groups: [{ id: '', name: null }],
    group: '',
    points: {
      times: [Date.UTC(2026, 11, 3, 2), Date.UTC(2026, 11, 3, 3), Date.UTC(2026, 11, 3, 4)],
      values: [4, 54, 5],
      expected: [4, 4, 4],
      lower: [0, 0, 0],
      upper: [10, 10, 10],
      anomalies: [false, true, false],
    },
    shortened: false,
    capped: false,
    ...overrides,
  })

  const anomaly = (overrides: Partial<AlertAnomaly['baseline']> = {}): AlertAnomaly => ({
    sensitivity: 3,
    direction: 'both',
    minHistory: '7d',
    minDeviation: 0,
    baseline: {
      status: 'ready',
      refreshedAt: '2026-12-03T12:00:00Z',
      error: null,
      series: 1,
      ready: 1,
      readyAt: null,
      learnedFrom: '2026-11-12T00:00:00Z',
      shortened: false,
      needs: null,
      ...overrides,
    },
  })

  it('creates an anomaly rule, previewing its baseline first', async () => {
    const actor = userEvent.setup()
    let rules: AlertRule[] = []
    const fetchMock = stubApi('Editor', {
      'GET /api/alerts': () => Response.json(rules),
      'POST /api/alerts/preview': () => Response.json(chart({ direction: 'above', sensitivity: 4 })),
      'POST /api/alerts': (init) => {
        const sent = JSON.parse(String(init?.body)) as AlertRule & { anomaly: object }
        const created = rule({ ...sent, id: 7, anomaly: { ...anomaly({ status: 'pending' }), ...sent.anomaly } })
        rules = [created]
        return Response.json(created, { status: 201 })
      },
      'GET /api/alerts/7/history': () => Response.json([]),
      'GET /api/alerts/7/anomaly?days=3': () => Response.json(chart({ status: 'pending', message: 'The baseline hasn’t been learned yet.', points: null, groups: [] })),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.click(within(form).getByRole('radio', { name: 'Deviates from baseline' }))
    expect(within(form).queryByLabelText('Threshold')).not.toBeInTheDocument()

    await actor.type(within(form).getByLabelText('Title'), 'Unusual errors')
    await actor.clear(within(form).getByLabelText('Window'))
    await actor.type(within(form).getByLabelText('Window'), '1h')
    await actor.clear(within(form).getByLabelText('Sensitivity'))
    await actor.type(within(form).getByLabelText('Sensitivity'), '0')
    await actor.click(within(form).getByRole('button', { name: 'Preview' }))
    expect(within(form).getByText('Enter a number from 0.5 to 50.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([u]) => String(u) === '/api/alerts/preview')).toBe(false)

    await actor.clear(within(form).getByLabelText('Sensitivity'))
    await actor.type(within(form).getByLabelText('Sensitivity'), '4')
    await actor.selectOptions(within(form).getByLabelText('Direction'), 'above')
    await actor.click(within(form).getByRole('button', { name: 'Preview' }))

    // The preview charts the value, the expected value and the band, and marks what would have fired.
    const preview = await within(form).findByRole('region', { name: 'Preview' })
    expect(within(preview).getByRole('img', { name: /3 windows of 1h .+; 1 deviates from the band of 4 spreads/ })).toBeInTheDocument()
    expect(within(preview).getByText(/only values above it fire/)).toBeInTheDocument()
    expect(body(fetchMock, 'POST', '/api/alerts/preview')).toEqual({
      query: "@Level = 'Error'",
      window: '1h',
      anomaly: { sensitivity: 4, direction: 'above', minHistory: '14d', minDeviation: 0 },
      signalIds: [],
      group: null,
      days: 3,
    })
    await waitFor(() => expect(plots.length).toBeGreaterThan(0))
    const plot = plots[plots.length - 1]
    expect(plot.options.bands).toEqual([{ series: [3, 4], fill: expect.any(String) }])
    expect(plot.options.series.map((s) => s.label)).toEqual([undefined, 'Value', 'Expected', 'Upper', 'Lower', 'Anomaly'])
    expect(plot.data.slice(1)).toEqual([
      [4, 54, 5],
      [4, 4, 4],
      [10, 10, 10],
      [0, 0, 0],
      [null, 54, null],
    ])

    await actor.click(within(form).getByRole('button', { name: 'Create rule' }))
    expect(await screen.findByRole('button', { name: 'Unusual errors' })).toBeInTheDocument()
    expect(body(fetchMock, 'POST', '/api/alerts')).toMatchObject({
      title: 'Unusual errors',
      window: '1h',
      anomaly: { sensitivity: 4, direction: 'above', minHistory: '14d', minDeviation: 0 },
    })
    const row = screen.getByRole('button', { name: 'Unusual errors' }).closest('tr')!
    expect(within(row).getByText('deviates > 4× spread (above) in 1h')).toBeInTheDocument()
    expect(within(row).getByText('Baseline pending')).toBeInTheDocument()
  })

  it('says why the server refuses anomaly rules', async () => {
    const actor = userEvent.setup()
    const refused = 'Anomaly rules learn from at least 2 days of history, but Query:MaxRange allows only 1d.'
    stubApi('Editor', {
      'GET /api/alerts': () => Response.json([]),
      'POST /api/alerts/preview': () => Response.json({ title: 'Invalid preview', errors: { anomaly: [refused] } }, { status: 400 }),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'New rule' }))
    const form = screen.getByRole('form', { name: 'New alert rule' })
    await actor.click(within(form).getByRole('radio', { name: 'Deviates from baseline' }))
    await actor.click(within(form).getByRole('button', { name: 'Preview' }))
    expect(await within(form).findByText(refused)).toBeInTheDocument()
  })

  it('shows an anomaly rule’s baseline: learning, what it expected, and the band over the days chosen', async () => {
    const actor = userEvent.setup()
    const learning = rule({
      id: 2,
      title: 'New service',
      window: '1h',
      anomaly: anomaly({ status: 'learning', readyAt: '2026-12-08T00:00:00Z', ready: 0 }),
    })
    const ready = rule({ window: '1h', anomaly: anomaly(), state: { ...rule().state, lastValue: 54, lastExpected: 4 } })
    const fetchMock = stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([ready, learning]),
      'GET /api/alerts/1/history': () => Response.json(history),
      'GET /api/alerts/1/anomaly?days=3': () => Response.json(chart()),
      'GET /api/alerts/1/anomaly?days=7': () => Response.json(chart()),
    })

    renderApp('/alerts')
    const learningRow = (await screen.findByRole('button', { name: 'New service' })).closest('tr')!
    expect(within(learningRow).getByText('Learning')).toBeInTheDocument()
    const row = screen.getByRole('button', { name: 'Error spike' }).closest('tr')!
    expect(within(row).getByText('deviates > 3× spread (above or below) in 1h')).toBeInTheDocument()
    expect(within(row).queryByText('Learning')).not.toBeInTheDocument()

    await actor.click(within(row).getByRole('button', { name: 'Error spike' }))
    expect(await screen.findByText(/^Learned .+: ready\. Needs 7d of history to fire\.$/)).toBeInTheDocument()
    expect(screen.getByText('4 at the last check (value 54)')).toBeInTheDocument()
    const section = await screen.findByRole('region', { name: 'Value and baseline' })
    expect(within(section).getByRole('img', { name: /1 deviates/ })).toBeInTheDocument()

    // A theme change draws the chart again, in the new colours.
    await waitFor(() => expect(plots.some((p) => p.options.bands !== undefined)).toBe(true))
    const drawn = plots.length
    document.documentElement.classList.add('theme-test')
    await waitFor(() => expect(plots.length).toBeGreaterThan(drawn))
    const themed = plots.length
    document.documentElement.classList.remove('theme-test')
    await waitFor(() => expect(plots.length).toBeGreaterThan(themed))

    // Other changes to the root element (an inline style, say) don't.
    const settled = plots.length
    document.documentElement.style.setProperty('overflow', 'hidden')
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(plots.length).toBe(settled)
    document.documentElement.style.removeProperty('overflow')

    await actor.selectOptions(within(section).getByRole('combobox', { name: 'Days shown' }), '7')
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u) === '/api/alerts/1/anomaly?days=7')).toBe(true))
  })

  it('says when a series’ history was cut short, and how much it learned from', async () => {
    const actor = userEvent.setup()
    const shortened = rule({
      window: '10m',
      anomaly: anomaly({ status: 'learning', ready: 0, readyAt: '2026-12-04T12:00:00Z', learnedFrom: '2026-11-27T12:00:00Z', shortened: true }),
    })
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([shortened]),
      'GET /api/alerts/1/history': () => Response.json(history),
      'GET /api/alerts/1/anomaly?days=3': () => Response.json(chart({ status: 'learning', learnedFrom: '2026-11-27T12:00:00Z', shortened: true })),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Error spike' }))
    expect(await screen.findByText(/^Learning: only the last 6 days of history fit in what one refresh reads/)).toBeInTheDocument()
    const section = await screen.findByRole('region', { name: 'Value and baseline' })
    expect(within(section).getByText(/learned from the last 6 days only\./)).toBeInTheDocument()
  })

  it('says when a rule needs less history than it sets, as no more can be read', async () => {
    const actor = userEvent.setup()
    const limited = rule({ window: '1h', anomaly: { ...anomaly({ needs: '6d' }), minHistory: '14d' } })
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([limited]),
      'GET /api/alerts/1/history': () => Response.json(history),
      'GET /api/alerts/1/anomaly?days=3': () => Response.json(chart()),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Error spike' }))
    expect(
      await screen.findByText(/^Learned .+: ready\. Needs 6d of history to fire \(of the 14d set: no more can be read\)\.$/),
    ).toBeInTheDocument()
  })

  it('says why a baseline couldn’t be learned, and not what it would need', async () => {
    const actor = userEvent.setup()
    const error = 'Anomaly rules learn from at least 2 days of history, but rules read under access policies read only 1d. An Admin can turn on Storage:Archive:RestrictedReads.'
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([rule({ window: '1h', anomaly: anomaly({ status: 'error', error, series: 0, ready: 0 }) })]),
      'GET /api/alerts/1/history': () => Response.json(history),
      'GET /api/alerts/1/anomaly?days=3': () => Response.json(chart({ status: 'error', message: error })),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Error spike' }))
    expect(await screen.findByText(`Couldn’t learn it: ${error}`)).toBeInTheDocument()
    expect(screen.queryByText(/Needs .* of history to fire/)).not.toBeInTheDocument()
  })

  it('says why the baseline chart can’t be drawn when the rule’s signals have grown too large', async () => {
    const actor = userEvent.setup()
    const reason = 'The selected signals and the query are too large to run together: 10,412 terms, at most 10,000.'
    stubApi('Viewer', {
      'GET /api/alerts': () => Response.json([rule({ window: '1h', anomaly: anomaly() })]),
      'GET /api/alerts/1/history': () => Response.json(history),
      'GET /api/alerts/1/anomaly?days=3': () =>
        Response.json({ title: 'Signals and filter too large', detail: reason, code: 'signals_too_large', errors: { signals: [reason] } }, { status: 400 }),
    })

    renderApp('/alerts')
    await actor.click(await screen.findByRole('button', { name: 'Error spike' }))
    expect(await screen.findByRole('alert')).toHaveTextContent(reason)
  })
})
