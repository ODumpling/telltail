import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { DayCount, MigrationStatus, StorageMigration, StorageUsage } from '@/lib/api'

const usage: StorageUsage = {
  totalRows: 0,
  totalBytes: 0,
  hotRows: 0,
  hotBytes: 0,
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

const idle: MigrationStatus = {
  phase: 'none',
  target: null,
  startedAt: null,
  cutOverAt: null,
  progress: null,
  recentSegments: [],
  error: null,
  verification: null,
  restartRequired: false,
  lostFrameNames: false,
  cutOverStopped: false,
  cutOverPlaceholders: false,
}

const target = { host: 'ch.internal', port: 8123, secure: false, database: 'telltail', username: 'default' }

// A day of the cutover's check, matching unless told otherwise.
const day = (d: Partial<DayCount> & { day: string }): DayCount => ({
  signal: 'events',
  embedded: 10,
  clickHouse: 10,
  duplicates: 0,
  missing: 0,
  inserted: 0,
  changed: 0,
  deleted: 0,
  failed: false,
  moreInClickHouse: false,
  ...d,
})

function migration(status: Partial<MigrationStatus>, extra: Partial<StorageMigration> = {}): StorageMigration {
  return { available: true, unavailable: null, providerOverride: null, status: { ...idle, ...status }, ...extra }
}

type Call = { method: string; url: string; body: unknown }

/** Serves the storage page; `/api/admin/storage/migration` GETs return `statuses` in turn (the last repeats). */
function stub(statuses: StorageMigration[], posts: Record<string, () => Response> = {}, role?: 'Viewer') {
  const calls: Call[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input)
      const method = init?.method ?? 'GET'
      calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : undefined })
      if (url === '/api/auth/state') return role ? signedInAs(role) : signedIn()
      if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
      if (url === '/api/admin/storage') return Response.json(usage)
      if (method === 'POST') return posts[url]?.() ?? new Response(null, { status: 204 })
      if (url === '/api/admin/storage/migration') return Response.json(statuses.length > 1 ? statuses.shift()! : statuses[0])
      return new Response(null, { status: 404 })
    }),
  )
  return calls
}

const posted = (calls: Call[], url: string) => calls.filter((c) => c.method === 'POST' && c.url === url)

describe('Settings > Storage > Move to ClickHouse', () => {
  it('tests the connection before starting, shows why a test failed, then starts with the details', async () => {
    let attempt = 0
    const calls = stub([migration({}), migration({ phase: 'copying', target })], {
      '/api/admin/storage/migration/test': () =>
        Response.json(
          attempt++ === 0
            ? { ok: false, message: 'No answer from wrong:8123 within 5 seconds.' }
            : { ok: true, message: 'Connected to ClickHouse 25.8. Database telltail will be created.' },
        ),
    })
    const user = userEvent.setup()

    renderApp('/settings/storage')

    const form = await screen.findByRole('form', { name: 'ClickHouse connection' })
    const start = within(form).getByRole('button', { name: 'Start migration' })
    expect(start).toBeDisabled()

    await user.type(within(form).getByLabelText('Host'), 'wrong')
    await user.type(within(form).getByLabelText('Password'), 's3cret')
    await user.click(within(form).getByRole('button', { name: 'Test connection' }))
    expect(await within(form).findByText('No answer from wrong:8123 within 5 seconds.')).toBeInTheDocument()
    expect(start).toBeDisabled()

    await user.clear(within(form).getByLabelText('Host'))
    await user.type(within(form).getByLabelText('Host'), 'ch.internal')
    await user.click(within(form).getByRole('button', { name: 'Test connection' }))
    expect(await within(form).findByText(/Connected to ClickHouse 25.8/)).toBeInTheDocument()
    expect(start).toBeEnabled()

    // Changing a field needs a new test.
    await user.type(within(form).getByLabelText('Database'), '2')
    expect(start).toBeDisabled()
    await user.click(within(form).getByRole('button', { name: 'Test connection' }))
    await within(form).findByText(/Connected to ClickHouse/)
    await user.click(start)

    expect(await screen.findByText('Copying segments')).toBeInTheDocument()
    expect(posted(calls, '/api/admin/storage/migration')[0].body).toEqual({
      host: 'ch.internal',
      port: 8123,
      secure: false,
      database: 'telltail2',
      username: 'default',
      password: 's3cret',
    })
  })

  it('shows field errors from the server', async () => {
    stub([migration({})], {
      '/api/admin/storage/migration/test': () =>
        Response.json({ title: 'Check the connection details', errors: { host: ['Enter a host name.'] } }, { status: 400 }),
    })
    const user = userEvent.setup()

    renderApp('/settings/storage')

    const form = await screen.findByRole('form', { name: 'ClickHouse connection' })
    await user.click(within(form).getByRole('button', { name: 'Test connection' }))
    expect(await within(form).findByText('Enter a host name.')).toBeInTheDocument()
    expect(within(form).getByLabelText('Host')).toHaveAttribute('aria-invalid', 'true')
  })

  it('offers resuming with placeholders only when the copy stopped at lost profile frame names', async () => {
    const error = 'The profile segment segments/profiles/x.parquet has 1 frame ids with no name …'
    const calls = stub([migration({ phase: 'failed', target, error, lostFrameNames: true })])
    const user = userEvent.setup()

    renderApp('/settings/storage')

    expect(await screen.findByText(error)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Resume' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Resume with placeholders' }))
    expect(posted(calls, '/api/admin/storage/migration/resume?unknownFrames=placeholder')).toHaveLength(1)
    expect(posted(calls, '/api/admin/storage/migration/resume')).toHaveLength(0)
  })

  it('offers no placeholders for other copy failures', async () => {
    stub([migration({ phase: 'failed', target, error: 'ClickHouse didn’t answer in time.' })])

    renderApp('/settings/storage')

    expect(await screen.findByRole('button', { name: 'Resume' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Resume with placeholders' })).not.toBeInTheDocument()
    expect(screen.getByText('Copying failed')).toBeInTheDocument()
  })

  it('says the cutover stopped, not the copy, when a cutover stopped at lost frame names', async () => {
    const error = 'The profile segment segments/profiles/x.parquet has 1 frame ids with no name (one: 0123456789abcdef) …'
    const calls = stub([migration({ phase: 'failed', target, error, lostFrameNames: true, cutOverStopped: true })])
    const user = userEvent.setup()

    renderApp('/settings/storage')

    expect(await screen.findByText('Cutover stopped')).toBeInTheDocument()
    expect(screen.queryByText('Copying failed')).not.toBeInTheDocument()
    expect(screen.getByText(error)).toBeInTheDocument()
    expect(screen.getByText(/and the cutovers that follow \(until one switches, or a copy stops at lost names\)/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Resume with placeholders' }))
    expect(posted(calls, '/api/admin/storage/migration/resume?unknownFrames=placeholder')).toHaveLength(1)
  })

  it('says the cutover uses placeholders while that choice holds', async () => {
    stub([migration({ phase: 'ready', target, cutOverPlaceholders: true })])
    const { unmount } = renderApp('/settings/storage')
    expect(await screen.findByText(/the cutover copies frames whose names are lost since the copy as <unknown frame …>/)).toBeInTheDocument()
    unmount()

    stub([migration({ phase: 'ready', target })])
    renderApp('/settings/storage')
    await screen.findByRole('button', { name: 'Cut over to ClickHouse' })
    expect(screen.queryByText(/the cutover copies frames whose names are lost/)).not.toBeInTheDocument()
  })

  it('shows a retryable refusal as something to wait out, and other refusals and failures as errors', async () => {
    const refusal =
      'The cutover stopped; nothing was switched. ClickHouse is still running a mutation of the events table (mutation_7.txt); … then cut over again.'
    const responses = [
      () => Response.json({ title: refusal, retryable: true }, { status: 409 }),
      () => Response.json({ title: 'Verification failed on 1 day(s); nothing was switched. Rows stored twice …' }, { status: 409 }),
      () => Response.json({ title: 'The cutover failed and nothing was switched: ClickHouse didn’t answer in time.' }, { status: 500 }),
    ]
    const calls = stub([migration({ phase: 'ready', target })], {
      '/api/admin/storage/migration/cutover': () => responses.shift()!(),
    })
    const user = userEvent.setup()

    renderApp('/settings/storage')

    const cutOver = await screen.findByRole('button', { name: 'Cut over to ClickHouse' })
    await user.click(screen.getByLabelText(/I understand ingest pauses/))
    await user.click(cutOver)
    const refused = await screen.findByText(refusal)
    expect(refused).toHaveAttribute('role', 'alert')
    expect(refused).toHaveClass('text-amber-700')

    // Nothing switched: the admin confirms and cuts over again. A refusal that no retry fixes is an error.
    await user.click(screen.getByLabelText(/I understand ingest pauses/))
    await user.click(cutOver)
    expect(await screen.findByText(/Rows stored twice/)).toHaveClass('text-destructive')

    await user.click(screen.getByLabelText(/I understand ingest pauses/))
    await user.click(cutOver)
    const failed = await screen.findByText(/The cutover failed and nothing was switched/)
    expect(failed).toHaveClass('text-destructive')
    expect(posted(calls, '/api/admin/storage/migration/cutover')).toHaveLength(3)
  })

  it('shows live progress with rate and time left, and pauses (after the segment in progress) and resumes', async () => {
    const progress = { segmentsDone: 3, segmentsTotal: 8, rowsDone: 30_000, rowsTotal: 80_000, rowsPerSecond: 2_500, etaSeconds: 20, current: 'segments/events/x.parquet' }
    const calls = stub([
      migration({ phase: 'copying', target, progress }),
      migration({ phase: 'pausing', target, progress }),
      migration({ phase: 'paused', target, progress: { ...progress, rowsPerSecond: null, etaSeconds: null } }),
    ])
    const user = userEvent.setup()

    renderApp('/settings/storage')

    expect(await screen.findByText('Copying segments')).toBeInTheDocument()
    expect(screen.getByText('3 of 8')).toBeInTheDocument()
    expect(screen.getByText(`${(30_000).toLocaleString()} of ${(80_000).toLocaleString()}`)).toBeInTheDocument()
    expect(screen.getByText(`${(2_500).toLocaleString()} rows/s`)).toBeInTheDocument()
    expect(screen.getByText('20 s')).toBeInTheDocument()
    expect(screen.getByRole('progressbar', { name: 'Rows copied' })).toHaveAttribute('aria-valuenow', '37')
    expect(screen.getByText('To http://ch.internal:8123, database telltail')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Cut over to ClickHouse' })).toBeDisabled()

    await user.click(screen.getByRole('button', { name: 'Pause' }))
    expect(posted(calls, '/api/admin/storage/migration/pause')).toHaveLength(1)
    expect(await screen.findByText('Pausing after the segment being copied…')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Pause|Resume/ })).not.toBeInTheDocument()
    expect(await screen.findByText('Paused', undefined, { timeout: 3000 })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Resume' }))
    expect(posted(calls, '/api/admin/storage/migration/resume')).toHaveLength(1)
  })

  it('cuts over only after the admin confirms, then asks for a restart', async () => {
    const verification = {
      passed: true,
      at: '2026-12-03T10:00:00Z',
      days: [
        day({ day: '2026-12-01', embedded: 0, clickHouse: 3, deleted: 3, moreInClickHouse: true }),
        day({ day: '2026-12-02', inserted: 2, samples: ['0192f: 2 in the segments, 0 in ClickHouse'] }),
      ],
      message: null,
      recovery: null,
    }
    const calls = stub([
      migration({ phase: 'ready', target }),
      migration({ phase: 'cutOver', target, cutOverAt: '2026-12-03T10:00:00Z', verification, restartRequired: true }),
    ])
    const user = userEvent.setup()

    renderApp('/settings/storage')

    const cutOver = await screen.findByRole('button', { name: 'Cut over to ClickHouse' })
    expect(cutOver).toBeDisabled()
    await user.click(screen.getByLabelText(/I understand ingest pauses/))
    await user.click(cutOver)

    expect(posted(calls, '/api/admin/storage/migration/cutover')).toHaveLength(1)
    const done = await screen.findByText(/Restart the server to finish/)
    expect(done.closest('[role="alert"]')).toHaveTextContent(
      'Until the server restarts, searches, traces, dashboards and alerts still read the embedded store',
    )
    expect(
      screen.getByText(
        'Every row of the embedded store is in ClickHouse, as often as here; 1 day also holds rows deleted here since their copy.',
      ),
    ).toBeInTheDocument()
    expect(screen.queryByText('Every segment and every day matches.')).not.toBeInTheDocument()
    expect(screen.getByText('2 copied by the check')).toBeInTheDocument()
    expect(screen.getByText('3 more in ClickHouse (deleted here since)')).toBeInTheDocument()
    expect(screen.getByText('e.g. 0192f: 2 in the segments, 0 in ClickHouse')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Cut over to ClickHouse' })).not.toBeInTheDocument()
  })

  it('lists the days that differ first when verification fails, and shows the refusal', async () => {
    const verification = {
      passed: false,
      at: '2026-12-03T10:00:00Z',
      days: [
        day({ day: '2026-12-01', embedded: 5, clickHouse: 5 }),
        day({ day: '2026-12-02', embedded: 10, clickHouse: 7, failed: true }),
        day({
          signal: 'spans',
          day: '2026-12-03',
          embedded: 4,
          clickHouse: 6,
          duplicates: 2,
          changed: 1,
          inserted: 1,
          failed: true,
          samples: ['span 7: 2 in the segments, 1 in ClickHouse', 'span 9: 1 in the segments, 3 in ClickHouse'],
        }),
        // Fewer rows in ClickHouse beside a note (a row lost after the check): still "missing", as the command line says.
        day({ signal: 'metric_points', day: '2026-12-04', embedded: 10, clickHouse: 9, inserted: 1, failed: true }),
      ],
      message:
        'Verification failed on 2 day(s); nothing was switched. The check had copied 1 row(s) ClickHouse lacked first (on 1 day(s)); they stay.',
      recovery: "Rows stored twice or differently in ClickHouse aren't fixed by a retry: keep using the embedded store, or start over.",
    }
    stub([migration({ phase: 'ready', target, verification })], {
      '/api/admin/storage/migration/cutover': () =>
        Response.json({ title: 'Verification failed on 1 day(s); nothing was switched. Ingest has resumed.' }, { status: 409 }),
    })
    const user = userEvent.setup()

    renderApp('/settings/storage')

    expect(await screen.findByText(/3 days differ/)).toBeInTheDocument()
    const rows = screen.getAllByRole('row').filter((row) => within(row).queryByText(/^2026-12-0/))
    expect(within(rows[0]).getByText('3 missing')).toBeInTheDocument()
    expect(within(rows[1]).getByText('1 stored differently; 2 stored twice; 1 copied by the check')).toBeInTheDocument()
    expect(within(rows[1]).getByText('e.g. span 9: 1 in the segments, 3 in ClickHouse')).toBeInTheDocument()
    // The server's recovery text, after its message.
    expect(screen.getByText(/3 days differ/)).toHaveTextContent(
      "they stay. 3 days differ: listed first below. Rows stored twice or differently in ClickHouse aren't fixed by a retry",
    )
    expect(within(rows[2]).getByText('1 missing; 1 copied by the check')).toBeInTheDocument()
    expect(within(rows[3]).getByText('Match')).toBeInTheDocument()

    await user.click(screen.getByLabelText(/I understand ingest pauses/))
    await user.click(screen.getByRole('button', { name: 'Cut over to ClickHouse' }))
    expect(await screen.findByText(/Ingest has resumed/)).toBeInTheDocument()
  })

  it('warns when Storage:Provider overrides the cutover', async () => {
    stub([migration({}, { providerOverride: 'Embedded' })])

    renderApp('/settings/storage')

    expect(await screen.findByText(/It wins over the cutover/)).toBeInTheDocument()
  })

  it('is replaced by a note in scaled mode or on ClickHouse, and hidden from non-admins', async () => {
    stub([migration({}, { available: false, unavailable: 'scaled' })])
    const { unmount } = renderApp('/settings/storage')
    expect(await screen.findByText(/Not available in scaled mode/)).toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'ClickHouse connection' })).not.toBeInTheDocument()
    unmount()

    stub([migration({}, { available: false, unavailable: 'clickHouse' })])
    const second = renderApp('/settings/storage')
    expect(await screen.findByText(/already stored in ClickHouse/)).toBeInTheDocument()
    second.unmount()

    const calls = stub([migration({})], {}, 'Viewer')
    renderApp('/settings/storage')
    await screen.findByText('Total events')
    expect(screen.queryByText('Move to ClickHouse')).not.toBeInTheDocument()
    expect(calls.some((c) => c.url === '/api/admin/storage/migration')).toBe(false)
  })
})
