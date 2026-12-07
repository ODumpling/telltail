import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { AssistantSettings, LogEvent, Span } from '@/lib/api'
import { editorText } from '@/test/editor'

const eventId = '0193a5c2-7d1e-7c3a-8f00-123456789abc'
const traceId = '4bf92f3577b34da6a3ce929d0e0e4736'

const stored: LogEvent = {
  id: eventId,
  timestamp: '2026-12-03T10:00:00Z',
  ingestedAt: '2026-12-03T10:00:00Z',
  level: 'Error',
  messageTemplate: 'Checkout failed',
  message: 'Checkout failed',
  templateHash: 1,
  exception: null,
  service: 'checkout',
  environment: null,
  traceId: null,
  spanId: null,
  attributes: {},
  resource: {},
  apiKeyId: null,
}

const rootSpan: Span = {
  traceId,
  spanId: '0000000000000001',
  parentSpanId: null,
  name: 'GET /orders',
  kind: 'Server',
  start: '2026-12-03T12:00:00Z',
  durationNs: 1_000_000,
  status: 'Error',
  statusMessage: null,
  ingestedAt: '2026-12-03T12:00:01Z',
  service: 'checkout',
  environment: null,
  attributes: {},
  events: [],
  links: [],
  resource: {},
  apiKeyId: null,
}

type Handler = (init: RequestInit | undefined) => Response

/** `/api/assistant` answers `status`; `routes` match by method and path prefix, e.g. `POST /api/assistant/query`. */
function stubApi(status: { enabled: boolean; dataSharing: boolean }, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/assistant') return Response.json(status)
    const match = Object.keys(routes).find((key) => {
      const [m, path] = key.split(' ')
      return m === method && url.startsWith(path)
    })
    if (match) return routes[match](init)
    if (url.endsWith('/computed')) return Response.json([])
    if (url.startsWith('/api/events/')) return Response.json(stored)
    if (url.startsWith('/api/events')) return Response.json({ events: [stored] })
    if (url.startsWith(`/api/traces/${traceId}`)) return Response.json({ traceId, spans: [rootSpan], truncated: false })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const posts = (fetchMock: ReturnType<typeof stubApi>, path: string) =>
  fetchMock.mock.calls.filter(([url, init]) => String(url) === path && init?.method === 'POST').map(([, init]) => JSON.parse(String(init!.body)))

const filtered = (fetchMock: ReturnType<typeof stubApi>) => fetchMock.mock.calls.filter(([url]) => /^\/api\/events\?.*filter=/.test(String(url)))

describe('Assistant', () => {
  it('shows no Ask, Explain this error or Explain while it is off', async () => {
    stubApi({ enabled: false, dataSharing: false })
    renderApp(`/events?event=${eventId}`)

    const details = within(await screen.findByRole('complementary', { name: 'Event details' }))
    await details.findByText('checkout')
    expect(screen.queryByRole('button', { name: 'Ask' })).not.toBeInTheDocument()
    expect(details.queryByRole('button', { name: /Explain/ })).not.toBeInTheDocument()
  })

  it('puts the proposed query in the box without running it', async () => {
    const proposed = "@Level = 'Error' and @Service = 'checkout'"
    const fetchMock = stubApi(
      { enabled: true, dataSharing: false },
      { 'POST /api/assistant/query': () => Response.json({ query: proposed, explanation: 'Errors from checkout.' }) },
    )
    const user = userEvent.setup()
    renderApp('/events')

    await user.click(await screen.findByRole('button', { name: 'Ask' }))
    const panel = within(screen.getByRole('region', { name: 'Ask the assistant' }))
    await user.type(panel.getByLabelText('Describe what you’re looking for'), 'checkout errors')
    await user.click(panel.getByRole('button', { name: 'Write query' }))

    expect(await panel.findByTestId('proposed-query')).toHaveTextContent(proposed)
    expect(panel.getByText('Errors from checkout.')).toBeInTheDocument()
    expect(posts(fetchMock, '/api/assistant/query')).toEqual([{ question: 'checkout errors', target: 'events' }])

    await user.click(panel.getByRole('button', { name: 'Use this query' }))
    await waitFor(() => expect(editorText()).toBe(proposed))
    expect(screen.queryByRole('region', { name: 'Ask the assistant' })).not.toBeInTheDocument()
    expect(filtered(fetchMock)).toHaveLength(0)

    await user.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(filtered(fetchMock)).toHaveLength(1))
    expect(new URL(String(filtered(fetchMock)[0][0]), 'http://x').searchParams.get('filter')).toBe(proposed)
  })

  it('shows why the assistant couldn’t write a query', async () => {
    stubApi(
      { enabled: true, dataSharing: false },
      {
        'POST /api/assistant/query': () =>
          Response.json({ title: 'The assistant couldn’t write a query that parses. Try rephrasing the question.', status: 422 }, { status: 422 }),
      },
    )
    const user = userEvent.setup()
    renderApp('/traces')

    await user.click(await screen.findByRole('button', { name: 'Ask' }))
    const panel = within(screen.getByRole('region', { name: 'Ask the assistant' }))
    await user.type(panel.getByLabelText('Describe what you’re looking for'), 'slow ones')
    await user.click(panel.getByRole('button', { name: 'Write query' }))

    expect(await panel.findByRole('alert')).toHaveTextContent('couldn’t write a query that parses')
    expect(panel.queryByRole('button', { name: 'Use this query' })).not.toBeInTheDocument()
  })

  it('shows Explain on events only with data sharing on', async () => {
    stubApi({ enabled: true, dataSharing: false })
    renderApp(`/events?event=${eventId}`)

    const details = within(await screen.findByRole('complementary', { name: 'Event details' }))
    await details.findByText('checkout')
    expect(await screen.findByRole('button', { name: 'Ask' })).toBeInTheDocument()
    expect(details.queryByRole('button', { name: 'Explain this event' })).not.toBeInTheDocument()
  })

  it('explains an event after saying it is sent', async () => {
    const fetchMock = stubApi(
      { enabled: true, dataSharing: true },
      { 'POST /api/assistant/explain': () => Response.json({ explanation: 'The payment provider timed out.' }) },
    )
    const user = userEvent.setup()
    renderApp(`/events?event=${eventId}`)

    const details = within(await screen.findByRole('complementary', { name: 'Event details' }))
    const explain = await details.findByRole('button', { name: 'Explain this event' })
    expect(details.getByText(/Sends this event, with redaction applied/)).toBeInTheDocument()
    expect(posts(fetchMock, '/api/assistant/explain')).toHaveLength(0)

    await user.click(explain)

    expect(await details.findByText('The payment provider timed out.')).toBeInTheDocument()
    expect(posts(fetchMock, '/api/assistant/explain')).toEqual([{ eventId }])
  })

  it('explains a trace', async () => {
    const fetchMock = stubApi(
      { enabled: true, dataSharing: true },
      { 'POST /api/assistant/explain': () => Response.json({ explanation: 'The order lookup failed.' }) },
    )
    const user = userEvent.setup()
    renderApp(`/traces/${traceId}`)

    await user.click(await screen.findByRole('button', { name: 'Explain this trace' }))

    expect(await screen.findByText('The order lookup failed.')).toBeInTheDocument()
    expect(posts(fetchMock, '/api/assistant/explain')).toEqual([{ traceId }])
  })

  it('explains a query error', async () => {
    const fetchMock = stubApi(
      { enabled: true, dataSharing: false },
      {
        'GET /api/events?': () =>
          Response.json({ title: 'Invalid filter', status: 400, errors: { filter: ['Expected a value'] }, position: 8, length: 0 }, { status: 400 }),
        'POST /api/assistant/explain-query': () => Response.json({ explanation: 'Quote the text: @Level = \'Error\'' }),
      },
    )
    const user = userEvent.setup()
    renderApp('/events?filter=%40Level%20%3D')

    await user.click(await screen.findByRole('button', { name: 'Explain this error' }))

    expect(await screen.findByText('Quote the text: @Level = \'Error\'')).toBeInTheDocument()
    expect(posts(fetchMock, '/api/assistant/explain-query')).toEqual([{ query: '@Level =', target: 'events' }])
  })

  it('hides the filter’s error for a query from the assistant until it is applied', async () => {
    // The proposed query is the applied filter itself: applying it fetches nothing new, so the same error must come back.
    stubApi(
      { enabled: true, dataSharing: false },
      {
        'GET /api/events?': () =>
          Response.json({ title: 'Invalid filter', status: 400, errors: { filter: ['Expected a value'] }, position: 8, length: 0 }, { status: 400 }),
        'POST /api/assistant/query': () => Response.json({ query: '@Level =', explanation: 'Same.' }),
      },
    )
    const user = userEvent.setup()
    renderApp('/events?filter=%40Level%20%3D')

    expect(await screen.findByRole('button', { name: 'Explain this error' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Ask' }))
    const panel = within(screen.getByRole('region', { name: 'Ask the assistant' }))
    await user.type(panel.getByLabelText('Describe what you’re looking for'), 'errors')
    await user.click(panel.getByRole('button', { name: 'Write query' }))
    await user.click(await panel.findByRole('button', { name: 'Use this query' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Explain this error' })).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: 'Apply' }))
    expect(await screen.findByRole('button', { name: 'Explain this error' })).toBeInTheDocument()
  })
})

const settings: AssistantSettings = {
  enabled: false,
  provider: 'openai-compatible',
  baseUrl: 'http://models:8000/v1',
  model: 'local-model',
  hasApiKey: true,
  dataSharing: false,
  defaultAnthropicModel: 'claude-opus-5-5',
  defaultAnthropicBaseUrl: 'https://api.anthropic.com',
  updatedAt: '2026-12-07T10:00:00Z',
  version: 3,
}

describe('Assistant settings', () => {
  it('keeps the saved key unless a new one is typed', async () => {
    const fetchMock = stubApi(
      { enabled: false, dataSharing: false },
      {
        'GET /api/assistant/settings': () => Response.json(settings),
        'PUT /api/assistant/settings': (init) => {
          const input = JSON.parse(String(init!.body)) as { version: number }
          return Response.json({ ...settings, ...input, hasApiKey: true, version: input.version + 1 })
        },
      },
    )
    const user = userEvent.setup()
    renderApp('/settings/assistant')

    const key = await screen.findByLabelText('API key')
    expect(key).toHaveValue('')
    expect(key).toHaveAttribute('placeholder', 'Saved; type a new one to replace it')
    expect(screen.getByLabelText('Base URL')).toHaveValue('http://models:8000/v1')

    await user.click(screen.getByLabelText('Turn on the assistant'))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Saved.')).toBeInTheDocument()

    await user.type(key, 'new-secret')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')).toHaveLength(2))

    const [first, second] = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').map(([, init]) => JSON.parse(String(init!.body)))
    expect(first).toEqual({ provider: 'openai-compatible', baseUrl: 'http://models:8000/v1', model: 'local-model', enabled: true, dataSharing: false, version: 3 })
    // From the version the first save returned.
    expect(second).toMatchObject({ apiKey: 'new-secret', version: 4 })
    await waitFor(() => expect(key).toHaveValue(''))
  })

  it('says when someone else saved meanwhile and reloads their settings', async () => {
    let current = settings
    stubApi(
      { enabled: false, dataSharing: false },
      {
        'GET /api/assistant/settings': () => Response.json(current),
        'PUT /api/assistant/settings': () =>
          Response.json({ title: 'The assistant settings were saved elsewhere since you opened them.', status: 409 }, { status: 409 }),
      },
    )
    const user = userEvent.setup()
    renderApp('/settings/assistant')

    const model = await screen.findByLabelText('Model')
    await user.clear(model)
    await user.type(model, 'mine')
    current = { ...settings, model: 'theirs', version: 4 }
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText(/Someone else saved these settings since you opened them/)).toBeInTheDocument()
    expect(screen.queryByText('Saved.')).not.toBeInTheDocument()
    expect(model).toHaveValue('mine')

    await user.click(screen.getByRole('button', { name: 'Reload' }))
    await waitFor(() => expect(screen.getByLabelText('Model')).toHaveValue('theirs'))
    expect(screen.queryByText(/Someone else saved these settings/)).not.toBeInTheDocument()
  })

  it('is for Admins only', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input) => {
        const url = String(input)
        if (url === '/api/auth/state') return signedInAs('Viewer')
        return new Response(null, { status: 404 })
      }),
    )
    renderApp('/settings/assistant')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
  })
})
