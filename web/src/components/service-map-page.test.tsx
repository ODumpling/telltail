import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { ServiceMap } from '@/lib/api'

const map: ServiceMap = {
  from: '2026-12-03T12:00:00Z',
  to: '2026-12-03T13:00:00Z',
  nodes: [
    { name: 'checkout', kind: 'service', stats: { requests: 7200, errors: 72, p50Ns: 40e6, p95Ns: 180e6, p99Ns: 1.5e9 }, truncated: false },
    { name: 'postgresql', kind: 'database', stats: { requests: 3600, errors: 0, p50Ns: 900e3, p95Ns: 5e6, p99Ns: 11e6 }, truncated: false },
    { name: 'frontend', kind: 'service', stats: null, truncated: false },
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
  it('draws services and calls for the range the server picks by default', async () => {
    const fetchMock = stubApi(() => Response.json(map))

    renderApp('/service-map')

    const canvas = await screen.findByRole('group', { name: 'Service map' })
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toHaveTextContent('2.00/s · 1.0% err · p95 180 ms')
    expect(within(canvas).getByRole('button', { name: /^postgresql \(Database\)/ })).toHaveTextContent('1.00/s · 0% err · p95 5.00 ms')
    expect(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ })).toHaveTextContent('Calls out only')
    expect(within(canvas).getByRole('button', { name: 'Calls from frontend to checkout' })).toBeInTheDocument()
    // A node's name says its numbers too.
    expect(within(canvas).getByRole('button', { name: 'checkout (Service): 7,200 requests, 1.0% errors, p95 180 ms' })).toBeInTheDocument()
    expect(within(canvas).getByRole('button', { name: 'frontend (Service): calls out only' })).toBeInTheDocument()

    // No bounds sent: the server's default (an hour, or its maximum range when shorter), named once it answers.
    const url = mapUrls(fetchMock).at(-1)!
    expect([url.searchParams.has('from'), url.searchParams.has('to')]).toEqual([false, false])
    expect(screen.getByRole('button', { name: 'Time range: Last hour' })).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Main' })).toHaveTextContent('Service map')
  })

  it('shows a shorter range the server picked, and links traces to it', async () => {
    const short = { ...map, from: '2026-12-03T12:30:00Z' }
    stubApi(() => Response.json(short))
    const user = userEvent.setup()
    const { router } = renderApp('/service-map')

    await user.click(await screen.findByRole('button', { name: /^checkout \(Service\)/ }))

    expect(screen.getByRole('button', { name: 'Time range: Default range' })).toBeInTheDocument()
    expect(screen.getByText(/^Spans starting/)).toHaveTextContent(
      `Spans starting ${new Date(short.from).toLocaleString()} to ${new Date(short.to).toLocaleString()}`,
    )
    await user.click(screen.getByRole('link', { name: 'View traces' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    expect(router.state.location.search).toMatchObject({ from: short.from, to: short.to })
  })

  it('closes the details with Escape, returning focus to the map', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })

    await user.click(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ }))
    const details = screen.getByRole('complementary', { name: 'Details' })
    within(details).getByRole('button', { name: 'Close details' }).focus()
    await user.keyboard('{Escape}')

    expect(screen.queryByRole('complementary', { name: 'Details' })).toBeNull()
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toHaveFocus()
  })

  it('moves focus to a call opened from the details, where Escape still closes them', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })

    within(canvas).getByRole('button', { name: /^checkout \(Service\)/ }).focus()
    await user.keyboard('{Enter}')
    const details = screen.getByRole('complementary', { name: 'Details' })
    // Opening a node leaves focus on the map.
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toHaveFocus()
    within(details).getByRole('button', { name: /postgresql/ }).focus()
    await user.keyboard('{Enter}')

    expect(within(details).getByRole('heading', { name: 'checkout → postgresql' })).toHaveFocus()
    await user.keyboard('{Escape}')
    expect(screen.queryByRole('complementary', { name: 'Details' })).toBeNull()
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toHaveFocus()
  })

  it('returns focus to the map when the details are closed with their button', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })

    await user.click(within(canvas).getByRole('button', { name: 'Calls from checkout to postgresql' }))
    within(screen.getByRole('complementary', { name: 'Details' })).getByRole('button', { name: 'Close details' }).focus()
    await user.keyboard('{Enter}')

    expect(screen.queryByRole('complementary', { name: 'Details' })).toBeNull()
    // The map's tab stop: its first node.
    expect(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ })).toHaveFocus()
  })

  it('moves focus to the first node when a refetch drops the focused one', async () => {
    let body = map
    stubApi(() => Response.json(body))
    const user = userEvent.setup()
    const { queryClient } = renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })
    within(canvas).getByRole('button', { name: /^frontend \(Service\)/ }).focus()
    await user.keyboard('{End}')
    expect(within(canvas).getByRole('button', { name: /^postgresql \(Database\)/ })).toHaveFocus()

    body = { ...map, nodes: map.nodes.filter((n) => n.name !== 'postgresql'), edges: map.edges.slice(0, 1) }
    await queryClient.refetchQueries({ queryKey: ['traces', 'service-map'] })

    await waitFor(() => expect(within(canvas).queryByRole('button', { name: /^postgresql/ })).toBeNull())
    expect(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ })).toHaveFocus()
  })

  it('shows a node’s numbers and links to its traces in the same range', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    const { router } = renderApp('/service-map?range=24h')

    await user.click(await screen.findByRole('button', { name: /^checkout \(Service\)/ }))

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
      filter: "(@Service = 'checkout' or not has(@Service)) and @Kind in ['Client', 'Producer'] and (`db.system.name` = 'postgresql' or `db.system` = 'postgresql')",
      // The range the server mapped, as it picked it.
      from: map.from,
      to: map.to,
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

  it('is one tab stop, moved through the services with the arrow keys', async () => {
    stubApi(() => Response.json(map))
    const user = userEvent.setup()
    renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })
    const node = (name: RegExp) => within(canvas).getByRole('button', { name })

    // Reading order: frontend, then checkout, then postgresql; calls are reached from the details instead.
    expect(within(canvas).getAllByRole('button').filter((b) => b.getAttribute('tabindex') === '0')).toEqual([node(/^frontend \(Service\)/)])
    expect(within(canvas).getByRole('button', { name: 'Calls from frontend to checkout' })).toHaveAttribute('tabindex', '-1')
    node(/^frontend \(Service\)/).focus()

    await user.keyboard('{ArrowRight}')
    expect(node(/^checkout \(Service\)/)).toHaveFocus()
    expect(node(/^checkout \(Service\)/)).toHaveAttribute('tabindex', '0')
    expect(node(/^frontend \(Service\)/)).toHaveAttribute('tabindex', '-1')
    await user.keyboard('{End}')
    expect(node(/^postgresql \(Database\)/)).toHaveFocus()
    await user.keyboard('{ArrowDown}')
    expect(node(/^postgresql \(Database\)/)).toHaveFocus()
    await user.keyboard('{Home}{ArrowRight}{Enter}')

    const details = screen.getByRole('complementary', { name: 'Details' })
    expect(within(details).getByRole('heading', { name: 'checkout' })).toBeInTheDocument()
    await user.click(within(details).getByRole('button', { name: /postgresql/ }))
    expect(within(details).getByRole('heading', { name: 'checkout → postgresql' })).toBeInTheDocument()
    // A visible ring when focused from the keyboard.
    expect(node(/^checkout \(Service\)/).querySelector('rect')).toHaveClass('group-focus-visible:block')
  })

  it('says when a node was left out by the limit, and shows the range mapped', async () => {
    stubApi(() =>
      Response.json({ ...map, nodes: [...map.nodes.slice(0, 2), { ...map.nodes[2], truncated: true }], truncated: true }),
    )
    const user = userEvent.setup()
    renderApp('/service-map?to=2026-12-03T13:00:00Z')

    const canvas = await screen.findByRole('group', { name: 'Service map' })
    expect(screen.getByText(/Showing the busiest services and calls only/)).toBeInTheDocument()
    expect(screen.getByText(/^Spans starting/)).toHaveTextContent(
      `Spans starting ${new Date(map.from).toLocaleString()} to ${new Date(map.to).toLocaleString()}`,
    )
    expect(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ })).toHaveTextContent('Not among the busiest')

    await user.click(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ }))
    expect(screen.getByRole('complementary', { name: 'Details' })).toHaveTextContent('Not among the busiest nodes; stats omitted.')
  })

  it('shows the server’s reason when the range is wider than it allows', async () => {
    stubApi(() =>
      Response.json(
        { code: 'range_too_large', detail: 'The time range is wider than 30 minutes, the most this server searches. Narrow it, then try again.' },
        { status: 400 },
      ),
    )
    renderApp('/service-map')
    expect(await screen.findByRole('alert')).toHaveTextContent('wider than 30 minutes')
  })

  it('keeps the map and its details when a refetch fails, saying why', async () => {
    let fail = false
    stubApi(() =>
      fail
        ? Response.json(
            { code: 'query_timeout', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.' },
            { status: 503 },
          )
        : Response.json(map),
    )
    const user = userEvent.setup()
    const { queryClient } = renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })
    await user.click(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ }))
    within(screen.getByRole('complementary', { name: 'Details' })).getByRole('button', { name: 'Close details' }).focus()

    fail = true
    await queryClient.refetchQueries({ queryKey: ['traces', 'service-map'] })

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again. Showing the map loaded before.',
    )
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toBeInTheDocument()
    const details = screen.getByRole('complementary', { name: 'Details' })
    expect(within(details).getByRole('heading', { name: 'checkout' })).toBeInTheDocument()
    expect(within(details).getByRole('button', { name: 'Close details' })).toHaveFocus()
  })

  it('keeps the map when Refresh fails, and shows it again when Refresh succeeds', async () => {
    let fail = false
    const fetchMock = stubApi(() =>
      fail
        ? Response.json(
            { code: 'query_timeout', detail: 'The query ran longer than 30 seconds and was stopped. Narrow the time range or the filter, then try again.' },
            { status: 503 },
          )
        : Response.json(map),
    )
    const user = userEvent.setup()
    renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })
    await user.click(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ }))

    fail = true
    const before = mapUrls(fetchMock).length
    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Showing the map loaded before.')
    expect(mapUrls(fetchMock)).toHaveLength(before + 1)
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toBeInTheDocument()
    expect(within(screen.getByRole('complementary', { name: 'Details' })).getByRole('heading', { name: 'checkout' })).toBeInTheDocument()

    fail = false
    await user.click(screen.getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    expect(within(canvas).getByRole('button', { name: /^checkout \(Service\)/ })).toBeInTheDocument()
  })

  it('closes the details when a refetch drops what they show, returning focus to the map', async () => {
    let body = map
    stubApi(() => Response.json(body))
    const user = userEvent.setup()
    const { queryClient } = renderApp('/service-map')
    const canvas = await screen.findByRole('group', { name: 'Service map' })
    await user.click(within(canvas).getByRole('button', { name: /^postgresql \(Database\)/ }))
    within(screen.getByRole('complementary', { name: 'Details' })).getByRole('button', { name: 'Close details' }).focus()

    body = { ...map, nodes: map.nodes.filter((n) => n.name !== 'postgresql'), edges: map.edges.slice(0, 1) }
    await queryClient.refetchQueries({ queryKey: ['traces', 'service-map'] })

    await waitFor(() => expect(within(canvas).queryByRole('button', { name: /^postgresql/ })).toBeNull())
    expect(screen.queryByRole('complementary', { name: 'Details' })).toBeNull()
    expect(within(canvas).getByRole('button', { name: /^frontend \(Service\)/ })).toHaveFocus()

    // Cleared, not hidden: the node coming back doesn't reopen them.
    body = map
    await queryClient.refetchQueries({ queryKey: ['traces', 'service-map'] })
    expect(await within(canvas).findByRole('button', { name: /^postgresql \(Database\)/ })).toBeInTheDocument()
    expect(screen.queryByRole('complementary', { name: 'Details' })).toBeNull()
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
