import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { editorText, setEditorText } from '@/test/editor'
import type { ForwardingOutput, PluginInstance } from '@/lib/api'

const central: ForwardingOutput = {
  id: 3,
  name: 'Central',
  kind: 'clef',
  url: 'https://central.example.com/ingest/clef?token=abc',
  hasApiKey: true,
  apiKeyHeader: null,
  filter: "@Level >= 'Warning'",
  pluginInstanceId: null,
  enabled: true,
  createdAt: '2026-12-06T00:00:00Z',
  updatedAt: '2026-12-06T00:00:00Z',
  status: {
    queueBytes: 2048,
    queueEvents: 12,
    lagSeconds: 90,
    lastSuccessAt: '2026-12-06T10:00:00Z',
    lastError: 'HTTP 503 Service Unavailable',
    lastErrorAt: '2026-12-06T10:05:00Z',
    sent: 40,
    dropped: 2,
    filterInvalid: false,
  },
}

type Handler = (body: unknown) => Response

function stub({
  outputs = [central],
  enabled = true,
  auth = signedIn,
  routes = {},
}: { outputs?: ForwardingOutput[]; enabled?: boolean; auth?: () => Response; routes?: Record<string, Handler> } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/properties') return Response.json({ properties: [], truncated: false })
    if (url === '/api/forwarding/outputs' && method === 'GET') return Response.json({ enabled, outputs })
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

describe('Settings > Forwarding', () => {
  it('lists outputs with this node’s queue and delivery status, without the token in the URL', async () => {
    stub()

    renderApp('/settings/forwarding')

    const row = (await screen.findByRole('cell', { name: 'Central' })).closest('tr')!
    expect(screen.getByRole('link', { name: 'Forwarding' })).toHaveAttribute('aria-current', 'page')
    expect(within(row).getByText('CLEF')).toBeInTheDocument()
    expect(within(row).getByText('central.example.com/ingest/clef')).toBeInTheDocument()
    expect(row).not.toHaveTextContent('token=abc')
    expect(within(row).getByText('12 events (2.0 KB), oldest 2 min')).toBeInTheDocument()
    expect(within(row).getByText('Failing: HTTP 503 Service Unavailable')).toBeInTheDocument()
    expect(within(row).getByText('2 dropped since the node started')).toBeInTheDocument()
  })

  it('creates an output with a key, a header and a filter', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({
      outputs: [],
      routes: { 'POST /api/forwarding/outputs': (body) => Response.json({ ...central, ...(body as object), id: 9 }, { status: 201 }) },
    })

    renderApp('/settings/forwarding')

    expect(await screen.findByText('No outputs: events stay on this server.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'New output' }))
    const form = screen.getByRole('form', { name: 'New output' })
    await user.type(within(form).getByLabelText('Name'), ' Archive ')
    await user.selectOptions(within(form).getByLabelText('Kind'), 'OTLP/HTTP')
    expect(within(form).getByText(/\/v1\/logs/)).toBeInTheDocument()
    await user.type(within(form).getByLabelText('URL'), 'https://collector.example.com:4318')
    await user.type(within(form).getByLabelText('API key'), 'secret-key')
    await user.type(within(form).getByLabelText('API key header'), 'X-Api-Key')
    setEditorText("@Level = 'Error'")
    await user.click(within(form).getByRole('checkbox', { name: 'Enabled' }))
    await user.click(within(form).getByRole('button', { name: 'Create output' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'New output' })).not.toBeInTheDocument())
    expect(sent(fetchMock, 'POST', '/api/forwarding/outputs')).toEqual([
      {
        name: 'Archive',
        kind: 'otlp',
        url: 'https://collector.example.com:4318',
        apiKey: 'secret-key',
        apiKeyHeader: 'X-Api-Key',
        filter: "@Level = 'Error'",
        enabled: false,
      },
    ])
  })

  it('keeps the saved key unless a new one is typed or it is removed, and shows the server’s field errors', async () => {
    const user = userEvent.setup()
    let attempt = 0
    const fetchMock = stub({
      routes: {
        'PUT /api/forwarding/outputs/3': (body) =>
          ++attempt === 1
            ? Response.json({ errors: { filter: ["Expected a value after '='."] } }, { status: 400 })
            : Response.json({ ...central, ...(body as object) }),
      },
    })

    renderApp('/settings/forwarding')

    await user.click(await screen.findByRole('button', { name: 'Edit Central' }))
    const form = screen.getByRole('form', { name: 'Edit Central' })
    expect(within(form).getByLabelText('API key')).toHaveValue('')
    expect(within(form).getByLabelText('API key')).toHaveAttribute('placeholder', 'Saved: leave empty to keep it')
    expect(editorText()).toBe("@Level >= 'Warning'")

    setEditorText('@Level =')
    await user.click(within(form).getByRole('button', { name: 'Save output' }))
    expect(await within(form).findByText("Expected a value after '='.")).toBeInTheDocument()

    setEditorText('')
    await user.click(within(form).getByRole('checkbox', { name: 'Remove the saved key' }))
    expect(within(form).getByLabelText('API key')).toBeDisabled()
    await user.click(within(form).getByRole('button', { name: 'Save output' }))
    await waitFor(() => expect(screen.queryByRole('form', { name: 'Edit Central' })).not.toBeInTheDocument())

    const [first, second] = sent(fetchMock, 'PUT', '/api/forwarding/outputs/3') as Record<string, unknown>[]
    expect(first).toMatchObject({ apiKey: null, filter: '@Level =' })
    expect(second).toEqual({
      name: 'Central',
      kind: 'clef',
      url: central.url,
      apiKey: '',
      apiKeyHeader: null,
      filter: null,
      enabled: true,
    })
  })

  it('tests and deletes an output', async () => {
    const user = userEvent.setup()
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const fetchMock = stub({
      routes: {
        'POST /api/forwarding/outputs/3/test': () => Response.json({ delivered: false, error: 'HTTP 401 Unauthorized' }),
        'DELETE /api/forwarding/outputs/3': () => new Response(null, { status: 204 }),
      },
    })

    renderApp('/settings/forwarding')

    await user.click(await screen.findByRole('button', { name: 'Send test to Central' }))
    expect(await screen.findByText('Test failed: HTTP 401 Unauthorized')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Delete Central' }))
    expect(confirm).toHaveBeenCalledWith('Delete the output “Central”? Events still queued for it are discarded.')
    await waitFor(() => expect(sent(fetchMock, 'DELETE', '/api/forwarding/outputs/3')).toHaveLength(1))
  })

  it('says when this node doesn’t forward, and when an output’s filter isn’t valid', async () => {
    stub({ enabled: false, outputs: [{ ...central, enabled: false, status: { ...central.status!, filterInvalid: true } }] })

    renderApp('/settings/forwarding')

    expect(await screen.findByText(/Forwarding is off on this server node/)).toBeInTheDocument()
    const row = screen.getByRole('cell', { name: /Central/ }).closest('tr')!
    expect(within(row).getByText('Disabled')).toBeInTheDocument()
    expect(within(row).getByText(/Filter isn’t valid/)).toBeInTheDocument()
  })

  it('sends to a plugin instance with the output capability instead of a URL', async () => {
    const user = userEvent.setup()
    const instance = (id: number, name: string, capabilities: PluginInstance['capabilities']): PluginInstance => ({
      id,
      name,
      pluginId: 'webhook',
      pluginName: 'Webhook',
      capabilities,
      enabled: true,
      settings: {},
      secretsSet: [],
      version: 1,
      createdAt: '2026-12-06T00:00:00Z',
      updatedAt: '2026-12-06T00:00:00Z',
      usedBy: { outputs: [], channels: [] },
      status: null,
    })
    const viaPlugin: ForwardingOutput = { ...central, id: 4, name: 'Lake', kind: 'plugin', url: '', hasApiKey: false, pluginInstanceId: 7 }
    const fetchMock = stub({
      outputs: [viaPlugin],
      routes: {
        'GET /api/plugins/instances': () =>
          Response.json({
            enabled: true,
            leader: true,
            instances: [instance(7, 'Lake sink', ['output']), instance(8, 'Pager', ['notifier'])],
          }),
        'POST /api/forwarding/outputs': (body) => Response.json({ ...viaPlugin, ...(body as object), id: 9 }, { status: 201 }),
      },
    })

    renderApp('/settings/forwarding')

    const row = (await screen.findByRole('cell', { name: 'Lake' })).closest('tr')!
    expect(within(row).getByText('Plugin')).toBeInTheDocument()
    expect(await within(row).findByText('Lake sink')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'New output' }))
    const form = screen.getByRole('form', { name: 'New output' })
    await user.type(within(form).getByLabelText('Name'), 'Copy')
    await user.selectOptions(within(form).getByLabelText('Kind'), 'Plugin')
    expect(within(form).queryByLabelText('URL')).not.toBeInTheDocument()
    expect(within(form).queryByLabelText('API key')).not.toBeInTheDocument()
    expect(within(form).queryByRole('option', { name: /Pager/ })).not.toBeInTheDocument()
    await user.click(within(form).getByRole('button', { name: 'Create output' }))
    expect(within(form).getByText('Choose a plugin instance.')).toBeInTheDocument()
    await user.selectOptions(within(form).getByLabelText('Plugin instance'), 'Lake sink (Webhook)')
    await user.click(within(form).getByRole('button', { name: 'Create output' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'New output' })).not.toBeInTheDocument())
    expect(sent(fetchMock, 'POST', '/api/forwarding/outputs')).toEqual([
      { name: 'Copy', kind: 'plugin', url: '', apiKey: null, apiKeyHeader: null, filter: null, pluginInstanceId: 7, enabled: true },
    ])
  })

  it('is hidden from non-Admins', async () => {
    const fetchMock = stub({ auth: () => signedInAs('Editor') })

    renderApp('/settings/forwarding')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Forwarding' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toContain('/api/forwarding/outputs')
  })
})
