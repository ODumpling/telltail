import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { ServiceMap } from '@/lib/api'

const map: ServiceMap = {
  from: '2026-12-03T12:00:00Z',
  to: '2026-12-03T13:00:00Z',
  nodes: [
    { name: 'checkout', kind: 'service', stats: { requests: 7200, errors: 72, p50Ns: 40e6, p95Ns: 180e6, p99Ns: 1.5e9 } },
    { name: 'postgresql', kind: 'database', stats: { requests: 3600, errors: 0, p50Ns: 900e3, p95Ns: 5e6, p99Ns: 11e6 } },
    { name: 'frontend', kind: 'service', stats: null },
  ],
  edges: [
    { source: 'frontend', target: 'checkout', targetKind: 'service', stats: { requests: 7200, errors: 72, p50Ns: 40e6, p95Ns: 180e6, p99Ns: 1.5e9 } },
    { source: 'checkout', target: 'postgresql', targetKind: 'database', stats: { requests: 3600, errors: 0, p50Ns: 900e3, p95Ns: 5e6, p99Ns: 11e6 } },
  ],
  truncated: false,
}

function stubApi(body: (url: URL) => Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/traces/service-map?')) return body(new URL(url, 'http://localhost'))
    if (url.startsWith('/api/traces?')) return Response.json({ traces: [], truncated: false })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const mapUrls = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls.map(([input]) => String(input)).filter((u) => u.startsWith('/api/traces/service-map?')).map((u) => new URL(u, 'http://localhost'))

describe('Service map page', () => {
  it('draws services and calls for the last hour by default', async () => {
    const fetchMock = stubApi(() => Response.json(map))

    renderApp('/service-map')

    const canvas = await screen.findByRole('group', { name: 'Service map' })
    expect(within(canvas).getByRole('button', { name: 'checkout (Service)' })).toHaveTextContent('2.00/s · 1.0% err · p95 180 ms')
    expect(within(canvas).getByRole('button', { name: 'postgresql (Database)' })).toHaveTextContent('1.00/s · 0% err · p95 5.00 ms')
    expect(within(canvas).getByRole('button', { name: 'frontend (Service)' })).toHaveTextContent('Calls out only')
    expect(within(canvas).getByRole('button', { name: 'Calls from frontend to checkout' })).toBeInTheDocument()

    const url = mapUrls(fetchMock).at(-1)!
    expect(Date.parse(url.searchParams.get('to')!) - Date.parse(url.searchParams.get('from')!)).toBe(60 * 60_000)
    expect(screen.getByRole('button', { name: 'Time range: Last hour' })).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Main' })).toHaveTextContent('Service map')
  })

  it('shows a node’s numbers and links to its traces in the same range', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    const { router } = renderApp('/service-map?range=24h')

    await user.click(await screen.findByRole('button', { name: 'checkout (Service)' }))

    const details = screen.getByRole('complementary', { name: 'Details' })
    expect(within(details).getByRole('heading', { name: 'checkout' })).toBeInTheDocument()
    const values = Object.fromEntries(
      within(details).getAllByRole('term').map((term) => [term.textContent, term.nextElementSibling?.textContent]),
    )
    expect(values).toEqual({
      Requests: '7,200',
      Rate: '2.00/s',
      Errors: '72',
      'Error rate': '1.0%',
      'Latency p50': '40.0 ms',
      'Latency p95': '180 ms',
      'Latency p99': '1.50 s',
    })
    expect(within(details).getByRole('button', { name: /postgresql/ })).toBeInTheDocument()

    await user.click(within(details).getByRole('link', { name: 'View failed traces' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    expect(router.state.location.search).toMatchObject({
      filter: "(@Service = 'checkout' or `peer.service` = 'checkout') and @Status = 'Error'",
      range: '24h',
    })
  })

  it('opens a call from the details and links to the calling spans', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    const { router } = renderApp('/service-map')

    await user.click(await screen.findByRole('button', { name: 'Calls from checkout to postgresql' }))

    const details = screen.getByRole('complementary', { name: 'Details' })
    expect(within(details).getByRole('heading', { name: 'checkout → postgresql' })).toBeInTheDocument()
    expect(within(details).getByText('Calls to database')).toBeInTheDocument()
    // No failures, so no failed-traces link.
    expect(within(details).queryByRole('link', { name: 'View failed traces' })).toBeNull()

    await user.click(within(details).getByRole('link', { name: 'View traces' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    expect(router.state.location.search).toMatchObject({
      filter: "@Service = 'checkout' and @Kind in ['Client', 'Producer'] and (`db.system.name` = 'postgresql' or `db.system` = 'postgresql')",
      range: '1h',
    })
  })

  it('reloads for another range and offers no all-time range', async () => {
    const fetchMock = stubApi(() => Response.json(map))
    const user = userEvent.setup()
    const { router } = renderApp('/service-map')
    await screen.findByRole('group', { name: 'Service map' })

    await user.click(screen.getByRole('button', { name: 'Time range: Last hour' }))
    expect(screen.queryByRole('button', { name: 'All time' })).toBeNull()
    await user.click(screen.getByRole('button', { name: 'Last 7 days' }))

    await waitFor(() => expect(router.state.location.search).toMatchObject({ range: '7d' }))
    await waitFor(() => {
      const url = mapUrls(fetchMock).at(-1)!
      expect(Date.parse(url.searchParams.get('to')!) - Date.parse(url.searchParams.get('from')!)).toBe(7 * 24 * 60 * 60_000)
    })
  })

  it('says when there are no spans', async () => {
    stubApi(() => Response.json({ ...map, nodes: [], edges: [] }))
    renderApp('/service-map')
    expect(await screen.findByText(/No spans in this time range/)).toBeInTheDocument()
  })

  it('shows the server’s reason when the query hits a limit', async () => {
    stubApi(() =>
      Response.json(
        { code: 'query_timeout', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.' },
        { status: 503 },
      ),
    )
    renderApp('/service-map')
    expect(await screen.findByRole('alert')).toHaveTextContent('The query ran longer than 30 seconds')
  })
})
