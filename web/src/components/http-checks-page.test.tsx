import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { httpCheckMethods, type HttpCheck, type HttpCheckMethod } from '@/lib/api'
import { formatEvery } from '@/lib/format'

const login: HttpCheck = {
  id: 7,
  name: 'Login API',
  url: 'https://api.example.com/health?token=abc',
  method: 'POST',
  headerNames: ['Authorization'],
  body: '{"ping":true}',
  hasBody: true,
  contentType: null,
  intervalSeconds: 60,
  timeoutSeconds: 5,
  expectedStatus: '200-299',
  expectedBody: 'ok',
  expectedBodyIsRegex: false,
  followRedirects: false,
  properties: { Team: 'identity' },
  enabled: true,
  createdAt: '2026-12-06T00:00:00Z',
  updatedAt: '2026-12-06T00:00:00Z',
  version: 3,
  lastRun: {
    at: '2026-12-06T10:00:00Z',
    success: false,
    outcome: 'status',
    statusCode: 503,
    durationMs: 84,
    error: 'Expected status 200-299, got 503.',
  },
}

type Handler = (body: unknown) => Response

function stub({
  checks = [login],
  auth = signedIn,
  routes = {},
  allowedMethods = [...httpCheckMethods],
}: { checks?: HttpCheck[]; auth?: () => Response; routes?: Record<string, Handler>; allowedMethods?: HttpCheckMethod[] } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/http-checks' && method === 'GET') return Response.json(checks)
    if (url === '/api/http-checks/config' && method === 'GET') return Response.json({ allowedMethods })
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

describe('Checks', () => {
  it('lists checks with their latest result, without the query string, and links to their events', async () => {
    stub()

    renderApp('/checks')

    const row = (await screen.findByRole('cell', { name: 'Login API' })).closest('tr')!
    expect(screen.getByRole('link', { name: 'Checks' })).toHaveAttribute('aria-current', 'page')
    expect(within(row).getByText('api.example.com/health')).toBeInTheDocument()
    expect(row).not.toHaveTextContent('token=abc')
    expect(within(row).getByText('1 min')).toBeInTheDocument()
    expect(within(row).getByText('Unexpected status')).toBeInTheDocument()
    expect(within(row).getByText('Expected status 200-299, got 503.')).toBeInTheDocument()
    expect(within(row).getByText('84 ms')).toBeInTheDocument()
    expect(within(row).getByRole('link', { name: 'Events of Login API' })).toHaveAttribute(
      'href',
      expect.stringContaining(`filter=${encodeURIComponent('CheckId = 7').replace(/%20/g, '+')}`),
    )
  })

  it('shows Viewers the checks without the controls to change or run them', async () => {
    stub({ auth: () => signedInAs('Viewer') })

    renderApp('/checks')

    const row = (await screen.findByRole('cell', { name: 'Login API' })).closest('tr')!
    expect(within(row).getByRole('link', { name: 'Events of Login API' })).toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Run Login API now' })).not.toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Edit Login API' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New check' })).not.toBeInTheDocument()
  })

  it('creates a check with headers and properties, showing the server’s field errors', async () => {
    const user = userEvent.setup()
    let attempts = 0
    const fetchMock = stub({
      checks: [],
      routes: {
        'POST /api/http-checks': () =>
          ++attempts === 1
            ? Response.json({ title: 'Invalid HTTP check', errors: { expectedStatus: ['List status codes (100–599) and ranges.'] } }, { status: 400 })
            : Response.json({ ...login, id: 8 }, { status: 201 }),
      },
    })

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'New check' }))
    const form = screen.getByRole('form', { name: 'New check' })

    // Checked before sending.
    await user.click(within(form).getByRole('button', { name: 'Create check' }))
    expect(within(form).getByText('Enter a name.')).toBeInTheDocument()
    expect(within(form).getByText('Enter an http:// or https:// URL.')).toBeInTheDocument()

    await user.type(within(form).getByLabelText('Name'), 'Health')
    await user.type(within(form).getByLabelText('URL'), 'https://app.example.com/health')
    await user.clear(within(form).getByLabelText('Timeout (seconds)'))
    await user.type(within(form).getByLabelText('Timeout (seconds)'), '3')
    await user.clear(within(form).getByLabelText('Expected status'))
    await user.type(within(form).getByLabelText('Expected status'), '2xx')
    await user.click(within(form).getByRole('button', { name: 'Add header' }))
    await user.type(within(form).getByLabelText('Headers: name 1'), 'X-Api-Key')
    await user.type(within(form).getByLabelText('Headers: value 1'), 's3cret')
    await user.click(within(form).getByRole('button', { name: 'Add property' }))
    await user.type(within(form).getByLabelText('Properties: name 1'), 'Team')
    await user.type(within(form).getByLabelText('Properties: value 1'), 'ops')
    await user.click(within(form).getByRole('button', { name: 'Create check' }))

    expect(await within(form).findByText('List status codes (100–599) and ranges.')).toBeInTheDocument()
    expect(within(form).getByLabelText('Expected status')).toHaveAttribute('aria-invalid', 'true')

    await user.clear(within(form).getByLabelText('Expected status'))
    await user.type(within(form).getByLabelText('Expected status'), '200')
    await user.click(within(form).getByRole('button', { name: 'Create check' }))
    await waitFor(() => expect(screen.queryByRole('form', { name: 'New check' })).not.toBeInTheDocument())

    expect(sent(fetchMock, 'POST', '/api/http-checks').at(-1)).toEqual({
      name: 'Health',
      url: 'https://app.example.com/health',
      method: 'GET',
      headers: [{ name: 'X-Api-Key', value: 's3cret' }],
      body: null,
      contentType: null,
      intervalSeconds: 60,
      timeoutSeconds: 3,
      expectedStatus: '200',
      expectedBody: null,
      expectedBodyIsRegex: false,
      followRedirects: false,
      properties: { Team: 'ops' },
      enabled: true,
    })
  })

  it('keeps saved header values unless retyped, and sends the version the edit started from', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ routes: { 'PUT /api/http-checks/7': () => Response.json(login) } })

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'Edit Login API' }))
    const form = screen.getByRole('form', { name: 'Edit Login API' })
    expect(within(form).getByLabelText('Headers: name 1')).toHaveValue('Authorization')
    expect(within(form).getByLabelText('Headers: value 1')).toHaveValue('')
    expect(within(form).getByLabelText('Request body')).toHaveValue('{"ping":true}')
    await user.click(within(form).getByLabelText('Follow redirects (up to 5)'))
    await user.click(within(form).getByRole('button', { name: 'Save check' }))

    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/http-checks/7')).toHaveLength(1))
    expect(sent(fetchMock, 'PUT', '/api/http-checks/7')[0]).toMatchObject({
      headers: [{ name: 'Authorization', value: null }],
      body: '{"ping":true}',
      followRedirects: true,
      version: 3,
    })
  })

  it('lists every method, marking those the server doesn’t allow, and keeps a saved one editable', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ allowedMethods: ['GET', 'HEAD', 'OPTIONS'], routes: { 'PUT /api/http-checks/7': () => Response.json(login) } })

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'Edit Login API' }))
    const form = screen.getByRole('form', { name: 'Edit Login API' })
    const method = within(form).getByLabelText('Method')

    // The saved POST stays selectable and says why it's blocked; other disallowed methods can't be picked.
    expect(await within(form).findByRole('option', { name: 'POST (not allowed)' })).not.toBeDisabled()
    expect(within(form).getByRole('option', { name: 'PUT (not allowed)' })).toBeDisabled()
    expect(within(form).getByRole('option', { name: 'GET' })).not.toBeDisabled()
    expect(method).toHaveAccessibleDescription(/POST isn’t allowed on this server; an admin can allow it with HttpChecks:AllowedMethods./)

    // Switching away and back keeps it selectable.
    await user.selectOptions(method, 'GET')
    expect(within(form).queryByText(/isn’t allowed on this server/)).not.toBeInTheDocument()
    expect(within(form).getByRole('option', { name: 'POST (not allowed)' })).not.toBeDisabled()
    await user.selectOptions(method, 'POST')
    expect(method).toHaveAccessibleDescription(/POST isn’t allowed on this server/)

    // The check can still be disabled with its method unchanged.
    await user.click(within(form).getByLabelText('Enabled'))
    await user.click(within(form).getByRole('button', { name: 'Save check' }))
    await waitFor(() => expect(sent(fetchMock, 'PUT', '/api/http-checks/7')).toHaveLength(1))
    expect(sent(fetchMock, 'PUT', '/api/http-checks/7')[0]).toMatchObject({ method: 'POST', body: '{"ping":true}', enabled: false })
  })

  it('won’t create a check with a method the server doesn’t allow', async () => {
    const user = userEvent.setup()
    stub({ checks: [], allowedMethods: ['GET', 'HEAD', 'OPTIONS'] })

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'New check' }))
    const form = screen.getByRole('form', { name: 'New check' })
    expect(await within(form).findByRole('option', { name: 'POST (not allowed)' })).toBeDisabled()
  })

  it('runs a check now and shows the result', async () => {
    const user = userEvent.setup()
    stub({
      routes: {
        'POST /api/http-checks/7/run': () =>
          Response.json({ at: '2026-12-06T10:01:00Z', success: true, outcome: 'ok', statusCode: 200, durationMs: 42, error: null, certificateExpiresInDays: 20 }),
      },
    })

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'Run Login API now' }))

    expect(await screen.findByRole('status')).toHaveTextContent('OK: 200, 42 ms. The certificate expires in 20 days.')
  })

  it('deletes a check after confirming', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ routes: { 'DELETE /api/http-checks/7': () => new Response(null, { status: 204 }) } })
    vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/checks')
    await user.click(await screen.findByRole('button', { name: 'Delete Login API' }))

    await waitFor(() => expect(sent(fetchMock, 'DELETE', '/api/http-checks/7')).toHaveLength(1))
    expect(window.confirm).toHaveBeenCalledWith('Delete the check “Login API”? Its events are kept.')
  })

  it('formats intervals', () => {
    expect([10, 90, 300, 7200, 86_400].map(formatEvery)).toEqual(['10 s', '90 s', '5 min', '2 h', '1 day'])
  })
})
