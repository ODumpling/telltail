import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { ErrorGroup, ErrorGroupDetail, ErrorGroupPage, Role } from '@/lib/api'
import { Route as ErrorsRoute, type ErrorsSearch } from '@/routes/errors.index'

const group: ErrorGroup = {
  fingerprint: '0123456789abcdef',
  title: 'System.InvalidOperationException: Order 1 has no lines',
  type: 'System.InvalidOperationException',
  culprit: 'Orders.OrderService.PlaceAsync',
  source: 'event',
  status: 'unresolved',
  regressed: false,
  count: 1234,
  events: 1234,
  spans: 0,
  firstSeen: '2026-12-01T12:00:00Z',
  lastSeen: '2026-12-03T12:00:00Z',
  services: ['billing', 'orders'],
  sampleEventId: '6f9619ff-8b86-d011-b42d-00c04fc964ff',
  sampleTraceId: null,
  sampleSpanId: null,
  trend: [0, 2, 5, 0],
  resolvedAt: null,
  ignoredUntil: null,
  regressedAt: null,
  statusChangedAt: null,
  statusChangedBy: null,
}
const regressed: ErrorGroup = {
  ...group,
  fingerprint: 'fedcba9876543210',
  title: 'PaymentDeclined: card declined',
  culprit: 'POST /pay',
  source: 'span',
  regressed: true,
  regressedAt: '2026-12-03T11:00:00Z',
  count: 3,
}

const page = (groups: ErrorGroup[]): ErrorGroupPage => ({
  groups,
  from: '2026-12-02T12:00:00Z',
  to: '2026-12-03T12:00:00Z',
  bucketSeconds: 3600,
  total: groups.length,
  counts: { unresolved: groups.length, resolved: 4, ignored: 0 },
  truncated: false,
})

function stubApi(role: Role = 'Admin', list: (url: URL) => Response = () => Response.json(page([group, regressed]))) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    if (url === '/api/auth/state') return role === 'Admin' ? signedIn() : signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/errors?')) return list(new URL(url, 'http://localhost'))
    if (url.startsWith(`/api/errors/${group.fingerprint}/status`) && init?.method === 'PUT')
      return Response.json({ ...group, status: 'resolved', resolvedAt: '2026-12-03T12:30:00Z' })
    if (url.startsWith(`/api/errors/${group.fingerprint}?`)) {
      const detail: ErrorGroupDetail = {
        group,
        from: '2026-12-02T12:00:00Z',
        to: '2026-12-03T12:00:00Z',
        bucketSeconds: 1440,
        sampleEvent: {
          id: group.sampleEventId!,
          timestamp: '2026-12-03T12:00:00Z',
          ingestedAt: '2026-12-03T12:00:00Z',
          level: 'Error',
          messageTemplate: 'Placing failed',
          message: 'Placing failed',
          templateHash: 1,
          exception: 'System.InvalidOperationException: Order 1 has no lines\n   at Orders.OrderService.PlaceAsync()',
          service: 'orders',
          environment: null,
          traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
          spanId: null,
          attributes: {},
          resource: {},
          apiKeyId: null,
          errorGroup: group.fingerprint,
        },
        sampleSpan: null,
      }
      return Response.json(detail)
    }
    if (url.startsWith('/api/errors/')) return new Response(null, { status: 404 })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const listUrls = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls.map(([input]) => String(input)).filter((u) => u.startsWith('/api/errors?')).map((u) => new URL(u, 'http://localhost'))

describe('Errors page', () => {
  it('lists groups with their trend, count, services and status, over the last 24 hours by default', async () => {
    const fetchMock = stubApi()

    renderApp('/errors')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByRole('link', { name: group.title })).toBeInTheDocument()
    expect(within(rows[1]).getByText('Orders.OrderService.PlaceAsync')).toBeInTheDocument()
    expect(within(rows[1]).getByRole('img', { name: '1,234 in the range' })).toBeInTheDocument()
    expect(within(rows[1]).getByText('billing, orders')).toBeInTheDocument()
    expect(within(rows[2]).getByText('Regressed')).toBeInTheDocument()
    expect(within(rows[2]).getByText('span')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Resolved\s*4/ })).toBeInTheDocument()

    const url = listUrls(fetchMock).at(-1)!
    expect(url.searchParams.get('status')).toBe('unresolved')
    expect(url.searchParams.get('sort')).toBe('lastSeen')
    expect(Date.parse(url.searchParams.get('to')!) - Date.parse(url.searchParams.get('from')!)).toBe(24 * 60 * 60_000)
  })

  it('applies the status tab, sort and search from the controls and the URL', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/errors?service=orders')

    await screen.findByRole('link', { name: group.title })
    expect(listUrls(fetchMock).at(-1)!.searchParams.get('service')).toBe('orders')
    expect(screen.getByRole('textbox', { name: 'Service' })).toHaveValue('orders')

    await user.click(screen.getByRole('button', { name: /^Resolved/ }))
    await waitFor(() => expect(listUrls(fetchMock).at(-1)!.searchParams.get('status')).toBe('resolved'))
    expect(router.state.location.search).toMatchObject({ status: 'resolved', service: 'orders' })

    await user.click(screen.getByRole('button', { name: 'Count' }))
    await waitFor(() => expect(listUrls(fetchMock).at(-1)!.searchParams.get('sort')).toBe('count'))

    await user.type(screen.getByRole('textbox', { name: 'Search errors' }), 'timeout')
    await user.click(screen.getByRole('button', { name: 'Search' }))
    await waitFor(() => expect(listUrls(fetchMock).at(-1)!.searchParams.get('q')).toBe('timeout'))
  })

  it('drops search values it doesn’t know', async () => {
    stubApi()
    const { router } = renderApp('/errors?status=open&sort=title&q=%20')

    await screen.findByRole('link', { name: group.title })
    expect(router.state.location.search).toEqual({})
  })

  it('lets Editors resolve a group from its row', async () => {
    const fetchMock = stubApi('Editor')
    const user = userEvent.setup()
    renderApp('/errors')

    const row = (await screen.findAllByRole('row'))[1]
    await user.click(within(row).getByRole('button', { name: 'Resolve' }))

    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/errors/${group.fingerprint}/status`,
        expect.objectContaining({ method: 'PUT', body: JSON.stringify({ status: 'resolved', ignoredUntil: null }) }),
      ),
    )
    const [, init] = fetchMock.mock.calls.find(([u]) => String(u).endsWith('/status'))!
    expect(init?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
  })

  it('hides status actions from Viewers', async () => {
    stubApi('Viewer')
    renderApp('/errors')

    await screen.findByRole('link', { name: group.title })
    expect(screen.queryByRole('button', { name: 'Resolve' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Ignore' })).not.toBeInTheDocument()
  })

  it('says when nothing is unresolved', async () => {
    stubApi('Admin', () => Response.json(page([])))
    renderApp('/errors')

    expect(await screen.findByText('No unresolved errors in this time range.')).toBeInTheDocument()
  })
})

describe('Error group page', () => {
  it('shows the group, its latest event and links to its occurrences', async () => {
    stubApi()
    renderApp(`/errors/${group.fingerprint}`)

    expect(await screen.findByRole('heading', { name: group.title })).toBeInTheDocument()
    expect(screen.getByText(/Order 1 has no lines\s+at Orders.OrderService.PlaceAsync/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Open event' })).toHaveAttribute('href', `/events/${group.sampleEventId}`)
    expect(screen.getByRole('link', { name: 'Open trace' })).toHaveAttribute('href', '/traces/4bf92f3577b34da6a3ce929d0e0e4736')
    const all = screen.getByRole('link', { name: 'All events in this group' })
    expect(new URL(all.getAttribute('href')!, 'http://localhost').searchParams.get('filter')).toBe(`@ErrorGroup = '${group.fingerprint}'`)
    expect(screen.getByRole('button', { name: 'Resolve' })).toBeInTheDocument()
  })

  it('says when there is no such group', async () => {
    stubApi()
    renderApp('/errors/aaaaaaaaaaaaaaaa')

    expect(await screen.findByRole('alert')).toHaveTextContent('No error group aaaaaaaaaaaaaaaa')
  })

  it('tells a user whose policies filter rows what they can search, and that they have no occurrence of a group in the range', async () => {
    const fetchMock = stubApi()
    const inner = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) =>
      String(input) === '/api/auth/state'
        ? Response.json({
            enabled: true,
            setupRequired: false,
            user: { userName: 'vic', role: 'Viewer', access: { policies: ['Tenant A'], filtersRows: true, hidden: [], refused: [], problem: null } },
          })
        : inner(input, init),
    )

    const { unmount } = renderApp('/errors')
    await waitFor(() => expect(screen.getByRole('textbox', { name: 'Search errors' })).toHaveAttribute('placeholder', 'Search title'))
    unmount()

    renderApp('/errors/aaaaaaaaaaaaaaaa')
    expect(await screen.findByRole('alert')).toHaveTextContent(
      'No occurrence of error group aaaaaaaaaaaaaaaa that you can read in this range (Last 24 hours). Try a wider one.',
    )
  })
})

describe('errors search', () => {
  it('trims text and drops blank values', () => {
    const validate = ErrorsRoute.options.validateSearch as (search: Record<string, unknown>) => ErrorsSearch
    expect(validate({ q: '  timeout  ', service: '   ' })).toMatchObject({ q: 'timeout', service: undefined })
    expect(validate({ q: 42 }).q).toBe('42')
  })
})
