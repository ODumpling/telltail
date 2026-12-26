import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { AuditEntry, SuperAdmin, Tenant } from '@/lib/api'

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

const consoleState = (userName: string | null = 'ann', noSuperAdmins = false) =>
  Response.json({
    enabled: true,
    setupRequired: false,
    user: null,
    console: { user: userName && { userName }, baseDomain: 'logs.example.com', noSuperAdmins },
  })

/** The console's host: `ann` is signed in unless a route says otherwise. */
function stubConsole(routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return consoleState()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const tenant = (overrides: Partial<Tenant> = {}): Tenant => ({
  slug: 'acme',
  name: 'Acme',
  url: 'https://acme.logs.example.com/',
  state: 'active',
  status: 'running',
  error: null,
  nextAttemptAt: null,
  storageProvider: 'Embedded',
  metadataProvider: 'Sqlite',
  createdAt: '2026-12-01T10:00:00Z',
  stateChangedAt: '2026-12-01T10:00:00Z',
  errors: 0,
  lastErrorAt: null,
  overview: { users: 3, events: 12345, storageBytes: 5 * 1024 * 1024, eventsPerMinute: 2.5, lastEventAt: new Date(Date.now() - 120_000).toISOString() },
  ...overrides,
})

const list = (...tenants: Tenant[]) => Response.json({ tenants, limit: null })

/** Every request that isn't a GET: method, path and body. */
const changes = (fetchMock: ReturnType<typeof stubConsole>) =>
  fetchMock.mock.calls
    .filter(([, init]) => init?.method && init.method !== 'GET')
    .map(([url, init]) => [`${init!.method} ${String(url)}`, init!.body ? (JSON.parse(String(init!.body)) as unknown) : undefined])

const rowOf = async (name: string) => (await screen.findByText(name)).closest('tr')!

afterEach(() => vi.restoreAllMocks())

describe('Super-admins’ console: sign-in', () => {
  it('sends a signed-out super-admin to its own sign-in, and back to where they were', async () => {
    const user = userEvent.setup()
    const fetchMock = stubConsole({
      'GET /api/auth/state': () => consoleState(null),
      'POST /api/console/session': () => Response.json({ userName: 'ann' }),
      'GET /api/console/super-admins': () => Response.json([{ id: 1, userName: 'ann', createdAt: '2026-12-01T10:00:00Z' }]),
    })
    const { router } = renderApp('/tenants/super-admins')

    expect(await screen.findByRole('heading', { name: 'Super-admin sign in' })).toBeInTheDocument()
    expect(screen.getByText('Manage the tenants of logs.example.com.')).toBeInTheDocument()
    expect(screen.queryByRole('note')).not.toBeInTheDocument()
    await user.type(screen.getByLabelText('User name'), 'ann')
    await user.type(screen.getByLabelText('Password'), 'a long enough password')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))

    expect(await screen.findByRole('heading', { name: 'Super-admins' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/tenants/super-admins')
    expect(changes(fetchMock)).toEqual([['POST /api/console/session', { userName: 'ann', password: 'a long enough password' }]])
    const [, init] = fetchMock.mock.calls.find(([, options]) => options?.method === 'POST')!
    expect(init!.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
  })

  it('says how to add the first super-admin, and why a sign-in failed', async () => {
    const user = userEvent.setup()
    stubConsole({
      'GET /api/auth/state': () => consoleState(null, true),
      'POST /api/console/session': () => Response.json({ title: 'Invalid user name or password.' }, { status: 401 }),
    })
    renderApp('/')

    expect(await screen.findByRole('note')).toHaveTextContent('TellTail.Server tenants super-admin add')
    await user.type(screen.getByLabelText('User name'), 'ann')
    await user.type(screen.getByLabelText('Password'), 'wrong')
    await user.click(screen.getByRole('button', { name: 'Sign in' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Invalid user name or password.')
  })

  it('has only its own pages, and signs out', async () => {
    const user = userEvent.setup()
    const fetchMock = stubConsole({
      'GET /api/tenants': () => list(tenant()),
      'DELETE /api/console/session': () => new Response(null, { status: 204 }),
    })
    const { router } = renderApp('/events')

    expect(await screen.findByRole('heading', { name: 'Tenants' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/tenants')
    const links = within(screen.getByRole('navigation', { name: 'Main' })).getAllByRole('link')
    expect(links.map((link) => link.textContent)).toEqual(['Tenants', 'Super-admins', 'Access tokens', 'Audit log', 'Two-factor sign-in'])
    expect(links.map((link) => link.getAttribute('aria-current'))).toEqual(['page', null, null, null, null])
    expect(screen.queryByLabelText('Workspace')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Sign out' }))
    expect(await screen.findByRole('heading', { name: 'Super-admin sign in' })).toBeInTheDocument()
    expect(changes(fetchMock)).toEqual([['DELETE /api/console/session', undefined]])
  })

  it('offers its own single sign-on, back to where they were, and says why it was refused', async () => {
    const sso = [{ displayName: 'Corp SSO', loginUrl: '/api/console/oidc/login' }]
    stubConsole({
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: null,
          console: { user: null, baseDomain: 'logs.example.com', noSuperAdmins: false, sso },
        }),
    })
    renderApp('/login?redirect=%2Ftenants%2Fsuper-admins&error=denied')

    const button = await screen.findByRole('link', { name: 'Sign in with Corp SSO' })
    expect(button).toHaveAttribute('href', '/api/console/oidc/login?returnUrl=%2Ftenants%2Fsuper-admins')
    expect(screen.getByRole('alert')).toHaveTextContent('You aren’t in a super-admin group')
    expect(screen.getByLabelText('User name')).not.toHaveFocus()
  })

  it('offers each of its ways of single sign-on, OIDC and SAML', async () => {
    const sso = [
      { displayName: 'Corp SSO', loginUrl: '/api/console/oidc/login' },
      { displayName: 'Corp SAML', loginUrl: '/api/console/saml/login' },
    ]
    stubConsole({
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: null,
          console: { user: null, baseDomain: 'logs.example.com', noSuperAdmins: false, sso },
        }),
    })
    renderApp('/login?redirect=%2Ftenants%2Faudit')

    expect(await screen.findByRole('link', { name: 'Sign in with Corp SSO' })).toHaveAttribute(
      'href',
      '/api/console/oidc/login?returnUrl=%2Ftenants%2Faudit',
    )
    expect(screen.getByRole('link', { name: 'Sign in with Corp SAML' })).toHaveAttribute(
      'href',
      '/api/console/saml/login?returnUrl=%2Ftenants%2Faudit',
    )
    expect(screen.getByLabelText('User name')).not.toHaveFocus()
  })

  it('has only the password without single sign-on', async () => {
    stubConsole({
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: null,
          console: { user: null, baseDomain: 'logs.example.com', noSuperAdmins: false, sso: null },
        }),
    })
    renderApp('/login')

    expect(await screen.findByLabelText('User name')).toHaveFocus()
    expect(screen.queryByRole('link', { name: /^Sign in with/ })).not.toBeInTheDocument()
  })

  it('goes back only to its own pages after single sign-on', async () => {
    const sso = [{ displayName: 'Corp SSO', loginUrl: '/api/console/oidc/login' }]
    stubConsole({
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: null,
          console: { user: null, baseDomain: 'logs.example.com', noSuperAdmins: false, sso },
        }),
    })
    renderApp('/login?redirect=%2Ftenants%2F..%2Fevents')

    const button = await screen.findByRole('link', { name: 'Sign in with Corp SSO' })
    expect(button).toHaveAttribute('href', '/api/console/oidc/login?returnUrl=%2Ftenants')
  })

  it('isn’t there on any other host', async () => {
    const fetchMock = stubConsole({ 'GET /api/auth/state': () => signedIn() })
    const { router } = renderApp('/tenants')

    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/tenants')
  })
})

describe('Super-admins’ console: tenants', () => {
  it('shows how each tenant is doing, and offers what can be done with it', async () => {
    stubConsole({
      'GET /api/tenants': () =>
        list(
          tenant({ errors: 4, lastErrorAt: '2026-12-02T10:00:00Z' }),
          tenant({ slug: 'bolt', name: 'Bolt', url: 'https://bolt.logs.example.com/', state: 'disabled', status: 'stopped', overview: null }),
          tenant({
            slug: 'core',
            name: 'Core',
            url: 'https://core.logs.example.com/',
            status: 'failed',
            error: 'Its database can’t be reached.',
            nextAttemptAt: '2026-12-02T10:05:00Z',
            overview: null,
          }),
          tenant({ slug: 'dust', name: 'Dust', url: 'https://dust.logs.example.com/', state: 'deleting', status: 'stopped', overview: null }),
          tenant({ slug: 'echo', name: 'Echo', url: 'https://echo.logs.example.com/', state: 'adopting', status: 'stopped', overview: null }),
        ),
    })
    renderApp('/tenants')

    const acme = await rowOf('Acme')
    expect(within(acme).getAllByRole('cell').slice(0, -1).map((cell) => cell.textContent)).toEqual([
      'Acmeacme.logs.example.com',
      'Running',
      '3',
      '12,345',
      '5.0 MB',
      '2.5',
      '2m ago',
      '4',
    ])
    expect(within(acme).getByRole('link')).toHaveAttribute('href', 'https://acme.logs.example.com/')
    const actions = (row: HTMLElement) =>
      within(row)
        .getAllByRole('button')
        .filter((button) => !button.hasAttribute('disabled'))
        .map((button) => button.textContent)
    expect(actions(acme)).toEqual(['Rename', 'Add Admin', 'Disable'])

    const bolt = await rowOf('Bolt')
    expect(bolt).toHaveTextContent('Disabled')
    expect(within(bolt).queryByRole('link')).not.toBeInTheDocument()
    expect(actions(bolt)).toEqual(['Rename', 'Enable', 'Delete'])

    const core = await rowOf('Core')
    expect(core).toHaveTextContent('Failed')
    expect(core).toHaveTextContent('Its database can’t be reached.')
    expect(actions(core)).toEqual(['Rename', 'Disable'])

    const dust = await rowOf('Dust')
    expect(dust).toHaveTextContent('Being deleted')
    expect(actions(dust)).toEqual(['Delete'])

    const echo = await rowOf('Echo')
    expect(echo).toHaveTextContent('Being adopted')
    expect(echo).toHaveTextContent('run the same tenants adopt command on the server again')
  })

  it('adds a tenant with its first Admin, and shows what is wrong with it', async () => {
    const user = userEvent.setup()
    let taken = true
    const tenants: Tenant[] = []
    const fetchMock = stubConsole({
      'GET /api/tenants': () => list(...tenants),
      'POST /api/tenants': () => {
        if (taken) {
          taken = false
          return Response.json({ title: 'There is a tenant at acme-corp already', detail: 'Choose another address.' }, { status: 409 })
        }
        tenants.push(tenant({ slug: 'acme-2', name: 'Ácme Corp.' }))
        return Response.json(tenants[0], { status: 201 })
      },
    })
    renderApp('/tenants')
    expect(await screen.findByText(/^No tenants yet/)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Add tenant' }))
    const form = screen.getByRole('form', { name: 'Add tenant' })
    await user.type(within(form).getByLabelText('Name'), 'Ácme Corp.')
    expect(within(form).getByLabelText('Address')).toHaveValue('acme-corp')
    expect(within(form).getByText('.logs.example.com')).toBeInTheDocument()

    // What can be told here isn't sent.
    await user.type(within(form).getByLabelText('Password'), 'short')
    await user.click(within(form).getByRole('button', { name: 'Add tenant' }))
    expect(within(form).getByLabelText('First Admin’s user name')).toHaveAccessibleDescription('Enter a user name.')
    expect(within(form).getByLabelText('Password')).toHaveAccessibleDescription('Use at least 12 characters.')
    expect(changes(fetchMock)).toEqual([])

    await user.type(within(form).getByLabelText('First Admin’s user name'), ' bob ')
    await user.type(within(form).getByLabelText('Password'), ' enough now')
    await user.click(within(form).getByRole('button', { name: 'Add tenant' }))
    expect(await within(form).findByRole('alert')).toHaveTextContent('There is a tenant at acme-corp already. Choose another address.')

    await user.clear(within(form).getByLabelText('Address'))
    await user.type(within(form).getByLabelText('Address'), 'acme-2')
    await user.click(within(form).getByRole('button', { name: 'Add tenant' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Ácme Corp. is ready: bob can sign in at acme-2.logs.example.com.')
    expect(screen.queryByRole('form')).not.toBeInTheDocument()
    expect(await rowOf('Ácme Corp.')).toHaveTextContent('Running')
    expect(changes(fetchMock).at(-1)).toEqual([
      'POST /api/tenants',
      { slug: 'acme-2', name: 'Ácme Corp.', admin: { userName: 'bob', password: 'short enough now' } },
    ])
  })

  it('opens no other form while a request runs', async () => {
    const user = userEvent.setup()
    let answer: (response: Response) => void = () => undefined
    stubConsole({
      'GET /api/tenants': () => list(tenant()),
      'PUT /api/tenants/acme': () => new Promise((resolve) => (answer = resolve)),
    })
    renderApp('/tenants')

    await user.click(await screen.findByRole('button', { name: 'Rename Acme' }))
    const name = screen.getByLabelText('New name for Acme')
    await user.clear(name)
    await user.type(name, 'Acme Ltd{Enter}')

    await waitFor(() => expect(screen.getByRole('button', { name: 'Saving…' })).toBeDisabled())
    for (const button of ['Add tenant', 'Cancel', 'Rename Acme', 'Add an Admin to Acme', 'Disable Acme'])
      expect(screen.getByRole('button', { name: button })).toBeDisabled()
    answer(Response.json(tenant({ name: 'Acme Ltd' })))
    expect(await screen.findByRole('status')).toHaveTextContent('Acme is now Acme Ltd.')
  })

  it('disables after asking, says why it can’t, and enables again', async () => {
    const user = userEvent.setup()
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValue(true)
    let current = tenant()
    const fetchMock = stubConsole({
      'GET /api/tenants': () => list(current),
      'POST /api/tenants/acme/disable': () => Response.json((current = tenant({ state: 'disabled', status: 'stopped', overview: null }))),
      'POST /api/tenants/acme/enable': () =>
        Response.json({ title: 'This server is full', detail: 'Disable another tenant first.' }, { status: 409 }),
    })
    renderApp('/tenants')

    await user.click(await screen.findByRole('button', { name: 'Disable Acme' }))
    expect(confirm).toHaveBeenCalledTimes(1)
    expect(changes(fetchMock)).toEqual([])
    await user.click(screen.getByRole('button', { name: 'Disable Acme' }))

    await user.click(await screen.findByRole('button', { name: 'Enable Acme' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('This server is full. Disable another tenant first.')
    expect(changes(fetchMock).map(([request]) => request)).toEqual(['POST /api/tenants/acme/disable', 'POST /api/tenants/acme/enable'])
  })

  it('deletes only once its address is typed', async () => {
    const user = userEvent.setup()
    let tenants = [tenant({ state: 'disabled', status: 'stopped', overview: null })]
    const fetchMock = stubConsole({
      'GET /api/tenants': () => list(...tenants),
      'DELETE /api/tenants/acme?confirm=acme': () => {
        tenants = []
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/tenants')

    await user.click(await screen.findByRole('button', { name: 'Delete Acme' }))
    expect(screen.getByText('Tenants:Settings:acme')).toBeInTheDocument()
    const field = screen.getByLabelText('Type acme to confirm')
    await user.type(field, 'acm{Enter}')
    expect(field).toHaveAccessibleDescription('Type acme to confirm.')
    expect(changes(fetchMock)).toEqual([])

    await user.type(field, 'e{Enter}')
    expect(await screen.findByRole('status')).toHaveTextContent('Deleted Acme with all of its data.')
    expect(await screen.findByText(/^No tenants yet/)).toBeInTheDocument()
    expect(changes(fetchMock)).toEqual([['DELETE /api/tenants/acme?confirm=acme', undefined]])
  })

  it('adds an Admin to a tenant', async () => {
    const user = userEvent.setup()
    const fetchMock = stubConsole({
      'GET /api/tenants': () => list(tenant()),
      'POST /api/tenants/acme/admins': () => new Response(null, { status: 204 }),
    })
    renderApp('/tenants')

    await user.click(await screen.findByRole('button', { name: 'Add an Admin to Acme' }))
    const form = screen.getByRole('form', { name: 'Add an Admin to Acme' })
    expect(form).toHaveTextContent('its own audit log says that you added one')
    await user.type(within(form).getByLabelText('User name'), 'carol')
    await user.type(within(form).getByLabelText('Password'), 'a long enough password')
    await user.click(within(form).getByRole('button', { name: 'Add Admin' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Added carol as an Admin of Acme.')
    expect(changes(fetchMock)).toEqual([['POST /api/tenants/acme/admins', { userName: 'carol', password: 'a long enough password' }]])
  })

  it('takes no more tenants than the server does', async () => {
    stubConsole({ 'GET /api/tenants': () => Response.json({ tenants: [tenant()], limit: 1 }) })
    renderApp('/tenants')

    expect(await screen.findByText(/This server takes at most 1 tenant/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add tenant' })).toBeDisabled()
  })

  it('says when the list it still shows couldn’t be refreshed', async () => {
    let up = true
    stubConsole({ 'GET /api/tenants': () => (up ? list(tenant()) : new Response(null, { status: 503 })) })
    const { queryClient } = renderApp('/tenants')
    await rowOf('Acme')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()

    up = false
    await queryClient.invalidateQueries({ queryKey: ['tenants'] })
    expect(await screen.findByRole('alert')).toHaveTextContent('it may be out of date')
    expect(await rowOf('Acme')).toBeInTheDocument()

    up = true
    await queryClient.invalidateQueries({ queryKey: ['tenants'] })
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  })
})

describe('Super-admins’ console: super-admins, tokens, audit log', () => {
  const ann: SuperAdmin = { id: 1, userName: 'ann', createdAt: '2026-12-01T10:00:00Z' }
  const ben: SuperAdmin = { id: 2, userName: 'ben', createdAt: '2026-12-02T10:00:00Z' }

  it('adds and removes super-admins, but not the last one', async () => {
    const user = userEvent.setup()
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    let admins = [ann]
    const fetchMock = stubConsole({
      'GET /api/console/super-admins': () => Response.json(admins),
      'POST /api/console/super-admins': () => {
        admins = [ann, ben]
        return Response.json(ben, { status: 201 })
      },
      'DELETE /api/console/super-admins/2': () => {
        admins = [ann]
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/tenants/super-admins')

    expect(await screen.findByRole('cell', { name: /^ann ?\(you\)$/ })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Remove ann' })).toBeDisabled()

    await user.click(screen.getByRole('button', { name: 'Add super-admin' }))
    const form = screen.getByRole('form', { name: 'Add super-admin' })
    await user.type(within(form).getByLabelText('User name'), 'ben')
    await user.type(within(form).getByLabelText('Password'), 'a long enough password')
    await user.click(within(form).getByRole('button', { name: 'Add super-admin' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Added ben.')

    await user.click(await screen.findByRole('button', { name: 'Remove ben' }))
    await waitFor(() => expect(screen.queryByText('ben')).not.toBeInTheDocument())
    expect(changes(fetchMock)).toEqual([
      ['POST /api/console/super-admins', { userName: 'ben', password: 'a long enough password' }],
      ['DELETE /api/console/super-admins/2', undefined],
    ])
  })

  it('goes to sign-in after a super-admin set their own password', async () => {
    const user = userEvent.setup()
    let ended = false
    stubConsole({
      'GET /api/auth/state': () => consoleState(ended ? null : 'ann'),
      'GET /api/console/super-admins': () => (ended ? new Response(null, { status: 401 }) : Response.json([ann, ben])),
      'PUT /api/console/super-admins/1/password': () => {
        ended = true
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/tenants/super-admins')

    await user.click(await screen.findByRole('button', { name: 'Set password for ann' }))
    const field = screen.getByLabelText('New password for ann')
    expect(field).toHaveAccessibleDescription(/You sign in again/)
    await user.type(field, 'another long password{Enter}')
    expect(await screen.findByRole('heading', { name: 'Super-admin sign in' })).toBeInTheDocument()
  })

  it('marks who signs in with single sign-on, and sets no password for them', async () => {
    stubConsole({
      'GET /api/console/super-admins': () => Response.json([ann, { ...ben, external: true }]),
    })
    renderApp('/tenants/super-admins')

    const row = await rowOf('ben')
    expect(within(row).getByText('SSO')).toBeInTheDocument()
    expect(within(row).queryByRole('button', { name: 'Set password for ben' })).not.toBeInTheDocument()
    expect(within(row).getByRole('button', { name: 'Remove ben' })).toBeEnabled()
    const you = screen.getByRole('cell', { name: /^ann ?\(you\)$/ }).closest('tr')!
    expect(within(you).getByRole('button', { name: 'Set password for ann' })).toBeInTheDocument()
    expect(within(you).queryByText('SSO')).not.toBeInTheDocument()
  })

  it('offers no access tokens to who signs in with single sign-on', async () => {
    const fetchMock = stubConsole({
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: null,
          console: { user: { userName: 'ben', external: true }, baseDomain: 'logs.example.com', noSuperAdmins: false },
        }),
    })
    renderApp('/tenants/access-tokens')

    expect(await screen.findByText(/You sign in with single sign-on, which can’t create access tokens/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Create token' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/console/tokens')
  })

  it('creates an access token, shown once', async () => {
    const user = userEvent.setup()
    const token = { id: 7, name: 'ci', prefix: 'tts_abcd', createdAt: '2026-12-01T10:00:00Z', expiresAt: '2099-03-01T10:00:00Z' }
    let tokens: (typeof token)[] = []
    const fetchMock = stubConsole({
      'GET /api/console/tokens': () => Response.json(tokens),
      'POST /api/console/tokens': () => {
        tokens = [token]
        return Response.json({ accessToken: token, token: 'tts_abcdefgh' }, { status: 201 })
      },
    })
    renderApp('/tenants/access-tokens')

    expect(await screen.findByText('No access tokens yet.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create token' }))
    await user.type(screen.getByLabelText('Name'), 'ci')
    await user.click(screen.getByRole('button', { name: 'Create token' }))

    expect(await screen.findByTestId('new-access-token')).toHaveTextContent('tts_abcdefgh')
    const table = await screen.findByRole('table')
    expect(within(table).queryByRole('columnheader', { name: 'Last used' })).not.toBeInTheDocument()
    expect(within(table).getByRole('button', { name: 'Revoke ci' })).toBeInTheDocument()
    expect(changes(fetchMock)).toEqual([['POST /api/console/tokens', { name: 'ci', expiresInDays: 90 }]])
  })

  it('shows what super-admins did', async () => {
    const entry: AuditEntry = {
      id: 9,
      timestamp: '2026-12-03T12:00:00Z',
      actor: { type: 'user', id: '1', name: 'ann' },
      action: 'tenant.admin_create',
      target: { type: 'tenant', id: 'acme', name: 'Acme' },
      outcome: 'success',
      details: 'Admin: carol',
      ipAddress: '203.0.113.7',
      userAgent: null,
    }
    stubConsole({ 'GET /api/console/audit?limit=100': () => Response.json({ entries: [entry], next: null }) })
    renderApp('/tenants/audit-log')

    expect(await screen.findByRole('cell', { name: 'Admin added to a tenant' })).toBeInTheDocument()
    expect(screen.getByRole('cell', { name: 'Admin: carol' })).toBeInTheDocument()
  })
})
