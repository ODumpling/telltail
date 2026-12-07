import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { Retention, RetentionRun } from '@/lib/api'

const run: RetentionRun = {
  startedAt: '2026-12-03T12:00:00Z',
  finishedAt: '2026-12-03T12:00:02Z',
  eventsCutoff: '2026-11-26T12:00:00Z',
  segmentsDeleted: 1,
  rowsDeleted: 250,
  bytesDeleted: 4096,
  auditEntriesDeleted: 0,
  error: null,
}

function stubRetention(initial: Retention, handlers: { put?: (body: unknown) => Response | Promise<Response> } = {}) {
  let current = initial
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/retention' && method === 'GET') return Response.json(current)
    if (url === '/api/retention' && method === 'PUT') {
      const body = JSON.parse(String(init?.body)) as Retention
      if (handlers.put) return handlers.put(body)
      current = { ...current, ...body }
      return Response.json(current)
    }
    if (url === '/api/retention/run' && method === 'POST') return Response.json(run)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const calls = (fetchMock: ReturnType<typeof stubRetention>, method: string, url: string) =>
  fetchMock.mock.calls.filter(([input, init]) => String(input) === url && (init?.method ?? 'GET') === method)

describe('Settings > Retention', () => {
  it('shows the saved policy and saves new limits, empty meaning keep forever', async () => {
    const user = userEvent.setup()
    const fetchMock = stubRetention({ eventsDays: 30, spansDays: null, auditDays: 365, lastRun: null })

    renderApp('/settings/retention')

    const events = await screen.findByLabelText('Events')
    const spans = screen.getByLabelText('Spans')
    expect(screen.getByRole('link', { name: 'Retention' })).toHaveAttribute('aria-current', 'page')
    expect(events).toHaveValue('30')
    expect(spans).toHaveValue('')
    expect(spans).toHaveAttribute('placeholder', 'Keep forever')
    expect(screen.getByText('Retention hasn’t run since the server started.')).toBeInTheDocument()

    await user.clear(events)
    await user.type(events, '7')
    await user.type(spans, '14')
    await user.type(screen.getByLabelText('Metrics'), '2')
    await user.type(screen.getByLabelText('Profiles'), '4')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    const [put] = calls(fetchMock, 'PUT', '/api/retention')
    expect(JSON.parse(String(put[1]?.body))).toEqual({ eventsDays: 7, spansDays: 14, metricsDays: 2, profilesDays: 4, auditDays: 365 })
    expect(put[1]?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })

    await user.clear(screen.getByLabelText('Events'))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await screen.findByRole('status')
    expect(JSON.parse(String(calls(fetchMock, 'PUT', '/api/retention')[1][1]?.body))).toEqual({
      eventsDays: null,
      spansDays: 14,
      metricsDays: 2,
      profilesDays: 4,
      auditDays: 365,
    })
  })

  it('rejects days that are not a whole number in range without saving', async () => {
    const user = userEvent.setup()
    const fetchMock = stubRetention({ eventsDays: null, spansDays: null, auditDays: 365, lastRun: null })

    renderApp('/settings/retention')

    await user.type(await screen.findByLabelText('Events'), '0')
    await user.type(screen.getByLabelText('Spans'), '1.5')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(screen.getByLabelText('Events')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByLabelText('Spans')).toHaveAccessibleDescription(/Enter a whole number of days from 1 to 36,500/)
    expect(calls(fetchMock, 'PUT', '/api/retention')).toHaveLength(0)
  })

  it('shows server validation errors on the field', async () => {
    const user = userEvent.setup()
    stubRetention(
      { eventsDays: null, spansDays: null, auditDays: 365, lastRun: null },
      { put: () => Response.json({ errors: { eventsDays: ['Too long.'] } }, { status: 400 }) },
    )

    renderApp('/settings/retention')

    await user.type(await screen.findByLabelText('Events'), '5')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Too long.')).toBeInTheDocument()
    expect(screen.getByLabelText('Events')).toHaveAttribute('aria-invalid', 'true')
  })

  it('runs retention on demand and shows what it deleted', async () => {
    const user = userEvent.setup()
    const fetchMock = stubRetention({ eventsDays: 7, spansDays: null, auditDays: 365, lastRun: null })

    renderApp('/settings/retention')

    await user.click(await screen.findByRole('button', { name: 'Run now' }))

    expect(await screen.findByText(/deleted 1 segment \(250 events, 4\.0 KB\)/)).toBeInTheDocument()
    expect(calls(fetchMock, 'POST', '/api/retention/run')).toHaveLength(1)
  })

  it('disables Run now while a save is pending', async () => {
    const user = userEvent.setup()
    let finishSave: (response: Response) => void = () => {}
    stubRetention(
      { eventsDays: 7, spansDays: null, auditDays: 365, lastRun: null },
      { put: () => new Promise<Response>((resolve) => (finishSave = resolve)) },
    )

    renderApp('/settings/retention')

    await user.type(await screen.findByLabelText('Spans'), '3')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('button', { name: 'Saving…' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Run now' })).toBeDisabled()
    finishSave(Response.json({ eventsDays: 7, spansDays: 3, auditDays: 365, lastRun: null }))
    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(screen.getByRole('button', { name: 'Run now' })).toBeEnabled()
  })

  it('edits per-filter event rules and saves them in order', async () => {
    const user = userEvent.setup()
    const fetchMock = stubRetention({
      eventsDays: 30,
      spansDays: null,
      auditDays: 365,
      lastRun: null,
      eventRules: [{ filter: "@Level = 'Debug'", days: 3 }],
      eventRulesSupported: true,
    })

    renderApp('/settings/retention')

    expect(await screen.findByLabelText('Rule 1 filter')).toHaveValue("@Level = 'Debug'")
    expect(screen.getByLabelText('Rule 1 days')).toHaveValue('3')

    await user.click(screen.getByRole('button', { name: 'Add rule' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(screen.getByLabelText('Rule 2 filter')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByLabelText('Rule 2 days')).toHaveAccessibleDescription(/Enter a whole number of days/)
    expect(calls(fetchMock, 'PUT', '/api/retention')).toHaveLength(0)

    await user.type(screen.getByLabelText('Rule 2 filter'), "@Level = 'Error'")
    await user.type(screen.getByLabelText('Rule 2 days'), '90')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(JSON.parse(String(calls(fetchMock, 'PUT', '/api/retention')[0][1]?.body))).toEqual({
      eventsDays: 30,
      spansDays: null,
      metricsDays: null,
      profilesDays: null,
      auditDays: 365,
      eventRules: [
        { filter: "@Level = 'Debug'", days: 3 },
        { filter: "@Level = 'Error'", days: 90 },
      ],
    })

    await user.click(screen.getByRole('button', { name: 'Remove rule 1' }))
    expect(screen.getByLabelText('Rule 1 filter')).toHaveValue("@Level = 'Error'")
    expect(screen.queryByLabelText('Rule 2 filter')).not.toBeInTheDocument()
  })

  it('shows a rule the server rejects on its field', async () => {
    const user = userEvent.setup()
    stubRetention(
      { eventsDays: null, spansDays: null, auditDays: 365, lastRun: null, eventRules: [], eventRulesSupported: true },
      { put: () => Response.json({ errors: { 'eventRules[0].filter': ['Expected a value.'] } }, { status: 400 }) },
    )

    renderApp('/settings/retention')

    await user.click(await screen.findByRole('button', { name: 'Add rule' }))
    await user.type(screen.getByLabelText('Rule 1 filter'), '@Level =')
    await user.type(screen.getByLabelText('Rule 1 days'), '3')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByText('Expected a value.')).toBeInTheDocument()
    expect(screen.getByLabelText('Rule 1 filter')).toHaveAccessibleDescription('Expected a value.')
  })

  it('hides event rules where the storage can’t apply them', async () => {
    stubRetention({ eventsDays: 30, spansDays: null, auditDays: 365, lastRun: null, eventRules: [], eventRulesSupported: false })

    renderApp('/settings/retention')

    await screen.findByLabelText('Events')
    expect(screen.queryByRole('button', { name: 'Add rule' })).not.toBeInTheDocument()
  })

  it('reports segments rewritten by rules', async () => {
    stubRetention({
      eventsDays: 7,
      spansDays: null,
      auditDays: 365,
      lastRun: { ...run, segmentsDeleted: 0, segmentsRewritten: 2, rowsDeleted: 40 },
    })

    renderApp('/settings/retention')

    expect(await screen.findByText(/rewrote 2 segments \(40 events, 4\.0 KB\)/)).toBeInTheDocument()
  })

  it('shows a failed run as an error', async () => {
    stubRetention({ eventsDays: 7, spansDays: null, auditDays: 365, lastRun: { ...run, error: 'disk on fire' } })

    renderApp('/settings/retention')

    expect(await screen.findByRole('alert')).toHaveTextContent('failed: disk on fire')
  })
})
