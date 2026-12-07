import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { ApiKey } from '@/lib/api'
import { parseProperties } from '@/lib/properties'

function apiKey(overrides: Partial<ApiKey>): ApiKey {
  return {
    id: 1,
    title: 'Orders',
    tokenPrefix: 'tt_abcdefg',
    minimumLevel: null,
    appliedProperties: {},
    permissions: ['ingest'],
    public: false,
    allowedOrigins: [],
    requestsPerMinute: null,
    clientRequestsPerMinute: null,
    redactionRules: [],
    ingestFilters: [],
    pipeline: [],
    createdAt: '2026-12-03T10:00:00Z',
    revokedAt: null,
    ...overrides,
  }
}

type Handler = (init: RequestInit | undefined) => Response

function stubApi(routes: Record<string, Handler>) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const key = `${init?.method ?? 'GET'} ${String(input)}`
    const handler =
      routes[key] ??
      (String(input) === '/api/version' ? version : String(input) === '/api/auth/state' ? signedIn : undefined)
    return handler ? handler(init) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

describe('Settings > API keys', () => {
  it('redirects /settings to the API keys section and lists keys', async () => {
    stubApi({
      'GET /api/apikeys': () =>
        Response.json([
          apiKey({ id: 2, title: 'Payments', minimumLevel: 'Warning', appliedProperties: { env: 'prod' } }),
          apiKey({ id: 1, title: 'Old', revokedAt: '2026-12-03T11:00:00Z', permissions: ['ingest', 'read'] }),
        ]),
    })

    renderApp('/settings')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Payments')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Warning')).toBeInTheDocument()
    expect(within(rows[1]).getByText('env=prod')).toBeInTheDocument()
    expect(within(rows[1]).getByRole('button', { name: 'Revoke Payments' })).toBeInTheDocument()
    expect(within(rows[2]).getByText('Revoked')).toBeInTheDocument()
    expect(within(rows[2]).getByText('ingest, read')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'API keys' })).toHaveAttribute('aria-current', 'page')
  })

  it('creates a key and shows its token once', async () => {
    const user = userEvent.setup()
    let keys: ApiKey[] = []
    const fetchMock = stubApi({
      'GET /api/apikeys': () => Response.json(keys),
      'POST /api/apikeys': (init) => {
        const body = JSON.parse(String(init?.body)) as { title: string; appliedProperties: Record<string, string> }
        const created = apiKey({ id: 7, title: body.title, minimumLevel: 'Error', appliedProperties: body.appliedProperties })
        keys = [created]
        return Response.json({ apiKey: created, token: 'tt_secret-token-value' }, { status: 201 })
      },
    })

    renderApp('/settings/api-keys')

    expect(await screen.findByText('No API keys yet.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create key' }))
    const form = screen.getByRole('form', { name: 'Create API key' })
    await user.type(within(form).getByLabelText('Title'), 'Orders service')
    await user.selectOptions(within(form).getByLabelText('Minimum level'), 'Error')
    await user.type(within(form).getByLabelText('Applied properties'), 'env = prod{enter}team=orders')
    await user.click(within(form).getByRole('checkbox', { name: 'Read events' }))
    await user.click(within(form).getByRole('button', { name: 'Create key' }))

    expect(await screen.findByTestId('new-api-key')).toHaveTextContent('tt_secret-token-value')
    expect(screen.getByRole('status')).toHaveTextContent('won’t be shown again')
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(String(post?.[1]?.body))).toEqual({
      title: 'Orders service',
      minimumLevel: 'Error',
      appliedProperties: { env: 'prod', team: 'orders' },
      permissions: ['ingest', 'read'],
    })
    expect(await screen.findByRole('cell', { name: 'Orders service' })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Copy' }))
    expect(await navigator.clipboard.readText()).toBe('tt_secret-token-value')
    expect(screen.getByRole('button', { name: 'Copied' })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Done' }))
    expect(screen.queryByTestId('new-api-key')).not.toBeInTheDocument()
  })

  it('asks to copy manually when the clipboard is unavailable', async () => {
    const user = userEvent.setup()
    stubApi({
      'GET /api/apikeys': () => Response.json([]),
      'POST /api/apikeys': () => Response.json({ apiKey: apiKey({}), token: 'tt_plain-http' }, { status: 201 }),
    })
    vi.stubGlobal('navigator', { ...navigator, clipboard: undefined })

    renderApp('/settings/api-keys')
    await user.click(await screen.findByRole('button', { name: 'Create key' }))
    const form = screen.getByRole('form', { name: 'Create API key' })
    await user.type(within(form).getByLabelText('Title'), 'x')
    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    await user.click(await screen.findByRole('button', { name: 'Copy' }))

    expect(screen.getByText(/Select the key and copy it manually/)).toBeInTheDocument()
    expect(screen.getByTestId('new-api-key')).toHaveTextContent('tt_plain-http')
  })

  it('validates the form and shows server field errors', async () => {
    const user = userEvent.setup()
    const fetchMock = stubApi({
      'GET /api/apikeys': () => Response.json([]),
      'POST /api/apikeys': () => Response.json({ errors: { title: ['Title is taken.'] } }, { status: 400 }),
    })

    renderApp('/settings/api-keys')
    await user.click(await screen.findByRole('button', { name: 'Create key' }))
    const form = screen.getByRole('form', { name: 'Create API key' })

    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    expect(within(form).getByText('Enter a title.')).toBeInTheDocument()

    await user.type(within(form).getByLabelText('Title'), 'x')
    await user.type(within(form).getByLabelText('Applied properties'), 'no equals sign')
    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    expect(within(form).getByText('Line 1: expected name=value.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)

    await user.clear(within(form).getByLabelText('Applied properties'))
    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    expect(await within(form).findByText('Title is taken.')).toBeInTheDocument()
  })

  it('creates a public key with its origins and limits and shows the browser setup', async () => {
    const user = userEvent.setup()
    let keys: ApiKey[] = []
    const fetchMock = stubApi({
      'GET /api/apikeys': () => Response.json(keys),
      'POST /api/apikeys': (init) => {
        const body = JSON.parse(String(init?.body)) as { title: string; allowedOrigins: string[] }
        const created = apiKey({ id: 8, title: body.title, public: true, allowedOrigins: body.allowedOrigins })
        keys = [created]
        return Response.json({ apiKey: created, token: 'tt_public-token' }, { status: 201 })
      },
    })

    renderApp('/settings/api-keys')
    await user.click(await screen.findByRole('button', { name: 'Create key' }))
    const form = screen.getByRole('form', { name: 'Create API key' })
    await user.type(within(form).getByLabelText('Title'), 'Web shop')
    await user.click(within(form).getByRole('radio', { name: /^Public/ }))
    expect(within(form).queryByRole('checkbox', { name: 'Read events' })).not.toBeInTheDocument()

    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    expect(within(form).getByText(/Enter at least one origin/)).toBeInTheDocument()

    await user.type(within(form).getByLabelText('Allowed origins'), 'https://shop.example.com{enter}{enter}https://*.example.com ')
    await user.type(within(form).getByLabelText('Per visitor per minute'), 'many')
    await user.click(within(form).getByRole('button', { name: 'Create key' }))
    expect(within(form).getByText(/Enter a whole number/)).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)

    await user.clear(within(form).getByLabelText('Per visitor per minute'))
    await user.type(within(form).getByLabelText('Per visitor per minute'), '30')
    await user.click(within(form).getByRole('button', { name: 'Create key' }))

    expect(await screen.findByTestId('new-api-key')).toHaveTextContent('tt_public-token')
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(String(post?.[1]?.body))).toEqual({
      title: 'Web shop',
      minimumLevel: null,
      appliedProperties: {},
      permissions: ['ingest'],
      public: true,
      allowedOrigins: ['https://shop.example.com', 'https://*.example.com'],
      requestsPerMinute: null,
      clientRequestsPerMinute: 30,
    })
    const snippet = screen.getByTestId('browser-snippet')
    expect(snippet).toHaveTextContent('Authorization: "Bearer tt_public-token"')
    expect(snippet).toHaveTextContent(`const telltail = "${window.location.origin}"`)
    expect(await screen.findByText('Public')).toBeInTheDocument()
  })

  it('edits a public key’s origins and limits', async () => {
    const user = userEvent.setup()
    let keys = [apiKey({ id: 4, title: 'Web', public: true, allowedOrigins: ['https://shop.example.com'], requestsPerMinute: 600 })]
    const fetchMock = stubApi({
      'GET /api/apikeys': () => Response.json(keys),
      'PUT /api/apikeys/4/browser': (init) => {
        const body = JSON.parse(String(init?.body)) as Pick<ApiKey, 'allowedOrigins' | 'requestsPerMinute'>
        if (body.allowedOrigins.includes('*')) {
          return Response.json({ errors: { allowedOrigins: ['A bare * isn’t allowed.'] } }, { status: 400 })
        }
        keys = [{ ...keys[0], ...body }]
        return Response.json(keys[0])
      },
    })

    renderApp('/settings/api-keys')
    const rows = await screen.findAllByRole('row')
    expect(within(rows[1]).getByText('Public')).toBeInTheDocument()
    expect(within(rows[1]).getByText('https://shop.example.com')).toBeInTheDocument()

    await user.click(within(rows[1]).getByRole('button', { name: 'Browser settings for Web' }))
    const form = screen.getByRole('form', { name: 'Browser settings for Web' })
    expect(within(form).getByLabelText('Requests per minute')).toHaveValue('600')
    expect(screen.getByTestId('browser-snippet')).toHaveTextContent('Bearer tt_...')

    const origins = within(form).getByLabelText('Allowed origins')
    await user.type(origins, '{enter}*')
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    expect(await within(form).findByText('A bare * isn’t allowed.')).toBeInTheDocument()

    await user.clear(origins)
    await user.type(origins, 'https://new.example.com')
    await user.clear(within(form).getByLabelText('Requests per minute'))
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(screen.queryByRole('form', { name: 'Browser settings for Web' })).not.toBeInTheDocument())
    expect(await screen.findByText('https://new.example.com')).toBeInTheDocument()
    const put = fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT').at(-1)
    expect(JSON.parse(String(put?.[1]?.body))).toEqual({
      allowedOrigins: ['https://new.example.com'],
      requestsPerMinute: null,
      clientRequestsPerMinute: null,
    })
  })

  it('revokes a key after confirmation', async () => {
    const user = userEvent.setup()
    let keys = [apiKey({ id: 3, title: 'Legacy' })]
    const fetchMock = stubApi({
      'GET /api/apikeys': () => Response.json(keys),
      'DELETE /api/apikeys/3': () => {
        keys = [{ ...keys[0], revokedAt: '2026-12-03T12:00:00Z' }]
        return new Response(null, { status: 204 })
      },
    })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)

    renderApp('/settings/api-keys')
    const revoke = await screen.findByRole('button', { name: 'Revoke Legacy' })

    await user.click(revoke)
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)

    await user.click(revoke)
    expect(await screen.findByText('Revoked')).toBeInTheDocument()
    expect(confirm).toHaveBeenCalledTimes(2)
    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith('/api/apikeys/3', expect.objectContaining({ method: 'DELETE' })),
    )
  })
})

describe('parseProperties', () => {
  it('parses name=value lines, keeping = in values and skipping blank lines', () => {
    expect(parseProperties('a=1\n\n b = x=y \n')).toEqual({ a: '1', b: 'x=y' })
  })

  it('keeps a property named __proto__', () => {
    expect(Object.keys(parseProperties('__proto__=x') as object)).toEqual(['__proto__'])
  })

  it('rejects a line without a name', () => {
    expect(parseProperties('=value')).toBe('Line 1: expected name=value.')
  })
})
