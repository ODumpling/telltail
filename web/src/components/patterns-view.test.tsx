import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { EventPattern, EventPatterns } from '@/lib/api'
import { PatternText } from '@/components/patterns-view'
import { formatShare, labelText, sortPatterns } from '@/lib/patterns'

function pattern(overrides: Partial<EventPattern>): EventPattern {
  return {
    key: '0123456789abcdef',
    eventType: null,
    text: 'Started',
    templated: false,
    count: 1,
    sample: 'Started',
    filter: "@Pattern = '0123456789abcdef'",
    trend: [0, 1],
    ...overrides,
  }
}

const result = (patterns: EventPattern[], overrides: Partial<EventPatterns> = {}): EventPatterns => ({
  total: patterns.reduce((sum, p) => sum + p.count, 0),
  groups: patterns.length,
  truncated: false,
  from: '2026-12-05T10:00:00Z',
  to: '2026-12-05T12:00:00Z',
  bucket: '5m',
  times: ['2026-12-05T10:00:00Z', '2026-12-05T10:05:00Z', '2026-12-05T10:10:00Z'],
  patterns,
  trendsOmitted: false,
  ...overrides,
})

const signedInUser = pattern({
  key: 'aaaaaaaaaaaaaaaa',
  text: 'User {Id} signed in',
  templated: true,
  count: 6,
  sample: 'User 4 signed in',
  filter: "@Pattern = 'aaaaaaaaaaaaaaaa'",
  trend: [1, 2, 3],
})
const closed = pattern({
  key: 'bbbbbbbbbbbbbbbb',
  text: 'Connection from <ip> closed after <n> ms',
  count: 3,
  sample: 'Connection from 10.0.0.9 closed after 1200 ms',
  filter: "@Pattern = 'bbbbbbbbbbbbbbbb'",
  trend: [3, 0, 0],
})
const legacy = pattern({
  key: null,
  eventType: 7,
  text: 'Legacy run <n>',
  count: 1,
  sample: 'Legacy run 2',
  filter: '@EventType = 7 and @Pattern = null',
  trend: [0, 0, 1],
})

function stubApi(routes: Record<string, () => Response>) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    const match = Object.keys(routes).find((path) => url.startsWith(path))
    return match ? routes[match]() : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

describe('Patterns view', () => {
  it('lists patterns from /api/events/patterns with counts, shares and trends, without searching events', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([signedInUser, closed, legacy])),
      '/api/events': () => Response.json({ events: [] }),
    })

    renderApp('/events?view=patterns&filter=%40Level%20!%3D%20%27Debug%27')

    const table = await screen.findByRole('table', { name: 'Log patterns' })
    const rows = within(table).getAllByRole('row')
    expect(rows).toHaveLength(4)
    expect(rows[1]).toHaveTextContent('User {Id} signed in')
    expect(rows[1]).toHaveTextContent('Template')
    expect(within(rows[1]).getByText('6')).toBeInTheDocument()
    expect(within(rows[1]).getByText('60%')).toBeInTheDocument()
    expect(within(rows[1]).getByRole('img', { name: 'Trend: at most 3 per 5m' })).toBeInTheDocument()
    expect(rows[2]).toHaveTextContent('Connection from 10.0.0.9 closed after 1200 ms')
    expect(rows[3]).toHaveTextContent('Event type')
    expect(screen.getByText('3 patterns in 10 events.')).toBeInTheDocument()
    expect(within(screen.getByRole('group', { name: 'View' })).getByRole('button', { name: 'Patterns' })).toHaveAttribute('aria-pressed', 'true')
    // No live mode or export for patterns.
    expect(screen.queryByRole('button', { name: 'Live' })).not.toBeInTheDocument()

    expect(fetchMock).toHaveBeenCalledWith('/api/events/patterns?limit=50&filter=%40Level+%21%3D+%27Debug%27', expect.anything())
    expect(fetchMock.mock.calls.some(([input]) => String(input).startsWith('/api/events?'))).toBe(false)
  })

  it('switches between events and patterns through the URL', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([closed])),
      '/api/events': () => Response.json({ events: [] }),
    })
    const user = userEvent.setup()
    const { router } = renderApp('/events')
    await screen.findByText(/No events yet/)

    await user.click(screen.getByRole('button', { name: 'Patterns' }))
    expect(await screen.findByRole('table', { name: 'Log patterns' })).toBeInTheDocument()
    expect(router.state.location.search).toMatchObject({ view: 'patterns' })

    await user.click(within(screen.getByRole('group', { name: 'View' })).getByRole('button', { name: 'Events' }))
    await waitFor(() => expect(router.state.location.search).not.toHaveProperty('view'))
    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
  })

  it('narrows to a pattern, leaves one out, or lists its events', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([closed, legacy])),
      '/api/events': () => Response.json({ events: [] }),
    })
    const user = userEvent.setup()
    const { router } = renderApp("/events?view=patterns&filter=%40Service%20%3D%20'api'%20or%20%40Service%20%3D%20'web'")
    await screen.findByRole('table', { name: 'Log patterns' })

    await user.click(screen.getByRole('button', { name: 'Exclude pattern Legacy run <n>' }))
    await waitFor(() =>
      expect(router.state.location.search).toMatchObject({
        view: 'patterns',
        filter: "(@Service = 'api' or @Service = 'web') and not (@EventType = 7 and @Pattern = null)",
      }),
    )

    await user.click(await screen.findByRole('button', { name: 'Include pattern Connection from <ip> closed after <n> ms' }))
    await waitFor(() =>
      expect(router.state.location.search).toMatchObject({
        view: 'patterns',
        filter: "(@Service = 'api' or @Service = 'web') and not (@EventType = 7 and @Pattern = null) and @Pattern = 'bbbbbbbbbbbbbbbb'",
      }),
    )

    await user.click(await screen.findByRole('button', { name: 'View events of pattern Connection from <ip> closed after <n> ms' }))
    await waitFor(() => expect(router.state.location.search).not.toHaveProperty('view'))
    expect(router.state.location.search).toMatchObject({
      filter: "(@Service = 'api' or @Service = 'web') and not (@EventType = 7 and @Pattern = null) and @Pattern = 'bbbbbbbbbbbbbbbb'",
    })
  })

  it('narrows again when the filter ends with the clause after a top-level or', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([closed])),
    })
    const user = userEvent.setup()
    const typed = "@Service = 'a' or @Service = 'b' and @Pattern = 'bbbbbbbbbbbbbbbb'"
    const { router } = renderApp(`/events?view=patterns&filter=${encodeURIComponent(typed)}`)
    await screen.findByRole('table', { name: 'Log patterns' })

    await user.click(screen.getByRole('button', { name: 'Include pattern Connection from <ip> closed after <n> ms' }))
    await waitFor(() =>
      expect(router.state.location.search).toMatchObject({ filter: `(${typed}) and @Pattern = 'bbbbbbbbbbbbbbbb'` }),
    )
  })

  it('names actions with the pattern cut to 80 characters', async () => {
    const long = pattern({ text: `Request ${'x'.repeat(200)} failed` })
    stubApi({ '/api/version': version, '/api/events/patterns': () => Response.json(result([long])) })
    renderApp('/events?view=patterns')
    await screen.findByRole('table', { name: 'Log patterns' })

    expect(screen.getByRole('button', { name: `Include pattern Request ${'x'.repeat(72)}…` })).toBeInTheDocument()
    expect(labelText('short')).toBe('short')
    expect(labelText('😀'.repeat(81))).toBe(`${'😀'.repeat(80)}…`)
  })

  it('says when trends are left out', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () =>
        Response.json(result([{ ...closed, trend: null }], { bucket: null, times: [], trendsOmitted: true })),
    })
    renderApp('/events?view=patterns')
    expect(await screen.findByText(/Trends are left out/)).toBeInTheDocument()
  })

  it('sorts by events or by pattern, either way', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([signedInUser, closed, legacy])),
    })
    const user = userEvent.setup()
    renderApp('/events?view=patterns')
    const table = await screen.findByRole('table', { name: 'Log patterns' })
    const texts = () => within(table).getAllByRole('row').slice(1).map((row) => within(row).getAllByRole('cell')[1].textContent)

    expect(within(table).getByRole('columnheader', { name: 'Events' })).toHaveAttribute('aria-sort', 'descending')
    expect(texts()).toEqual(['6', '3', '1'])
    await user.click(within(table).getByRole('button', { name: 'Events' }))
    expect(within(table).getByRole('columnheader', { name: 'Events' })).toHaveAttribute('aria-sort', 'ascending')
    expect(texts()).toEqual(['1', '3', '6'])

    await user.click(within(table).getByRole('button', { name: 'Pattern' }))
    expect(within(table).getByRole('columnheader', { name: 'Pattern' })).toHaveAttribute('aria-sort', 'ascending')
    expect(within(table).getAllByRole('row')[1]).toHaveTextContent('Connection from')
  })

  it('says when the search finds no events, and when more patterns than listed', async () => {
    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([], { from: null, bucket: null, times: [] })),
    })
    const { unmount } = renderApp('/events?view=patterns&filter=x&range=1h')
    expect(await screen.findByText('No events match this search in this time range.')).toBeInTheDocument()
    unmount()

    stubApi({
      '/api/version': version,
      '/api/events/patterns': () => Response.json(result([signedInUser], { total: 90, groups: 120, truncated: true })),
    })
    renderApp('/events?view=patterns')
    expect(await screen.findByText('The 1 largest of 120 patterns in 90 events.')).toBeInTheDocument()
  })

  it('reports a failed load and a rejected filter', async () => {
    stubApi({ '/api/version': version, '/api/events/patterns': () => new Response(null, { status: 500 }) })
    const { unmount } = renderApp('/events?view=patterns')
    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load patterns')
    unmount()

    stubApi({
      '/api/version': version,
      '/api/events/patterns': () =>
        Response.json({ errors: { filter: ['Expected a value after =.'] }, position: 8, length: 0 }, { status: 400 }),
    })
    renderApp('/events?view=patterns&filter=%40Level%20%3D')
    expect(await screen.findByText(/Expected a value after =/)).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('ignores an unknown view', async () => {
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })
    const { router } = renderApp('/events?view=other')
    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
    expect(router.state.location.search).not.toHaveProperty('view')
  })
})

describe('Pattern text', () => {
  it('marks masked tokens, or a template’s holes but not its literal braces', () => {
    const { container, rerender } = render(<PatternText pattern={{ text: 'GET <path> from <ip> took <n> ms (<*>)', templated: false }} />)
    expect([...container.querySelectorAll('mark')].map((m) => m.textContent)).toEqual(['<path>', '<ip>', '<n>', '<*>'])

    rerender(<PatternText pattern={{ text: 'Order {OrderId} for {{literal}} {@Customer} took {Elapsed:0.0} ms', templated: true }} />)
    expect([...container.querySelectorAll('mark')].map((m) => m.textContent)).toEqual(['{OrderId}', '{@Customer}', '{Elapsed:0.0}'])
    expect(container).toHaveTextContent('Order {OrderId} for {{literal}} {@Customer} took {Elapsed:0.0} ms')

    rerender(<PatternText pattern={{ text: 'a <n> {b}', templated: false }} />)
    expect([...container.querySelectorAll('mark')].map((m) => m.textContent)).toEqual(['<n>'])
  })

  it('formats shares and sorts ties by text', () => {
    expect(formatShare(1, 3)).toBe('33.3%')
    expect(formatShare(1, 10_000)).toBe('<0.1%')
    expect(formatShare(0, 0)).toBe('0%')
    const a = pattern({ text: 'b', count: 2 })
    const b = pattern({ text: 'a', count: 2 })
    expect(sortPatterns([a, b], { by: 'count', descending: true }).map((p) => p.text)).toEqual(['a', 'b'])
    expect(sortPatterns([b, a], { by: 'text', descending: true }).map((p) => p.text)).toEqual(['b', 'a'])
  })
})
