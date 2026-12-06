import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { InstalledPlugin, PluginInstance, PluginsInfo } from '@/lib/api'

const webhook: InstalledPlugin = {
  id: 'webhook',
  name: 'Webhook',
  version: '1.0.0',
  description: 'POSTs notifications to a URL.',
  capabilities: ['notifier', 'output'],
  folder: 'webhook',
  settings: [
    { name: 'url', label: 'URL', type: 'string', required: true, default: null, options: [], help: 'Where requests go.' },
    { name: 'secret', label: 'Signing secret', type: 'secret', required: false, default: null, options: [], help: null },
    { name: 'timeoutSeconds', label: 'Timeout (seconds)', type: 'number', required: false, default: 10, options: [], help: null },
    { name: 'verbose', label: 'Verbose', type: 'boolean', required: false, default: false, options: [], help: null },
    {
      name: 'format',
      label: 'Format',
      type: 'select',
      required: false,
      default: 'json',
      options: [
        { value: 'json', label: 'JSON' },
        { value: 'text', label: 'Text' },
      ],
      help: null,
    },
  ],
}

const installed: PluginsInfo = {
  enabled: true,
  path: '/data/plugins',
  plugins: [webhook],
  errors: [{ folder: 'broken', error: 'Not valid JSON: unexpected end.' }],
}

const pager: PluginInstance = {
  id: 7,
  name: 'Pager',
  pluginId: 'webhook',
  pluginName: 'Webhook',
  capabilities: ['notifier', 'output'],
  enabled: true,
  settings: { url: 'https://hooks.example.com/pager', timeoutSeconds: 5 },
  secretsSet: ['secret'],
  version: 3,
  createdAt: '2026-12-06T00:00:00Z',
  updatedAt: '2026-12-06T00:00:00Z',
  usedBy: { outputs: [], channels: ['On-call'] },
  status: {
    state: 'failed',
    restarts: 5,
    lastError: 'Exited with code 3 while starting.',
    lastErrorAt: '2026-12-06T10:00:00Z',
    startedAt: null,
    capabilities: ['notifier', 'output'],
    pluginVersion: '1.0.0',
  },
}

type Handler = (body: unknown) => Response

function stub({
  instances = [pager],
  auth = signedIn,
  routes = {},
}: { instances?: PluginInstance[]; auth?: () => Response; routes?: Record<string, Handler> } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/plugins' && method === 'GET') return Response.json(installed)
    if (url === '/api/plugins/instances' && method === 'GET') return Response.json({ enabled: true, leader: true, instances })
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

describe('Settings > Plugins', () => {
  it('lists instances with this node’s status, and the installed plugins and folders that failed to load', async () => {
    stub()

    renderApp('/settings/plugins')

    const row = (await screen.findByRole('cell', { name: 'Pager' })).closest('tr')!
    expect(screen.getByRole('link', { name: 'Plugins' })).toHaveAttribute('aria-current', 'page')
    expect(within(row).getByText('Webhook')).toBeInTheDocument()
    expect(within(row).getByText('Failed')).toBeInTheDocument()
    expect(within(row).getByText('5 restarts')).toBeInTheDocument()
    expect(within(row).getByText(/Exited with code 3 while starting\./)).toBeInTheDocument()
    expect(within(row).getByText('channel On-call')).toBeInTheDocument()

    const list = screen.getByRole('list', { name: 'Installed plugins' })
    expect(within(list).getByText('POSTs notifications to a URL.')).toBeInTheDocument()
    expect(screen.getByText('/data/plugins')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('broken: Not valid JSON: unexpected end.')
  })

  it('creates an instance from the plugin’s settings, checking required ones first', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({
      instances: [],
      routes: { 'POST /api/plugins/instances': (body) => Response.json({ ...pager, ...(body as object), id: 9 }, { status: 201 }) },
    })

    renderApp('/settings/plugins')

    await user.click(await screen.findByRole('button', { name: 'New instance' }))
    const form = screen.getByRole('form', { name: 'New instance' })
    // The only plugin is chosen already.
    expect(within(form).getByLabelText('Plugin')).toHaveValue('webhook')
    await user.type(within(form).getByLabelText('Name'), ' Archive ')
    expect(within(form).getByLabelText('Timeout (seconds)')).toHaveAttribute('placeholder', 'Default: 10')
    expect(within(form).getByRole('option', { name: 'Default (JSON)' })).toBeInTheDocument()
    await user.click(within(form).getByRole('button', { name: 'Create instance' }))
    expect(within(form).getByText('URL is required.')).toBeInTheDocument()

    await user.type(within(form).getByLabelText('URL'), 'https://archive.example.com/in')
    await user.type(within(form).getByLabelText('Signing secret'), 's3cret')
    await user.type(within(form).getByLabelText('Timeout (seconds)'), '30')
    await user.click(within(form).getByRole('checkbox', { name: 'Verbose' }))
    await user.selectOptions(within(form).getByLabelText('Format'), 'Text')
    await user.click(within(form).getByRole('button', { name: 'Create instance' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'New instance' })).not.toBeInTheDocument())
    expect(sent(fetchMock, 'POST', '/api/plugins/instances')).toEqual([
      {
        name: 'Archive',
        pluginId: 'webhook',
        settings: { url: 'https://archive.example.com/in', secret: 's3cret', timeoutSeconds: 30, verbose: true, format: 'text' },
        enabled: true,
      },
    ])
  })

  it('keeps a saved secret unless a new one is typed or it is removed, and shows the server’s field errors', async () => {
    const user = userEvent.setup()
    let attempt = 0
    const fetchMock = stub({
      routes: {
        'PUT /api/plugins/instances/7': (body) =>
          ++attempt === 1
            ? Response.json(
                { title: 'One or more validation errors occurred.', errors: { 'settings.url': ['Use an http or https URL.'] } },
                { status: 400 },
              )
            : Response.json({ ...pager, ...(body as object) }),
      },
    })

    renderApp('/settings/plugins')

    await user.click(await screen.findByRole('button', { name: 'Edit Pager' }))
    const form = screen.getByRole('form', { name: 'Edit Pager' })
    expect(within(form).getByLabelText('URL')).toHaveValue('https://hooks.example.com/pager')
    expect(within(form).getByLabelText('Signing secret')).toHaveValue('')
    expect(within(form).getByLabelText('Signing secret')).toHaveAttribute('placeholder', 'Saved: leave empty to keep it')
    await user.click(within(form).getByRole('button', { name: 'Save instance' }))
    expect(await within(form).findByText('Use an http or https URL.')).toBeInTheDocument()

    await user.click(within(form).getByRole('checkbox', { name: 'Remove the saved value' }))
    await user.click(within(form).getByRole('checkbox', { name: 'Enabled' }))
    await user.click(within(form).getByRole('button', { name: 'Save instance' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'Edit Pager' })).not.toBeInTheDocument())
    expect(sent(fetchMock, 'PUT', '/api/plugins/instances/7')).toEqual([
      // The secret left out: kept.
      { name: 'Pager', pluginId: 'webhook', settings: { url: 'https://hooks.example.com/pager', timeoutSeconds: 5, verbose: false }, enabled: true },
      // Removed: ''.
      {
        name: 'Pager',
        pluginId: 'webhook',
        settings: { url: 'https://hooks.example.com/pager', secret: '', timeoutSeconds: 5, verbose: false },
        enabled: false,
      },
    ])
  })

  it('renames and disables an instance whose plugin isn’t installed, keeping its settings', async () => {
    const user = userEvent.setup()
    const orphan: PluginInstance = { ...pager, pluginId: 'gone', pluginName: null, settings: {}, secretsSet: [], usedBy: { outputs: [], channels: [] } }
    const fetchMock = stub({
      instances: [orphan],
      routes: { 'PUT /api/plugins/instances/7': (body) => Response.json({ ...orphan, ...(body as object) }) },
    })

    renderApp('/settings/plugins')

    await user.click(await screen.findByRole('button', { name: 'Edit Pager' }))
    const form = screen.getByRole('form', { name: 'Edit Pager' })
    expect(within(form).getByText(/its settings are kept and can’t be edited/)).toBeInTheDocument()
    await user.clear(within(form).getByLabelText('Name'))
    await user.type(within(form).getByLabelText('Name'), 'Pager (old)')
    await user.click(within(form).getByRole('checkbox', { name: 'Enabled' }))
    await user.click(within(form).getByRole('button', { name: 'Save instance' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'Edit Pager' })).not.toBeInTheDocument())
    expect(sent(fetchMock, 'PUT', '/api/plugins/instances/7')).toEqual([{ name: 'Pager (old)', pluginId: 'gone', enabled: false }])
  })

  it('restarts an instance, and won’t delete one in use', async () => {
    const user = userEvent.setup()
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const fetchMock = stub({
      routes: {
        'POST /api/plugins/instances/7/restart': () => new Response(null, { status: 204 }),
        'DELETE /api/plugins/instances/7': () =>
          Response.json({ title: 'In use by channel On-call. Remove it from them first.' }, { status: 409 }),
      },
    })

    renderApp('/settings/plugins')

    await user.click(await screen.findByRole('button', { name: 'Restart Pager' }))
    expect(await screen.findByText('Restarting on every node.')).toBeInTheDocument()
    expect(sent(fetchMock, 'POST', '/api/plugins/instances/7/restart')).toHaveLength(1)

    await user.click(screen.getByRole('button', { name: 'Delete Pager' }))
    expect(await screen.findByText('In use by channel On-call. Remove it from them first.')).toBeInTheDocument()
  })

  it('is hidden from non-Admins', async () => {
    const fetchMock = stub({ auth: () => signedInAs('Editor') })

    renderApp('/settings/plugins')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Plugins' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toContain('/api/plugins/instances')
  })
})
