import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { AlertHistoryEntry, AlertRule, Role } from '@/lib/api'

type Handler = (init: RequestInit | undefined) => Response

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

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
  hasWebhook: true,
  webhookUrl: 'https://hooks.example.com/a',
  webhookSecret: null,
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
      'GET /api/alerts': () => Response.json([rule({ muted: true, webhookUrl: null })]),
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
    await actor.type(within(form).getByLabelText('Webhook URL'), 'https://hooks.example.com/x')
    await actor.click(within(form).getByRole('button', { name: 'Generate' }))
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
      webhookUrl: 'https://hooks.example.com/x',
    })
    expect(sent.webhookSecret).toMatch(/^[0-9a-f]{64}$/)
    expect(screen.queryByRole('form', { name: 'New alert rule' })).not.toBeInTheDocument()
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
    expect(within(form).getByLabelText('Webhook URL')).toHaveValue('https://hooks.example.com/a')
    await actor.clear(within(form).getByLabelText('Title'))
    await actor.type(within(form).getByLabelText('Title'), 'Renamed')
    await actor.click(within(form).getByRole('button', { name: 'Save rule' }))
    expect(await screen.findByRole('button', { name: 'Renamed' })).toBeInTheDocument()
    expect(body(fetchMock, 'PUT', '/api/alerts/1')).toMatchObject({ title: 'Renamed', threshold: 3, suppressFor: '5m' })

    await actor.click(screen.getByRole('button', { name: 'Mute Renamed' }))
    expect(await screen.findByRole('button', { name: 'Unmute Renamed' })).toBeInTheDocument()
    expect(body(fetchMock, 'PUT', '/api/alerts/1/muted')).toEqual({ muted: true })

    await actor.click(screen.getByRole('button', { name: 'Send test for Renamed' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Test failed: Webhook: HTTP 500')
  })
})
