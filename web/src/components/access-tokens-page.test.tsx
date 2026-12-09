import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { AccessToken, Role, User } from '@/lib/api'
import { settleWithoutWindow } from '@/test/without-window'

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

function stubApi(role: Role | 'off', routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state')
      return role === 'off' ? Response.json({ enabled: false, setupRequired: false, user: null }) : signedInAs(role)
    if (url === '/api/version') return version()
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function token(overrides: Partial<AccessToken>): AccessToken {
  return {
    id: 1,
    name: 'Laptop',
    prefix: 'ttu_abcdefgh',
    createdAt: '2026-12-01T10:00:00Z',
    expiresAt: '2099-03-01T10:00:00Z',
    lastUsedAt: null,
    ...overrides,
  }
}

describe('Settings > Access tokens', () => {
  it('lists a Viewer’s own tokens', async () => {
    stubApi('Viewer', {
      'GET /api/auth/tokens': () =>
        Response.json([
          token({ id: 2, name: 'Deploy', lastUsedAt: '2026-12-05T08:00:00Z' }),
          token({ id: 1, name: 'Old', expiresAt: '2026-01-01T00:00:00Z' }),
        ]),
    })

    renderApp('/settings/access-tokens')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Deploy')).toBeInTheDocument()
    expect(within(rows[1]).getByText('ttu_abcdefgh…')).toBeInTheDocument()
    expect(within(rows[1]).getByRole('button', { name: 'Revoke Deploy' })).toBeInTheDocument()
    expect(within(rows[2]).getByText('Expired')).toBeInTheDocument()
    expect(within(rows[2]).getByText('Never')).toBeInTheDocument()
    const nav = screen.getByRole('navigation', { name: 'Settings' })
    expect(within(nav).getByRole('link', { name: 'Access tokens' })).toHaveAttribute('aria-current', 'page')
  })

  it('creates a token and shows it once', async () => {
    const user = userEvent.setup()
    let tokens: AccessToken[] = []
    const fetchMock = stubApi('Editor', {
      'GET /api/auth/tokens': () => Response.json(tokens),
      'POST /api/auth/tokens': (init) => {
        const body = JSON.parse(String(init?.body)) as { name: string }
        tokens = [token({ id: 5, name: body.name })]
        return Response.json({ accessToken: tokens[0], token: 'ttu_secret-value' }, { status: 201 })
      },
    })

    renderApp('/settings/access-tokens')

    expect(await screen.findByText('No access tokens yet.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create token' }))
    const form = screen.getByRole('form', { name: 'Create access token' })
    expect(within(form).getByLabelText('Expires after (days)')).toHaveValue(90)
    await user.type(within(form).getByLabelText('Name'), ' CI ')
    await user.clear(within(form).getByLabelText('Expires after (days)'))
    await user.type(within(form).getByLabelText('Expires after (days)'), '30')
    await user.click(within(form).getByRole('button', { name: 'Create token' }))

    expect(await screen.findByTestId('new-access-token')).toHaveTextContent('ttu_secret-value')
    expect(screen.getByRole('status')).toHaveTextContent('won’t be shown again')
    expect(screen.getByRole('status')).toHaveTextContent('telltail login --server')
    // The hint never puts the token on the command line (shell history): `--token -` asks for it or reads standard input.
    expect(screen.getByRole('status')).toHaveTextContent(`telltail login --server ${window.location.origin} --token -`)
    expect(screen.getByRole('status').textContent).not.toMatch(/--token (<token>|ttu_)/)
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    expect(JSON.parse(String(post?.[1]?.body))).toEqual({ name: 'CI', expiresInDays: 30 })
    expect(await screen.findByRole('cell', { name: 'CI' })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Copy' }))
    expect(await navigator.clipboard.readText()).toBe('ttu_secret-value')
    await user.click(screen.getByRole('button', { name: 'Done' }))
    expect(screen.queryByTestId('new-access-token')).not.toBeInTheDocument()
  })

  it('validates the form and shows server errors', async () => {
    const user = userEvent.setup()
    const fetchMock = stubApi('Viewer', {
      'GET /api/auth/tokens': () => Response.json([]),
      'POST /api/auth/tokens': () => Response.json({ errors: { name: ['Too long.'] } }, { status: 400 }),
    })

    renderApp('/settings/access-tokens')
    await user.click(await screen.findByRole('button', { name: 'Create token' }))
    const form = screen.getByRole('form', { name: 'Create access token' })

    await user.clear(within(form).getByLabelText('Expires after (days)'))
    await user.type(within(form).getByLabelText('Expires after (days)'), '400')
    await user.click(within(form).getByRole('button', { name: 'Create token' }))
    expect(within(form).getByText('Enter a name.')).toBeInTheDocument()
    expect(within(form).getByText('Enter 1–365 days.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)

    await user.type(within(form).getByLabelText('Name'), 'x')
    await user.clear(within(form).getByLabelText('Expires after (days)'))
    await user.type(within(form).getByLabelText('Expires after (days)'), '7')
    await user.click(within(form).getByRole('button', { name: 'Create token' }))
    expect(await within(form).findByText('Too long.')).toBeInTheDocument()
  })

  it('a create that fails after the page is gone doesn’t reach its form (#311)', async () => {
    const user = userEvent.setup()
    let fail!: (error: Error) => void
    const creating = new Promise<Response>((_, reject) => (fail = reject))
    const fetchMock = stubApi('Viewer', {
      'GET /api/auth/tokens': () => Response.json([]),
      'POST /api/auth/tokens': () => creating,
    })

    const { unmount } = renderApp('/settings/access-tokens')
    await user.click(await screen.findByRole('button', { name: 'Create token' }))
    const form = screen.getByRole('form', { name: 'Create access token' })
    await user.type(within(form).getByLabelText('Name'), 'CI')
    await user.click(within(form).getByRole('button', { name: 'Create token' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true))
    unmount()

    expect(await settleWithoutWindow(() => fail(new TypeError('Failed to fetch')))).toEqual([])
  })

  it('revokes a token after confirmation', async () => {
    const user = userEvent.setup()
    let tokens = [token({ id: 3, name: 'Legacy' })]
    const fetchMock = stubApi('Viewer', {
      'GET /api/auth/tokens': () => Response.json(tokens),
      'DELETE /api/auth/tokens/3': () => {
        tokens = []
        return new Response(null, { status: 204 })
      },
    })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)

    renderApp('/settings/access-tokens')
    const revoke = await screen.findByRole('button', { name: 'Revoke Legacy' })
    await user.click(revoke)
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)

    await user.click(revoke)
    expect(await screen.findByText('No access tokens yet.')).toBeInTheDocument()
    expect(confirm).toHaveBeenCalledTimes(2)
  })

  it('says no token is needed with sign-in off', async () => {
    const fetchMock = stubApi('off')

    renderApp('/settings/access-tokens')

    expect(await screen.findByText(/Sign-in is off/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Create token' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/auth/tokens')
  })
})

describe('Settings > Users > tokens', () => {
  it('lets an Admin list and revoke a user’s tokens', async () => {
    const user = userEvent.setup()
    let tokens = [token({ id: 9, name: 'Build box' })]
    const users: User[] = [
      { id: 'u1', userName: 'admin', role: 'Admin', disabled: false },
      { id: 'u2', userName: 'bob', role: 'Viewer', disabled: false },
    ]
    const fetchMock = stubApi('Admin', {
      'GET /api/users': () => Response.json(users),
      'GET /api/users/u2/tokens': () => Response.json(tokens),
      'DELETE /api/users/u2/tokens/9': () => {
        tokens = []
        return new Response(null, { status: 204 })
      },
    })
    vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/settings/users')
    await user.click(await screen.findByRole('button', { name: 'Access tokens of bob' }))
    const panel = await screen.findByRole('region', { name: 'Access tokens of bob' })
    await user.click(await within(panel).findByRole('button', { name: 'Revoke Build box' }))

    expect(await within(panel).findByText('No access tokens.')).toBeInTheDocument()
    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith('/api/users/u2/tokens/9', expect.objectContaining({ method: 'DELETE' })),
    )
  })
})
