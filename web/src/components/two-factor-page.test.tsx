import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ConsoleUser, SuperAdmin } from '@/lib/api'
import { renderApp } from '@/test/render-app'

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

const state = (user: ConsoleUser | null, requireTwoFactor = false) =>
  Response.json({
    enabled: true,
    setupRequired: false,
    user: null,
    console: { user, baseDomain: 'logs.example.com', noSuperAdmins: false, requireTwoFactor },
  })

/** The console's host; `routes` are keyed by "METHOD url". */
function stubConsole(routes: Record<string, Handler>) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/tenants') return Response.json({ tenants: [], limit: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

/** Every request that isn't a GET: method, path and body. */
const changes = (fetchMock: ReturnType<typeof stubConsole>) =>
  fetchMock.mock.calls
    .filter(([, init]) => init?.method && init.method !== 'GET')
    .map(([url, init]) => [`${init!.method} ${String(url)}`, init!.body ? (JSON.parse(String(init!.body)) as unknown) : undefined])

const setup = { setupToken: 'setup-token', key: 'ABCD-EFGH-IJKL-MNOP', uri: 'otpauth://totp/x', qrCode: '<svg xmlns="http://www.w3.org/2000/svg"></svg>' }
const codes = ['aaaa-bbbb-cccc-dddd', 'eeee-ffff-gggg-hhhh']

afterEach(() => vi.restoreAllMocks())

async function signIn(user: ReturnType<typeof userEvent.setup>) {
  await user.type(await screen.findByLabelText('User name'), 'ann')
  await user.type(screen.getByLabelText('Password'), 'a long enough password')
  await user.click(screen.getByRole('button', { name: 'Sign in' }))
}

describe('Super-admins’ console: two-factor sign-in', () => {
  it('asks for the code after the password, and goes on to where they were', async () => {
    const user = userEvent.setup()
    const fetchMock = stubConsole({
      'GET /api/auth/state': () => state(null),
      'POST /api/console/session': () => Response.json({ challenge: 'the-challenge', expiresInSeconds: 300 }),
      'POST /api/console/session/two-factor': (init) =>
        JSON.parse(String(init!.body)).code === '123456'
          ? Response.json({ userName: 'ann', external: false, twoFactor: true, twoFactorSetupRequired: false })
          : Response.json({ title: 'Invalid code.' }, { status: 401 }),
      'GET /api/console/audit?limit=100': () => Response.json({ entries: [], next: null }),
    })
    const { router } = renderApp('/tenants/audit-log')

    await signIn(user)
    expect(await screen.findByRole('heading', { name: 'Two-factor sign-in' })).toBeInTheDocument()
    await user.type(screen.getByLabelText('Code'), '000000{Enter}')
    expect(await screen.findByRole('alert')).toHaveTextContent('Invalid code.')
    await user.clear(screen.getByLabelText('Code'))
    await user.type(screen.getByLabelText('Code'), '123456{Enter}')

    await waitFor(() => expect(router.state.location.pathname).toBe('/tenants/audit-log'))
    expect(changes(fetchMock)).toEqual([
      ['POST /api/console/session', { userName: 'ann', password: 'a long enough password' }],
      ['POST /api/console/session/two-factor', { challenge: 'the-challenge', code: '000000' }],
      ['POST /api/console/session/two-factor', { challenge: 'the-challenge', code: '123456' }],
    ])
  })

  it('asks for a recovery code where the app was left behind by a moved registry', async () => {
    const user = userEvent.setup()
    stubConsole({
      'GET /api/auth/state': () => state(null),
      'POST /api/console/session': () => Response.json({ challenge: 'the-challenge', expiresInSeconds: 300, recoveryCodeOnly: true }),
    })
    renderApp('/tenants')

    await signIn(user)
    expect(await screen.findByLabelText('Recovery code')).toBeInTheDocument()
    expect(screen.getByText(/reset when the console’s registry moved/)).toBeInTheDocument()
  })

  it('goes back to the password once the sign-in ran out', async () => {
    const user = userEvent.setup()
    stubConsole({
      'GET /api/auth/state': () => state(null),
      'POST /api/console/session': () => Response.json({ challenge: 'the-challenge', expiresInSeconds: 300 }),
      'POST /api/console/session/two-factor': () =>
        Response.json({ title: 'Your sign-in ran out', errors: { challenge: ['Your sign-in ran out. Enter your password again.'] } }, { status: 400 }),
    })
    renderApp('/tenants')

    await signIn(user)
    await user.type(await screen.findByLabelText('Code'), '123456{Enter}')
    expect(await screen.findByRole('heading', { name: 'Super-admin sign in' })).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('Your sign-in ran out. Enter your password again.')

    // The next code step starts without that error.
    await user.clear(screen.getByLabelText('User name'))
    await user.clear(screen.getByLabelText('Password'))
    await signIn(user)
    expect(await screen.findByLabelText('Code')).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('where it is required, has them set it up before anything else, and shows the recovery codes once', async () => {
    const user = userEvent.setup()
    let enabled = false
    const fetchMock = stubConsole({
      'GET /api/auth/state': () => state({ userName: 'ann', twoFactor: enabled, twoFactorSetupRequired: !enabled }, true),
      'GET /api/console/two-factor/setup': () => Response.json(setup),
      'PUT /api/console/two-factor': (init) => {
        if (JSON.parse(String(init!.body)).code !== '123456') {
          return Response.json({ errors: { code: ['That isn’t the code your app shows now.'] } }, { status: 400 })
        }

        enabled = true
        return Response.json({ recoveryCodes: codes })
      },
    })
    const { router } = renderApp('/tenants/super-admins')

    expect(await screen.findByRole('note')).toHaveTextContent('Two-factor sign-in is required here.')
    expect(router.state.location.pathname).toBe('/tenants/two-factor')
    const links = within(screen.getByRole('navigation', { name: 'Main' })).getAllByRole('link')
    expect(links.map((link) => link.textContent)).toEqual(['Two-factor sign-in'])

    await user.click(screen.getByRole('button', { name: 'Set up two-factor sign-in' }))
    const form = await screen.findByRole('form', { name: 'Set up two-factor sign-in' })
    expect(within(form).getByTestId('two-factor-key')).toHaveTextContent('ABCD-EFGH-IJKL-MNOP')
    expect(within(form).getByRole('img', { name: 'QR code of the key' }).getAttribute('src')).toMatch(/^data:image\/svg\+xml;utf8,%3Csvg/)
    expect(within(form).queryByLabelText(/app it replaces/)).not.toBeInTheDocument()
    await user.type(within(form).getByLabelText('2. The code the app shows'), '000000{Enter}')
    expect(await within(form).findByText('That isn’t the code your app shows now.')).toBeInTheDocument()
    await user.clear(within(form).getByLabelText('2. The code the app shows'))
    await user.type(within(form).getByLabelText('2. The code the app shows'), '123456{Enter}')

    const shown = await screen.findByTestId('recovery-codes')
    expect(within(shown).getAllByRole('listitem').map((item) => item.textContent)).toEqual(codes)
    await user.click(screen.getByRole('button', { name: 'I’ve saved them' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/tenants'))
    expect(changes(fetchMock)).toEqual([
      ['PUT /api/console/two-factor', { setupToken: 'setup-token', code: '000000' }],
      ['PUT /api/console/two-factor', { setupToken: 'setup-token', code: '123456' }],
    ])
  })

  it('replaces the app with a code of the old one, makes new recovery codes and turns it off', async () => {
    const user = userEvent.setup()
    let on = true
    const fetchMock = stubConsole({
      'GET /api/auth/state': () => state({ userName: 'ann', twoFactor: on }),
      'GET /api/console/two-factor/setup': () => Response.json(setup),
      'PUT /api/console/two-factor': () => Response.json({ recoveryCodes: codes }),
      'POST /api/console/two-factor/recovery-codes': () => Response.json({ recoveryCodes: codes }),
      'POST /api/console/two-factor/disable': () => {
        on = false
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/tenants/two-factor')

    expect(await screen.findByText(/^On: you sign in with a code/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Use another app' }))
    const replace = await screen.findByRole('form', { name: 'Use another authenticator app' })
    await user.type(within(replace).getByLabelText('2. The code the app shows'), '111111')
    await user.type(within(replace).getByLabelText('A code of the app it replaces, or a recovery code'), '222222{Enter}')
    await user.click(await screen.findByRole('button', { name: 'I’ve saved them' }))

    await user.click(screen.getByRole('button', { name: 'New recovery codes' }))
    await user.type(screen.getByLabelText('Code from your app, or a recovery code'), 'aaaa-bbbb-cccc-dddd{Enter}')
    await user.click(await screen.findByRole('button', { name: 'I’ve saved them' }))

    await user.click(screen.getByRole('button', { name: 'Turn off' }))
    await user.type(screen.getByLabelText('Code from your app, or a recovery code'), '333333{Enter}')
    expect(await screen.findByRole('status')).toHaveTextContent('Two-factor sign-in is off.')
    expect(await screen.findByText('Off: your password alone signs you in.')).toBeInTheDocument()
    expect(changes(fetchMock)).toEqual([
      ['PUT /api/console/two-factor', { setupToken: 'setup-token', code: '111111', currentCode: '222222' }],
      ['POST /api/console/two-factor/recovery-codes', { code: 'aaaa-bbbb-cccc-dddd' }],
      ['POST /api/console/two-factor/disable', { code: '333333' }],
    ])
  })

  it('stays on the page while new recovery codes are on their way, so they aren’t lost', async () => {
    const user = userEvent.setup()
    let answer: (response: Response) => void = () => {}
    stubConsole({
      'GET /api/auth/state': () => state({ userName: 'ann', twoFactor: true }),
      'POST /api/console/two-factor/recovery-codes': () => new Promise<Response>((resolve) => (answer = resolve)),
    })
    const { router } = renderApp('/tenants/two-factor')

    await user.click(await screen.findByRole('button', { name: 'New recovery codes' }))
    await user.type(screen.getByLabelText('Code from your app, or a recovery code'), '123456{Enter}')
    await waitFor(() => expect(screen.getByRole('button', { name: 'Checking…' })).toBeDisabled())
    await user.click(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Tenants' }))
    expect(router.state.location.pathname).toBe('/tenants/two-factor')

    answer(Response.json({ recoveryCodes: codes }))
    const shown = await screen.findByTestId('recovery-codes')
    expect(within(shown).getAllByRole('listitem').map((item) => item.textContent)).toEqual(codes)

    // Shown, and not saved yet: leaving asks first.
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    await user.click(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Tenants' }))
    expect(confirm).toHaveBeenCalledOnce()
    expect(router.state.location.pathname).toBe('/tenants/two-factor')
    expect(screen.getByTestId('recovery-codes')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'I’ve saved them' }))
    await user.click(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('link', { name: 'Tenants' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/tenants'))
    expect(confirm).toHaveBeenCalledOnce()
  })

  it('can only be replaced where it is required, and is the identity provider’s with single sign-on', async () => {
    stubConsole({ 'GET /api/auth/state': () => state({ userName: 'ann', twoFactor: true }, true) })
    const { unmount } = renderApp('/tenants/two-factor')
    expect(await screen.findByRole('button', { name: 'Use another app' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Turn off' })).not.toBeInTheDocument()
    unmount()

    stubConsole({ 'GET /api/auth/state': () => state({ userName: 'ben', external: true }) })
    renderApp('/tenants/two-factor')
    expect(await screen.findByText(/your identity provider asks for your second factor/)).toBeInTheDocument()
    const links = within(screen.getByRole('navigation', { name: 'Main' })).getAllByRole('link')
    expect(links.map((link) => link.textContent)).not.toContain('Two-factor sign-in')
  })

  it('lets a super-admin reset another one’s, not their own', async () => {
    const user = userEvent.setup()
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const ann: SuperAdmin = { id: 1, userName: 'ann', createdAt: '2026-12-01T10:00:00Z', twoFactor: true }
    let ben: SuperAdmin = { id: 2, userName: 'ben', createdAt: '2026-12-02T10:00:00Z', twoFactor: true }
    // Hers was left behind by a moved registry: she can be reset too.
    const cat: SuperAdmin = { id: 3, userName: 'cat', createdAt: '2026-12-03T10:00:00Z', mustSetUpTwoFactor: true }
    const fetchMock = stubConsole({
      'GET /api/auth/state': () => state({ userName: 'ann', twoFactor: true }),
      'GET /api/console/super-admins': () => Response.json([ann, ben, cat]),
      'DELETE /api/console/super-admins/2/two-factor': () => {
        ben = { ...ben, twoFactor: false }
        return new Response(null, { status: 204 })
      },
    })
    renderApp('/tenants/super-admins')

    const you = (await screen.findByRole('cell', { name: /^ann ?\(you\)/ })).closest('tr')!
    expect(within(you).getByText('2FA')).toBeInTheDocument()
    expect(within(you).queryByRole('button', { name: /Reset two-factor/ })).not.toBeInTheDocument()
    const catRow = screen.getByRole('cell', { name: /^cat/ }).closest('tr')!
    expect(within(catRow).getByText('2FA to set up again')).toBeInTheDocument()
    expect(within(catRow).getByRole('button', { name: 'Reset two-factor sign-in of cat' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Reset two-factor sign-in of ben' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Two-factor sign-in of ben reset.')
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Reset two-factor sign-in of ben' })).not.toBeInTheDocument())
    expect(changes(fetchMock)).toEqual([['DELETE /api/console/super-admins/2/two-factor', undefined]])
  })
})
