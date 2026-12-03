import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { renderApp } from '@/test/render-app'

function stubFetch(response: Response) {
  const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(response)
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
    for (const label of ['Events', 'Traces', 'Signals', 'Dashboards', 'Alerts', 'Settings']) {
      expect(nav).toHaveTextContent(label)
    }
    expect(screen.getByRole('link', { name: 'Events' })).toHaveAttribute('aria-current', 'page')
  })
})
