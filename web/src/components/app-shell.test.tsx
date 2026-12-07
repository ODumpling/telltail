import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'

/** Signed in; `/api/version` answers with a copy of `response`, events, signals, computed fields, workspaces and query history are empty. */
function stubFetch(response: Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/signals' || url === '/api/computed-fields' || url === '/api/workspaces' || url.startsWith('/api/query-history')) return Response.json([])
    return url === '/api/version' ? response.clone() : Response.json({ events: [] })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('AppShell', () => {
  it('shows the server version from /api/version', async () => {
    const fetchMock = stubFetch(Response.json({ name: 'TellTail', version: '1.2.3', commit: 'abc1234' }))

    renderApp('/events')

    expect(await screen.findByText('v1.2.3')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/version', expect.anything())
  })

  it('reports an unreachable server', async () => {
    stubFetch(new Response(null, { status: 503 }))

    renderApp('/events')

    expect(await screen.findByText('Server unreachable')).toBeInTheDocument()
  })

  it('renders main navigation and redirects / to Events', async () => {
    stubFetch(Response.json({ name: 'TellTail', version: '1.2.3', commit: 'abc1234' }))

    renderApp('/')

    expect(await screen.findByRole('heading', { name: 'Events' })).toBeInTheDocument()
    const nav = screen.getByRole('navigation', { name: 'Main' })
    for (const label of ['Events', 'Traces', 'Dashboards', 'Alerts', 'Settings']) {
      expect(nav).toHaveTextContent(label)
    }
    expect(screen.getByRole('link', { name: 'Events' })).toHaveAttribute('aria-current', 'page')
  })

  it('shows the signed-in user and signs out to the login page', async () => {
    const user = userEvent.setup()
    const fetchMock = stubFetch(Response.json({ name: 'TellTail', version: '1.2.3', commit: null }))

    const { router } = renderApp('/events')

    expect(await screen.findByText('admin')).toBeInTheDocument()
    fetchMock.mockImplementation(async (input) =>
      String(input) === '/api/auth/state'
        ? Response.json({ enabled: true, setupRequired: false, user: null })
        : new Response(null, { status: 204 }),
    )
    await user.click(screen.getByRole('button', { name: 'Sign out' }))

    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument()
    await waitFor(() => expect(router.state.location.pathname).toBe('/login'))
    expect(fetchMock).toHaveBeenCalledWith('/api/auth/logout', expect.objectContaining({ method: 'POST' }))
  })

  it('stays signed in when sign out fails', async () => {
    const user = userEvent.setup()
    const fetchMock = stubFetch(Response.json({ name: 'TellTail', version: '1.2.3', commit: null }))

    const ok = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) =>
      String(input) === '/api/auth/logout' ? new Response(null, { status: 500 }) : ok(input, init),
    )

    const { router } = renderApp('/events')

    await user.click(await screen.findByRole('button', { name: 'Sign out' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Sign out failed.')
    expect(router.state.location.pathname).toBe('/events')
    expect(fetchMock).toHaveBeenCalledWith('/api/auth/logout', expect.anything())
  })
})
