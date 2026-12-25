import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { Role, StorageUsage, StorageUsageBreakdown, UsageBy } from '@/lib/api'

vi.mock('uplot', () => ({
  default: class {
    constructor(_options: unknown, _data: unknown, element: HTMLElement) {
      element.setAttribute('data-plotted', 'true')
    }
    setSize() {}
    destroy() {}
  },
}))

const storage: StorageUsage = {
  totalRows: 1000,
  totalBytes: 4096,
  hotRows: 1000,
  hotBytes: 4096,
  segmentCount: 0,
  segmentRows: 0,
  segmentBytes: 0,
  sidecarBytes: 0,
  rollupBytes: 0,
  segments: [],
  spans: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
  metrics: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
  profiles: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [], missingFramesFiles: [], cutSegmentCount: 0, cutSegmentBytes: 0 },
  lastRetentionRun: null,
}

const now = Date.parse('2026-12-04T12:00:00Z')

function breakdown(by: UsageBy, url: URL, overrides: Partial<StorageUsageBreakdown> = {}): StorageUsageBreakdown {
  return {
    by,
    from: url.searchParams.get('from')!,
    to: url.searchParams.get('to')!,
    total: { events: 1000, bytes: 200_000 },
    groups: [],
    other: null,
    bucketMs: null,
    skipped: 0,
    ...overrides,
  }
}

const responses: Record<UsageBy, (url: URL) => StorageUsageBreakdown> = {
  time: (url) =>
    breakdown('time', url, {
      bucketMs: 15 * 60_000,
      groups: [
        { key: '2026-12-04T10:00:00+00:00', label: null, events: 600, bytes: 120_000 },
        { key: '2026-12-04T11:30:00+00:00', label: null, events: 400, bytes: 80_000 },
      ],
    }),
  service: (url) =>
    breakdown('service', url, {
      groups: [
        { key: 'checkout', label: null, events: 700, bytes: 150_000 },
        { key: null, label: null, events: 100, bytes: 10_000 },
      ],
      other: { groups: 3, events: 200, bytes: 40_000 },
    }),
  level: (url) => breakdown('level', url, { groups: [{ key: 'Information', label: null, events: 1000, bytes: 200_000 }] }),
  eventType: (url) =>
    breakdown('eventType', url, {
      groups: [
        { key: 12345, label: 'Order {Id} placed', events: 900, bytes: 150_000 },
        { key: 678, label: 'Cache miss', events: 100, bytes: 50_000 },
      ],
    }),
  signal: (url) =>
    breakdown('signal', url, {
      groups: [
        { key: 4, label: 'Errors', events: 800, bytes: 160_000 },
        { key: 7, label: 'Checkout', events: 700, bytes: 150_000 },
      ],
      skipped: 2,
    }),
}

function stub(role: Role = 'Admin', overrides: Partial<typeof responses> = {}) {
  const usageRequests: URL[] = []
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname === '/api/auth/state') return role === 'Admin' ? signedIn() : signedInAs(role)
    if (url.pathname === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.pathname === '/api/admin/storage') return Response.json(storage)
    if (url.pathname === '/api/admin/storage/migration') return new Response(null, { status: 404 })
    if (url.pathname === '/api/admin/storage/usage') {
      usageRequests.push(url)
      const by = url.searchParams.get('by') as UsageBy
      return Response.json((overrides[by] ?? responses[by])(url))
    }
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return usageRequests
}

describe('Settings > Storage > What fills the store', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(now)
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('shows events over time, the breakdown with the rest as Other, and the noisiest event types linking to their events', async () => {
    const requests = stub()

    renderApp('/settings/storage')

    const table = await screen.findByRole('table', { name: 'Usage by service' })
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((r) => within(r).getAllByRole('cell')[0].textContent)).toEqual(['checkout', '(no service)', 'Other (3 more)'])
    expect(rows[0]).toHaveTextContent('146 KB')
    expect(rows[0]).toHaveTextContent('75.0%')
    expect(rows[2]).toHaveTextContent('20.0%')

    // The trend counts events only; the range's size comes from the breakdown.
    expect(await screen.findByText('1,000 events · 15 min per point')).toBeInTheDocument()
    expect(screen.getByText(/each event’s own timestamp, not when it was ingested/)).toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Events over time' })).toBeInTheDocument()
    expect(screen.getByText('1,000 events in this range · about 195 KB')).toBeInTheDocument()

    // The three views cover the same last 24 hours.
    const ranges = new Set(requests.map((u) => `${u.searchParams.get('from')}|${u.searchParams.get('to')}`))
    expect(ranges).toEqual(new Set(['2026-12-03T12:00:00.000Z|2026-12-04T12:00:00.000Z']))
    expect(requests.map((u) => u.searchParams.get('by')).sort()).toEqual(['eventType', 'service', 'time'])
    expect(requests.find((u) => u.searchParams.get('by') === 'eventType')!.searchParams.get('sort')).toBe('events')
    expect(requests.map((u) => `${u.searchParams.get('by')}:${u.searchParams.get('bytes')}:${u.searchParams.get('top')}`).sort()).toEqual([
      'eventType:null:10',
      'service:null:10',
      'time:false:null',
    ])

    const noisy = await screen.findByRole('table', { name: 'Noisiest event types' })
    const link = within(noisy).getByRole('link', { name: 'View events: Order {Id} placed' })
    const target = new URL(link.getAttribute('href')!, 'http://localhost')
    expect(target.pathname).toBe('/events')
    expect(target.searchParams.get('filter')).toBe('@EventType = 12345')
    expect(target.searchParams.get('from')).toBe('2026-12-03T12:00:00.000Z')
    expect(target.searchParams.get('to')).toBe('2026-12-04T12:00:00.000Z')

    // A service's events: no service is `= null`.
    const none = within(table).getByRole('link', { name: 'View events: (no service)' })
    expect(new URL(none.getAttribute('href')!, 'http://localhost').searchParams.get('filter')).toBe('@Service = null')
  })

  it('breaks down by signal, says signals overlap, and links to the signal selected', async () => {
    const requests = stub()
    const user = userEvent.setup()
    const { router } = renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Usage by service' })
    await user.click(within(screen.getByRole('group', { name: 'Break down by' })).getByRole('button', { name: 'Signal' }))

    const table = await screen.findByRole('table', { name: 'Usage by signal' })
    expect(screen.getByText(/each signal counts on its own/)).toBeInTheDocument()
    expect(screen.getByText(/2 signals aren’t counted/)).toBeInTheDocument()
    expect(router.state.location.search).toMatchObject({ by: 'signal' })
    const link = within(table).getByRole('link', { name: 'View events: Errors' })
    expect(new URL(link.getAttribute('href')!, 'http://localhost').searchParams.get('signals')).toBe('4')
    expect(requests.some((u) => u.searchParams.get('by') === 'signal')).toBe(true)
  })

  it('says why no signal is counted when every one is skipped', async () => {
    stub('Admin', { signal: (url) => breakdown('signal', url, { total: { events: 0, bytes: 0 }, skipped: 3 }) })
    const user = userEvent.setup()
    renderApp('/settings/storage?by=signal')

    expect(await screen.findByText(/3 signals aren’t counted/)).toBeInTheDocument()
    expect(screen.queryByText('No signals yet.')).not.toBeInTheDocument()
    expect(screen.queryByRole('table', { name: 'Usage by signal' })).not.toBeInTheDocument()

    // Without signals at all it says so.
    stub('Admin', { signal: (url) => breakdown('signal', url, { total: { events: 0, bytes: 0 } }) })
    await user.click(within(screen.getByRole('group', { name: 'Usage time range' })).getByRole('button', { name: 'Last hour' }))
    expect(await screen.findByText('No signals yet.')).toBeInTheDocument()
  })

  it('shares one query between the breakdown by event type ranked by events and the noisiest event types', async () => {
    const requests = stub()
    renderApp('/settings/storage?by=eventType&sort=events')

    await screen.findByRole('table', { name: 'Usage by event type' })
    await screen.findByRole('table', { name: 'Noisiest event types' })
    expect(requests.filter((u) => u.searchParams.get('by') === 'eventType')).toHaveLength(1)
  })

  it('keeps the views on screen while Refresh loads the range again', async () => {
    const requests = stub()
    const user = userEvent.setup()
    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Usage by service' })
    await screen.findByRole('table', { name: 'Noisiest event types' })
    vi.setSystemTime(now + 60_000)
    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    expect(screen.getByRole('table', { name: 'Usage by service' })).toBeInTheDocument()
    expect(screen.queryByText('Loading the breakdown…')).not.toBeInTheDocument()
    await waitFor(() =>
      expect(new Set(requests.filter((u) => u.searchParams.get('to') === '2026-12-04T12:01:00.000Z').map((u) => u.searchParams.get('by')))).toEqual(
        new Set(['time', 'service', 'eventType']),
      ),
    )
  })

  it('ranks by events and changes the range', async () => {
    const requests = stub()
    const user = userEvent.setup()
    const { router } = renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Usage by service' })
    await user.click(within(screen.getByRole('group', { name: 'Rank by' })).getByRole('button', { name: 'Events' }))
    await waitFor(() =>
      expect(requests.some((u) => u.searchParams.get('by') === 'service' && u.searchParams.get('sort') === 'events')).toBe(true),
    )
    const table = await screen.findByRole('table', { name: 'Usage by service' })
    expect(await within(table).findByRole('columnheader', { name: 'Share of events' })).toBeInTheDocument()

    await user.click(within(screen.getByRole('group', { name: 'Usage time range' })).getByRole('button', { name: 'Last 7 days' }))
    await waitFor(() => expect(requests.some((u) => u.searchParams.get('from') === '2026-11-27T12:00:00.000Z')).toBe(true))
    expect(router.state.location.search).toMatchObject({ range: '7d', sort: 'events' })
  })

  it('is hidden from non-Admins, who don’t query it', async () => {
    const requests = stub('Editor')

    renderApp('/settings/storage')

    expect(await screen.findByText('Total events')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'What fills the store' })).not.toBeInTheDocument()
    expect(requests).toEqual([])
  })
})
