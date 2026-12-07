import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { AuthState } from '@/lib/api'
import { browser, safeRedirect, signedOut as signedOutFlag } from '@/lib/auth'
import { renderApp } from '@/test/render-app'

type Handler = (init: RequestInit | undefined) => Response

/** `auth` answers /api/auth/state; `routes` are keyed by "METHOD path" (path without query). */
function stubApi(auth: () => AuthState, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const path = String(input).split('?')[0]
    if (path === '/api/auth/state') return Response.json(auth())
    if (path === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (path === '/api/events') return Response.json({ events: [] })
    const handler = routes[`${init?.method ?? 'GET'} ${path}`]
    return handler ? handler(init) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const signedOut: AuthState = { enabled: true, setupRequired: false, user: null }
const admin = { userName: 'admin', role: 'Admin' as const }

describe('Setup wizard', () => {
  it('redirects a fresh install to setup, creates the admin and opens Events', async () => {
    const user = userEvent.setup()
    let state: AuthState = { enabled: true, setupRequired: true, user: null }
    const fetchMock = stubApi(() => state, {
      'POST /api/auth/setup': () => {
        state = { enabled: true, setupRequired: false, user: admin }
        return Response.json(admin)
      },
    })

    const { router } = renderApp('/settings/api-keys')

    expect(await screen.findByRole('heading', { name: 'Welcome to TellTail' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/setup')
    const form = screen.getByRole('form', { name: 'Create admin account' })
    await user.type(within(form).getByLabelText('User name'), 'admin')
    await user.type(within(form).getByLabelText('Password'), 'correct horse battery')
    await user.type(within(form).getByLabelText('Confirm password'), 'correct horse batterx')
    await user.click(within(form).getByRole('button', { name: 'Create admin' }))
    expect(within(form).getByRole('alert')).toHaveTextContent('The passwords do not match.')
    expect(fetchMock).not.toHaveBeenCalledWith('/api/auth/setup', expect.anything())

    await user.clear(within(form).getByLabelText('Confirm password'))
    await user.type(within(form).getByLabelText('Confirm password'), 'correct horse battery')
    await user.click(within(form).getByRole('button', { name: 'Create admin' }))

    expect(await screen.findByRole('heading', { name: 'Events' })).toBeInTheDocument()
    const [, init] = fetchMock.mock.calls.find(([input]) => input === '/api/auth/setup')!
    expect(JSON.parse(String(init?.body))).toEqual({
      userName: 'admin',
      password: 'correct horse battery',
    })
    expect(init?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
    expect(screen.getByText('admin')).toBeInTheDocument()
  })

  it('shows server validation errors', async () => {
    const user = userEvent.setup()
    stubApi(() => ({ enabled: true, setupRequired: true, user: null }), {
      'POST /api/auth/setup': () =>
        Response.json({ title: 'Validation', errors: { userName: ['User name is invalid.'] } }, { status: 400 }),
    })

    renderApp('/setup')

    const form = await screen.findByRole('form', { name: 'Create admin account' })
    await user.type(within(form).getByLabelText('User name'), 'bad name')
    await user.type(within(form).getByLabelText('Password'), 'correct horse battery')
    await user.type(within(form).getByLabelText('Confirm password'), 'correct horse battery')
    await user.click(within(form).getByRole('button', { name: 'Create admin' }))

    expect(await within(form).findByRole('alert')).toHaveTextContent('User name is invalid.')
  })

  it('moves to sign-in when setup was completed elsewhere (e.g. another tab)', async () => {
    const user = userEvent.setup()
    let state: AuthState = { enabled: true, setupRequired: true, user: null }
    stubApi(() => state, {
      'POST /api/auth/setup': () => {
        state = signedOut
        return Response.json({ title: 'Setup is already complete' }, { status: 409 })
      },
    })

    const { router } = renderApp('/setup')

    const form = await screen.findByRole('form', { name: 'Create admin account' })
    await user.type(within(form).getByLabelText('User name'), 'admin')
    await user.type(within(form).getByLabelText('Password'), 'correct horse battery')
    await user.type(within(form).getByLabelText('Confirm password'), 'correct horse battery')
    await user.click(within(form).getByRole('button', { name: 'Create admin' }))

    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/login')
  })

  it('warns that the password travels unencrypted over plain HTTP', async () => {
    vi.stubGlobal('isSecureContext', false)
    stubApi(() => ({ enabled: true, setupRequired: true, user: null }))

    renderApp('/setup')

    expect(await screen.findByRole('note')).toHaveTextContent('This connection isn’t encrypted')
  })

  it('is not reachable once setup is done', async () => {
    stubApi(() => signedOut)

    const { router } = renderApp('/setup')

    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/login')
  })
})

describe('Login', () => {
  it('sends signed-out users to login and back to where they were', async () => {
    const user = userEvent.setup()
    let state = signedOut
    const fetchMock = stubApi(() => state, {
      'POST /api/auth/login': (init) => {
        const body = JSON.parse(String(init?.body)) as { password: string }
        if (body.password !== 'correct horse battery') {
          return Response.json({ title: 'Invalid user name or password.' }, { status: 401 })
        }
        state = { enabled: true, setupRequired: false, user: admin }
        return Response.json(admin)
      },
    })

    const { router } = renderApp('/events?filter=Level')

    const form = await screen.findByRole('form', { name: 'Sign in' })
    expect(router.state.location.pathname).toBe('/login')
    expect(screen.queryByRole('navigation', { name: 'Main' })).not.toBeInTheDocument()
    await user.type(within(form).getByLabelText('User name'), 'admin')
    await user.type(within(form).getByLabelText('Password'), 'wrong')
    await user.click(within(form).getByRole('button', { name: 'Sign in' }))
    expect(await within(form).findByRole('alert')).toHaveTextContent('Invalid user name or password.')

    await user.clear(within(form).getByLabelText('Password'))
    await user.type(within(form).getByLabelText('Password'), 'correct horse battery')
    await user.click(within(form).getByRole('button', { name: 'Sign in' }))

    expect(await screen.findByRole('heading', { name: 'Events' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/events')
    expect(router.state.location.search).toEqual({ filter: 'Level' })
    const [, init] = fetchMock.mock.calls.find(([input]) => input === '/api/auth/login')!
    expect(init?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
  })

  it('sends the user to login when their session ends', async () => {
    let state: AuthState = { enabled: true, setupRequired: false, user: admin }
    stubApi(() => state, {
      'GET /api/apikeys': () => {
        state = signedOut
        return new Response(null, { status: 401 })
      },
    })

    const { router } = renderApp('/settings/api-keys')

    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument()
    await waitFor(() => expect(router.state.location.pathname).toBe('/login'))
  })

  it('offers single sign-on when configured, keeping the way back', async () => {
    stubApi(() => ({ ...signedOut, oidc: { displayName: 'Acme SSO' } }))

    renderApp('/events?filter=Level')

    const link = await screen.findByRole('link', { name: 'Sign in with Acme SSO' })
    expect(link).toHaveAttribute('href', `/api/auth/oidc/login?redirect=${encodeURIComponent('/events?filter=Level')}`)
    expect(screen.getByRole('form', { name: 'Sign in' })).toBeInTheDocument()
  })

  it('offers SAML sign-in when configured, alone or beside OIDC, keeping the way back', async () => {
    stubApi(() => ({ ...signedOut, saml: { displayName: 'Acme SAML' } }))

    const { unmount } = renderApp('/events?filter=Level')

    const link = await screen.findByRole('link', { name: 'Sign in with Acme SAML' })
    expect(link).toHaveAttribute('href', `/api/auth/saml/login?redirect=${encodeURIComponent('/events?filter=Level')}`)
    expect(screen.getByText('or use your TellTail password')).toBeInTheDocument()
    expect(screen.getByLabelText('User name')).not.toHaveFocus()
    unmount()

    stubApi(() => ({ ...signedOut, oidc: { displayName: 'Acme SSO' }, saml: { displayName: 'Acme SAML' } }))
    renderApp('/login')

    const links = await screen.findAllByRole('link', { name: /^Sign in with/ })
    expect(links.map((l) => l.textContent)).toEqual(['Sign in with Acme SSO', 'Sign in with Acme SAML'])
    expect(screen.getAllByText('or use your TellTail password')).toHaveLength(1)
  })

  it('has no single sign-on button when it is not configured', async () => {
    stubApi(() => signedOut)

    renderApp('/login')

    expect(await screen.findByRole('form', { name: 'Sign in' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /Sign in with/ })).not.toBeInTheDocument()
  })

  it('says directory accounts use the same form when LDAP sign-in is configured', async () => {
    stubApi(() => ({ ...signedOut, oidc: { displayName: 'Acme SSO' }, ldap: { displayName: 'Acme directory' } }))

    renderApp('/login')

    expect(await screen.findByText('Use your TellTail or Acme directory account.')).toBeInTheDocument()
    expect(screen.getByText('or use your user name and password')).toBeInTheDocument()
    expect(screen.getByRole('form', { name: 'Sign in' })).toBeInTheDocument()
  })

  it('explains a refused single sign-on', async () => {
    stubApi(() => ({ ...signedOut, oidc: { displayName: 'Acme SSO' } }))

    renderApp('/login?error=denied')

    const form = await screen.findByRole('form', { name: 'Sign in' })
    expect(within(form).getByRole('alert')).toHaveTextContent('Your account can’t sign in to TellTail. Ask an admin for access.')
  })

  it('offers Windows sign-in when configured, beside single sign-on, keeping the way back', async () => {
    stubApi(() => ({ ...signedOut, windows: { displayName: 'Windows', autoSignIn: false } }))

    const { unmount } = renderApp('/events?filter=Level')

    const link = await screen.findByRole('link', { name: 'Sign in with Windows' })
    expect(link).toHaveAttribute('href', `/api/auth/windows/login?redirect=${encodeURIComponent('/events?filter=Level')}`)
    expect(screen.getByText('or use your TellTail password')).toBeInTheDocument()
    expect(screen.getByLabelText('User name')).not.toHaveFocus()
    unmount()

    stubApi(() => ({ ...signedOut, oidc: { displayName: 'Acme SSO' }, windows: { displayName: 'Contoso', autoSignIn: false } }))
    renderApp('/login')

    const links = await screen.findAllByRole('link', { name: /^Sign in with/ })
    expect(links.map((l) => l.textContent)).toEqual(['Sign in with Acme SSO', 'Sign in with Contoso'])
  })

  describe('automatic Windows sign-in', () => {
    const auto: AuthState = { ...signedOut, windows: { displayName: 'Windows', autoSignIn: true } }

    beforeEach(() => {
      sessionStorage.clear()
    })

    afterEach(() => {
      vi.restoreAllMocks()
      sessionStorage.clear()
    })

    it('starts once, coming back to where the user was', async () => {
      const assign = vi.spyOn(browser, 'assign').mockImplementation(() => {})
      stubApi(() => auto)

      renderApp('/events?filter=Level')

      await waitFor(() => expect(assign).toHaveBeenCalledWith(`/api/auth/windows/login?redirect=${encodeURIComponent('/events?filter=Level')}`))
      expect(screen.getByRole('form', { name: 'Sign in' })).toBeInTheDocument()
      expect(assign).toHaveBeenCalledTimes(1)
    })

    it.each([
      ['windows', 'Your browser didn’t sign in with Windows.'],
      ['ntlm', 'Windows sign-in needs Kerberos, but your browser used NTLM.'],
      ['denied', 'Your account can’t sign in to TellTail.'],
      ['busy', 'Too many sign-ins from your network. Try again in a minute.'],
    ])('does not start again after a failed attempt (%s), which it explains', async (error, message) => {
      const assign = vi.spyOn(browser, 'assign').mockImplementation(() => {})
      stubApi(() => auto)

      renderApp(`/login?error=${error}`)

      const form = await screen.findByRole('form', { name: 'Sign in' })
      expect(within(form).getByRole('alert')).toHaveTextContent(message)
      expect(assign).not.toHaveBeenCalled()
    })

    it('does not sign the user straight back in after signing out, until they choose it', async () => {
      const user = userEvent.setup()
      const assign = vi.spyOn(browser, 'assign').mockImplementation(() => {})
      let state: AuthState = { ...auto, user: admin }
      stubApi(() => state, {
        'POST /api/auth/logout': () => {
          state = auto
          return new Response(null, { status: 204 })
        },
      })

      renderApp('/events')
      await user.click(await screen.findByRole('button', { name: 'Sign out' }))

      const link = await screen.findByRole('link', { name: 'Sign in with Windows' })
      expect(assign).not.toHaveBeenCalled()
      link.addEventListener('click', (e) => e.preventDefault())
      await user.click(link)
      expect(signedOutFlag.get()).toBe(false)
    })
  })

  it('explains a rate-limited single sign-on', async () => {
    stubApi(() => ({ ...signedOut, saml: { displayName: 'Acme SAML' } }))

    renderApp('/login?error=busy')

    const form = await screen.findByRole('form', { name: 'Sign in' })
    expect(within(form).getByRole('alert')).toHaveTextContent('Too many sign-ins from your network. Try again in a minute.')
  })

  it('skips setup and login when sign-in is disabled', async () => {
    stubApi(() => ({ enabled: false, setupRequired: false, user: null }))

    const { router } = renderApp('/login')

    expect(await screen.findByRole('heading', { name: 'Events' })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/events')
    expect(screen.queryByRole('button', { name: 'Sign out' })).not.toBeInTheDocument()
  })
})

describe('safeRedirect', () => {
  it.each([
    ['/events?filter=x', '/events?filter=x'],
    ['/', undefined],
    ['/login?redirect=/x', undefined],
    ['//evil.example', undefined],
    ['/\\evil.example', undefined],
    ['https://evil.example', undefined],
    [42, undefined],
  ])('%s → %s', (target, expected) => {
    expect(safeRedirect(target)).toBe(expected)
  })
})
