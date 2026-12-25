import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { Segment, StorageUsage } from '@/lib/api'
import { formatBytes } from '@/lib/format'

function segment(overrides: Partial<Segment>): Segment {
  return {
    id: '0193f000-0000-7000-8000-000000000001',
    path: 'segments/events/2026/12/03/seg-0193f000-0000-7000-8000-000000000001.parquet',
    minTimestamp: '2026-12-03T10:00:00Z',
    maxTimestamp: '2026-12-03T10:14:59Z',
    rows: 1000,
    bytes: 2048,
    services: ['orders'],
    levels: ['Information'],
    sealedAt: '2026-12-03T10:15:00Z',
    ...overrides,
  }
}

function stubStorage(...responses: (StorageUsage | Response)[]) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    if (String(input) === '/api/auth/state') return signedIn()
    if (String(input) === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (String(input) !== '/api/admin/storage') return new Response(null, { status: 404 })
    const next = responses.length > 1 ? responses.shift()! : responses[0]
    return next instanceof Response ? next : Response.json(next)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const usage: StorageUsage = {
  totalRows: 1_250_000,
  totalBytes: 3.5 * 1024 * 1024,
  hotRows: 250_000,
  hotBytes: 1024 * 1024,
  segmentCount: 2,
  segmentRows: 1_000_000,
  segmentBytes: 2 * 1024 * 1024,
  sidecarBytes: 0,
  rollupBytes: 0,
  segments: [
    segment({ id: 'b', rows: 600_000, bytes: 1536 * 1024, services: ['orders', 'payments'] }),
    segment({ id: 'a', rows: 400_000, bytes: 512 * 1024, services: [] }),
  ],
  spans: {
    totalRows: 7_000,
    totalBytes: 512 * 1024,
    hotRows: 2_000,
    segmentCount: 1,
    segmentRows: 5_000,
    segmentBytes: 512 * 1024,
    sidecarBytes: 0,
    segments: [
      segment({
        id: 's',
        path: 'segments/spans/2026/12/03/seg-s.parquet',
        rows: 5_000,
        bytes: 512 * 1024,
        services: ['gateway'],
      }),
    ],
  },
  metrics: {
    totalRows: 40_000,
    totalBytes: 256 * 1024,
    hotRows: 10_000,
    segmentCount: 1,
    segmentRows: 30_000,
    segmentBytes: 128 * 1024,
    sidecarBytes: 0,
    segments: [
      segment({
        id: 'm',
        path: 'segments/metrics/2026/12/03/seg-m.parquet',
        rows: 30_000,
        bytes: 128 * 1024,
        services: ['checkout'],
      }),
    ],
  },
  profiles: {
    totalRows: 9_000,
    totalBytes: 64 * 1024,
    hotRows: 1_000,
    segmentCount: 1,
    segmentRows: 8_000,
    segmentBytes: 64 * 1024,
    sidecarBytes: 0,
    missingFramesFiles: [],
    cutSegmentCount: 0,
    cutSegmentBytes: 0,
    segments: [
      segment({
        id: 'p',
        path: 'segments/profiles/2026/12/03/seg-p.parquet',
        rows: 8_000,
        bytes: 64 * 1024,
        services: ['checkout'],
      }),
    ],
  },
  lastRetentionRun: null,
}

function stat(label: string) {
  return screen.getByText(label, { selector: 'dt' }).parentElement!
}

describe('Settings > Storage', () => {
  it('shows totals, hot table, segment counts and the event and span segment lists', async () => {
    stubStorage(usage)

    renderApp('/settings/storage')

    const eventSegments = await screen.findByRole('table', { name: 'Event segments' })
    const rows = within(eventSegments).getAllByRole('row')
    expect(screen.getByRole('link', { name: 'Storage' })).toHaveAttribute('aria-current', 'page')
    expect(stat('Total events')).toHaveTextContent((1_250_000).toLocaleString())
    expect(stat('Total spans')).toHaveTextContent((7_000).toLocaleString())
    expect(stat('On disk')).toHaveTextContent('3.5 MB')
    expect(stat('Metric data points')).toHaveTextContent((40_000).toLocaleString())
    expect(stat('Metric data points')).toHaveTextContent('Hot table and segments · 256 KB')
    expect(stat('Hot table')).toHaveTextContent((263_000).toLocaleString())
    expect(stat('Hot table')).toHaveTextContent(
      `${(250_000).toLocaleString()} events · ${(2_000).toLocaleString()} spans · ${(10_000).toLocaleString()} metric data points · ${(1_000).toLocaleString()} profile samples not yet sealed · 1.0 MB`,
    )
    expect(stat('Event segments')).toHaveTextContent(/^Event segments2/)
    expect(stat('Event segments')).toHaveTextContent(`${(1_000_000).toLocaleString()} events · 2.0 MB`)
    expect(stat('Span segments')).toHaveTextContent(/^Span segments1/)
    expect(stat('Span segments')).toHaveTextContent(`${(5_000).toLocaleString()} spans · 512 KB`)
    expect(stat('Metric segments')).toHaveTextContent(/^Metric segments1/)
    expect(stat('Metric segments')).toHaveTextContent(`${(30_000).toLocaleString()} data points · 128 KB`)
    expect(stat('Profile samples')).toHaveTextContent(`${(9_000).toLocaleString()}Hot table and segments · 64 KB`)
    expect(stat('Profile segments')).not.toHaveTextContent('row groups')
    expect(stat('Profile segments')).toHaveTextContent(`Profile segments1${(8_000).toLocaleString()} samples · 64 KB`)

    expect(rows).toHaveLength(3)
    const newest = rows[1]
    const [range, events, size, services] = within(newest).getAllByRole('cell')
    expect(within(range).getByText(new Date('2026-12-03T10:00:00Z').toLocaleString())).toHaveAttribute(
      'dateTime',
      '2026-12-03T10:00:00Z',
    )
    expect(within(range).getByText(new Date('2026-12-03T10:14:59Z').toLocaleString())).toBeInTheDocument()
    expect(events).toHaveTextContent((600_000).toLocaleString())
    expect(size).toHaveTextContent('1.5 MB')
    expect(services).toHaveTextContent('orders, payments')
    expect(within(rows[2]).getAllByRole('cell')[3]).toHaveTextContent('—')

    const spanSegments = screen.getByRole('table', { name: 'Span segments' })
    expect(within(spanSegments).getByRole('columnheader', { name: 'Spans' })).toBeInTheDocument()
    const [spanRow] = within(spanSegments).getAllByRole('row').slice(1)
    expect(within(spanRow).getAllByRole('cell')[1]).toHaveTextContent((5_000).toLocaleString())
    expect(within(spanRow).getAllByRole('cell')[3]).toHaveTextContent('gateway')

    const metricSegments = screen.getByRole('table', { name: 'Metric segments' })
    expect(within(metricSegments).getByRole('columnheader', { name: 'Data points' })).toBeInTheDocument()
    const [metricRow] = within(metricSegments).getAllByRole('row').slice(1)
    expect(within(metricRow).getAllByRole('cell')[1]).toHaveTextContent((30_000).toLocaleString())

    const profileSegments = screen.getByRole('table', { name: 'Profile segments' })
    expect(within(profileSegments).getByRole('columnheader', { name: 'Samples' })).toBeInTheDocument()
    const [profileRow] = within(profileSegments).getAllByRole('row').slice(1)
    expect(within(profileRow).getAllByRole('cell')[1]).toHaveTextContent((8_000).toLocaleString())
    expect(screen.queryByText(/missing their frames file/)).not.toBeInTheDocument()
  })

  it('shows the files beside segments, token filters and frames files, apart from the segments', async () => {
    stubStorage({
      ...usage,
      sidecarBytes: 32 * 1024,
      profiles: { ...usage.profiles, totalBytes: 80 * 1024, sidecarBytes: 16 * 1024 },
    })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('On disk')).toHaveTextContent('Hot database, segment files and the files beside them')
    expect(stat('On disk')).not.toHaveTextContent('rollup files')
    expect(stat('Event segments')).toHaveTextContent(`${(1_000_000).toLocaleString()} events · 2.0 MB + 32 KB token filters`)
    expect(stat('Span segments')).toHaveTextContent(`${(5_000).toLocaleString()} spans · 512 KB`)
    expect(stat('Span segments')).not.toHaveTextContent('filters')
    expect(stat('Profile samples')).toHaveTextContent('Hot table and segments · 80 KB')
    expect(stat('Profile segments')).toHaveTextContent(`${(8_000).toLocaleString()} samples · 64 KB + 16 KB frames files`)
  })

  it('counts sealed rollup files in what is on disk', async () => {
    stubStorage({ ...usage, totalBytes: 4.5 * 1024 * 1024, rollupBytes: 1024 * 1024 })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('On disk')).toHaveTextContent('4.5 MB')
    expect(stat('On disk')).toHaveTextContent('Hot database, segment files and the files beside them · 1.0 MB rollup files')
  })

  // #312: profile segments cut into smaller row groups for deep stacks are counted, with their share of the segments' bytes;
  // nothing is said while there are none (the default fixture).
  it('counts profile segments cut into smaller row groups, with their share of the bytes', async () => {
    stubStorage({
      ...usage,
      profiles: { ...usage.profiles, segmentCount: 4, segmentBytes: 64 * 1024, cutSegmentCount: 1, cutSegmentBytes: 16 * 1024 },
    })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('Profile segments')).toHaveTextContent(
      `${(8_000).toLocaleString()} samples · 64 KB · 1 in smaller row groups for deep stacks: 16 KB (${(25).toLocaleString(undefined, { minimumFractionDigits: 1 })}%)`,
    )
  })

  // #312 council r1: the share is rounded down, so one just under the docs' 20% threshold never reads as 20%.
  it('rounds the share of cut profile segments down', async () => {
    stubStorage({
      ...usage,
      profiles: { ...usage.profiles, segmentBytes: 100_000, cutSegmentCount: 1, cutSegmentBytes: 19_996 },
    })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('Profile segments')).toHaveTextContent(`(${(19.9).toLocaleString()}%)`)
  })

  it('shows a share of cut profile segments under a tenth of a percent as such', async () => {
    stubStorage({
      ...usage,
      profiles: { ...usage.profiles, segmentBytes: 100_000_000, cutSegmentCount: 1, cutSegmentBytes: 50_000 },
    })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('Profile segments')).toHaveTextContent(`(<${(0.1).toLocaleString()}%)`)
  })

  it('shows zero metric data points and profile samples when there are none, like spans', async () => {
    const none = { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] }
    stubStorage({ ...usage, metrics: none, profiles: { ...none, missingFramesFiles: [], cutSegmentCount: 0, cutSegmentBytes: 0 } })

    renderApp('/settings/storage')

    await screen.findByRole('table', { name: 'Event segments' })
    expect(stat('Metric data points')).toHaveTextContent(/^Metric data points0/)
    expect(stat('Hot table')).toHaveTextContent(
      `${(250_000).toLocaleString()} events · ${(2_000).toLocaleString()} spans · 0 metric data points · 0 profile samples not yet sealed · 1.0 MB`,
    )
    expect(stat('Metric segments')).toHaveTextContent(/^Metric segments0/)
    expect(stat('Profile samples')).toHaveTextContent(/^Profile samples0/)
    expect(screen.getByText('No sealed profile segments yet.')).toBeInTheDocument()
    expect(screen.getByText('No sealed metric segments yet.')).toBeInTheDocument()
  })

  const missing = ['segments/profiles/2026/12/03/seg-a.frames', 'segments/profiles/2026/12/04/seg-b.frames']

  it('lists the frames files profile segments are missing', async () => {
    stubStorage({ ...usage, profiles: { ...usage.profiles, missingFramesFiles: missing } })
    renderApp('/settings/storage')

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(/^Profile segments missing their frames file: 2\. Their stacks show <unknown frame …>/)
    expect(alert).toHaveTextContent('Restore each file below')
    expect(alert).not.toHaveTextContent('Ask an admin')
    const files = within(alert).getByRole('list', { name: 'Missing frames files' })
    expect(within(files).getAllByRole('listitem').map((item) => item.textContent)).toEqual(missing)
  })

  it('asks a viewer to have an admin restore missing frames files', async () => {
    const storage = { ...usage, profiles: { ...usage.profiles, missingFramesFiles: missing.slice(0, 1) } }
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input) => {
        if (String(input) === '/api/auth/state') return signedInAs('Viewer')
        if (String(input) === '/api/admin/storage') return Response.json(storage)
        return new Response(null, { status: 404 })
      }),
    )
    renderApp('/settings/storage')

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Ask an admin to restore each file below')
    expect(within(alert).getByRole('listitem')).toHaveTextContent(missing[0])
  })

  it('shows the last retention run', async () => {
    stubStorage({
      ...usage,
      lastRetentionRun: {
        startedAt: '2026-12-03T11:00:00Z',
        finishedAt: '2026-12-03T11:00:01Z',
        eventsCutoff: '2026-11-03T11:00:00Z',
        segmentsDeleted: 3,
        rowsDeleted: 1_500,
        bytesDeleted: 3 * 1024 * 1024,
        auditEntriesDeleted: 0,
        error: null,
      },
    })

    renderApp('/settings/storage')

    const summary = await screen.findByText(/^Last run/)
    expect(summary).toHaveTextContent(new Date('2026-12-03T11:00:01Z').toLocaleString())
    expect(summary).toHaveTextContent(`deleted 3 segments (${(1_500).toLocaleString()} events, 3.0 MB).`)
    expect(screen.getByRole('link', { name: 'Retention settings' })).toHaveAttribute('href', '/settings/retention')
  })

  it('counts deleted spans, metric data points and profile samples apart from events, and says when a pass was skipped for a cutover', async () => {
    const run = {
      startedAt: '2026-12-03T11:00:00Z',
      finishedAt: '2026-12-03T11:00:01Z',
      eventsCutoff: '2026-11-03T11:00:00Z',
      segmentsDeleted: 2,
      rowsDeleted: 1_500,
      spansDeleted: 400,
      metricPointsDeleted: 100,
      profileSamplesDeleted: 50,
      bytesDeleted: 3 * 1024 * 1024,
      auditEntriesDeleted: 0,
      error: null,
    }
    const skipped = { ...run, segmentsDeleted: 0, rowsDeleted: 0, spansDeleted: 0, paused: true }
    stubStorage({ ...usage, lastRetentionRun: run }, { ...usage, lastRetentionRun: skipped })
    const user = userEvent.setup()

    renderApp('/settings/storage')

    expect(await screen.findByText(/^Last run/)).toHaveTextContent(
      `deleted 2 segments (950 events, 400 spans, 100 metric data points, 50 profile samples, 3.0 MB).`,
    )
    await user.click(screen.getByRole('button', { name: 'Refresh' }))
    expect(await screen.findByText(/skipped while a ClickHouse cutover was running/)).toBeInTheDocument()
  })

  it('counts what a pass stopped part-way by a migration removed, and says it stopped', async () => {
    const run = {
      startedAt: '2026-12-03T11:00:00Z',
      finishedAt: '2026-12-03T11:00:01Z',
      eventsCutoff: '2026-11-03T11:00:00Z',
      segmentsDeleted: 0,
      segmentsRewritten: 2,
      rowsDeleted: 40,
      bytesDeleted: 1024 * 1024,
      auditEntriesDeleted: 0,
      error: null,
      paused: true,
    }
    stubStorage({ ...usage, lastRetentionRun: run })

    renderApp('/settings/storage')

    const summary = await screen.findByText(/^Last run/)
    expect(summary).toHaveTextContent('rewrote 2 segments (40 events, 1.0 MB).')
    expect(summary).toHaveTextContent('Stopped part-way: a ClickHouse migration paused retention.')
    expect(summary).not.toHaveTextContent('skipped')
  })

  it('says when nothing is sealed yet and refreshes on demand', async () => {
    const user = userEvent.setup()
    const empty: StorageUsage = {
      ...usage,
      totalRows: 3,
      hotRows: 3,
      segmentCount: 0,
      segmentRows: 0,
      segmentBytes: 0,
      sidecarBytes: 0,
      segments: [],
      spans: { ...usage.spans, totalRows: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
      metrics: { ...usage.metrics, totalRows: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
      profiles: { ...usage.profiles, totalRows: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
    }
    const fetchMock = stubStorage(empty, usage)

    renderApp('/settings/storage')

    expect(await screen.findByText('No sealed event segments yet.')).toBeInTheDocument()
    expect(screen.getByText('No sealed span segments yet.')).toBeInTheDocument()
    expect(screen.getByText('No sealed profile segments yet.')).toBeInTheDocument()
    expect(screen.getByText('No sealed metric segments yet.')).toBeInTheDocument()
    expect(screen.getByText('Retention hasn’t run since the server started.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Refresh' }))
    expect(await screen.findAllByRole('row')).toHaveLength(9)
    expect(fetchMock.mock.calls.filter(([input]) => String(input) === '/api/admin/storage')).toHaveLength(2)
  })

  it('shows an error when the API fails', async () => {
    stubStorage(new Response(null, { status: 500 }))

    renderApp('/settings/storage')

    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load storage usage')
  })
})

describe('formatBytes', () => {
  it('uses 1024-based units with one decimal below 10', () => {
    expect(formatBytes(0)).toBe('0 B')
    expect(formatBytes(1023)).toBe('1023 B')
    expect(formatBytes(1536)).toBe('1.5 KB')
    expect(formatBytes(20 * 1024 * 1024)).toBe('20 MB')
    expect(formatBytes(5 * 1024 ** 4)).toBe('5.0 TB')
  })
})
