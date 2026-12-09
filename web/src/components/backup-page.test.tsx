import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { BackupStatus, RestoredBackup, SnapshotStatus } from '@/lib/api'

const passphrase = 'a long backup passphrase'

const off: BackupStatus = {
  schedule: { enabled: false, directory: '/data/backups', intervalSeconds: 86_400, retain: 7, maxAgeSeconds: 0 },
  lastRun: null,
  lastSuccessAt: null,
  nextRunAt: null,
  files: [],
  filesError: null,
}

const noSnapshots: SnapshotStatus = {
  supported: true,
  configured: true,
  destination: '/data/snapshots',
  schedule: { enabled: false, intervalSeconds: 86_400, retain: 7, maxAgeSeconds: 0 },
  running: false,
  currentId: null,
  lastRun: null,
  lastSuccessAt: null,
  nextRunAt: null,
  snapshots: [],
  unreadable: [],
  snapshotsError: null,
  recentRuns: [],
}

const restored: RestoredBackup = {
  createdAt: '2026-12-05T10:00:00Z',
  schema: 'MetadataBackups',
  serverVersion: '1.2.3',
  provider: 'Sqlite',
  rows: 1234,
  tables: [
    { table: 'AspNetUsers', rows: 2 },
    { table: 'Signals', rows: 1232 },
  ],
}

function stubBackup(
  status: BackupStatus,
  handlers: {
    restore?: () => Response
    create?: () => Response
    auth?: () => Response
    snapshots?: () => SnapshotStatus
    snapshot?: () => Response
  } = {},
) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return handlers.auth?.() ?? signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/admin/backup' && method === 'GET') return Response.json(status)
    if (url === '/api/admin/backup' && method === 'POST')
      return (
        handlers.create?.() ??
        new Response(new Uint8Array([1, 2, 3]), {
          headers: {
            'Content-Type': 'application/octet-stream',
            'Content-Disposition': 'attachment; filename=telltail-metadata-20261206-100000-000.ttbackup',
          },
        })
      )
    if (url === '/api/admin/backup/restore' && method === 'POST') return handlers.restore?.() ?? Response.json(restored)
    if (url === '/api/admin/snapshots' && method === 'GET') return Response.json(handlers.snapshots?.() ?? noSnapshots)
    if (url === '/api/admin/snapshots' && method === 'POST')
      return handlers.snapshot?.() ?? Response.json({ running: true, destination: '/data/snapshots', id: '20261206-100000-000-abcdef' }, { status: 202 })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const calls = (fetchMock: ReturnType<typeof stubBackup>, method: string, url: string) =>
  fetchMock.mock.calls.filter(([input, init]) => String(input) === url && (init?.method ?? 'GET') === method)

// jsdom has no object URLs or downloads: record what would be saved.
const saved: { name: string; blob: Blob }[] = []
beforeEach(() => {
  const blobs = new Map<string, Blob>()
  URL.createObjectURL = (blob: Blob) => {
    const url = `blob:test/${blobs.size}`
    blobs.set(url, blob)
    return url
  }
  URL.revokeObjectURL = () => {}
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    saved.push({ name: this.download, blob: blobs.get(this.href)! })
  })
})
afterEach(() => {
  saved.length = 0
  vi.restoreAllMocks()
})

describe('Settings > Backup', () => {
  it('downloads an encrypted backup once the passphrase is long enough and confirmed', async () => {
    const user = userEvent.setup()
    const fetchMock = stubBackup(off)

    renderApp('/settings/backup')

    expect(await screen.findByRole('link', { name: 'Backup' })).toHaveAttribute('aria-current', 'page')
    const download = screen.getByRole('form', { name: 'Download a backup' })
    const first = screen.getAllByLabelText('Passphrase')[0]
    const confirm = screen.getByLabelText('Confirm passphrase')
    expect(first).toHaveAttribute('type', 'password')

    await user.type(first, 'too short')
    await user.click(screen.getByRole('button', { name: 'Download backup' }))
    expect(first).toHaveAccessibleDescription(/at least 12 characters/)
    expect(first).toHaveAttribute('aria-invalid', 'true')

    await user.clear(first)
    await user.type(first, passphrase)
    await user.type(confirm, 'something else entirely')
    await user.click(screen.getByRole('button', { name: 'Download backup' }))
    expect(confirm).toHaveAccessibleDescription('The passphrases don’t match.')
    expect(calls(fetchMock, 'POST', '/api/admin/backup')).toHaveLength(0)

    await user.clear(confirm)
    await user.type(confirm, passphrase)
    await user.click(screen.getByRole('button', { name: 'Download backup' }))

    expect(await screen.findByText('Saved telltail-metadata-20261206-100000-000.ttbackup.')).toBeInTheDocument()
    const [post] = calls(fetchMock, 'POST', '/api/admin/backup')
    expect(JSON.parse(String(post[1]?.body))).toEqual({ passphrase })
    expect(post[1]?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
    expect(saved).toHaveLength(1)
    expect(saved[0].name).toBe('telltail-metadata-20261206-100000-000.ttbackup')
    expect(new Uint8Array(await saved[0].blob.arrayBuffer())).toEqual(new Uint8Array([1, 2, 3]))
    expect(first).toHaveValue('')
    expect(download).toBeInTheDocument()
  })

  it('restores a backup after confirming, as multipart form data, and re-reads everything', async () => {
    const user = userEvent.setup()
    const fetchMock = stubBackup(off)
    const confirm = vi.spyOn(window, 'confirm').mockReturnValueOnce(false).mockReturnValueOnce(true)

    renderApp('/settings/backup')

    const form = await screen.findByRole('form', { name: 'Restore a backup' })
    await user.click(screen.getByRole('button', { name: 'Restore' }))
    expect(screen.getByLabelText('Backup file')).toHaveAccessibleDescription('Choose a backup file.')

    const archive = new File([new Uint8Array([9, 9])], 'metadata.ttbackup')
    await user.upload(screen.getByLabelText('Backup file'), archive)
    await user.type(screen.getAllByLabelText('Passphrase')[1], passphrase)

    // Declined: nothing is sent.
    await user.click(screen.getByRole('button', { name: 'Restore' }))
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Changes since the backup are lost'))
    expect(calls(fetchMock, 'POST', '/api/admin/backup/restore')).toHaveLength(0)

    const authReads = calls(fetchMock, 'GET', '/api/auth/state').length
    await user.click(screen.getByRole('button', { name: 'Restore' }))

    expect(await screen.findByText(/Restored 1,234 rows in 2 tables from a backup taken/)).toHaveTextContent(
      'by version 1.2.3 (Sqlite).',
    )
    const [post] = calls(fetchMock, 'POST', '/api/admin/backup/restore')
    expect(post[1]?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
    expect(post[1]?.headers).not.toHaveProperty('Content-Type')
    const body = post[1]?.body as FormData
    expect(body.get('passphrase')).toBe(passphrase)
    expect((body.get('archive') as File).name).toBe('metadata.ttbackup')
    await waitFor(() => expect(calls(fetchMock, 'GET', '/api/auth/state').length).toBeGreaterThan(authReads))
    expect(form).toBeInTheDocument()
  })

  it('shows why a restore was refused', async () => {
    const user = userEvent.setup()
    stubBackup(off, {
      restore: () =>
        Response.json(
          { title: 'The passphrase is wrong, or the backup was changed.', status: 400, code: 'wrong_passphrase' },
          { status: 400 },
        ),
    })
    vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/settings/backup')

    await user.upload(await screen.findByLabelText('Backup file'), new File(['x'], 'metadata.ttbackup'))
    await user.type(screen.getAllByLabelText('Passphrase')[1], 'not the right one')
    await user.click(screen.getByRole('button', { name: 'Restore' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('The passphrase is wrong, or the backup was changed.')
  })

  it('refuses a file larger than a restore takes without uploading it', async () => {
    const user = userEvent.setup()
    const fetchMock = stubBackup(off)
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/settings/backup')

    const huge = new File(['x'], 'metadata.ttbackup')
    Object.defineProperty(huge, 'size', { value: 256 * 1024 * 1024 + 1 })
    await user.upload(await screen.findByLabelText('Backup file'), huge)
    await user.type(screen.getAllByLabelText('Passphrase')[1], passphrase)
    await user.click(screen.getByRole('button', { name: 'Restore' }))

    expect(screen.getByLabelText('Backup file')).toHaveAccessibleDescription('A backup can be at most 256 MB.')
    expect(confirm).not.toHaveBeenCalled()
    expect(calls(fetchMock, 'POST', '/api/admin/backup/restore')).toHaveLength(0)
  })

  it('shows the schedule, a failed run and the files in the folder', async () => {
    stubBackup({
      schedule: { enabled: true, directory: '/data/backups', intervalSeconds: 21_600, retain: 5, maxAgeSeconds: 30 * 86_400 },
      lastRun: { at: '2026-12-06T06:00:00Z', succeeded: false, file: null, rows: 0, error: 'Disk full.' },
      lastSuccessAt: '2026-12-06T00:00:00Z',
      nextRunAt: '2026-12-06T12:00:00Z',
      files: [{ name: 'telltail-metadata-20261206-000000-000.ttbackup', size: 2048, createdAt: '2026-12-06T00:00:00Z' }],
      filesError: null,
    })

    renderApp('/settings/backup')

    expect(await screen.findByText(/Every 6 h to/)).toHaveTextContent('keeping the newest 5, none older than 30 days.')
    expect(screen.getByRole('alert')).toHaveTextContent(/failed: Disk full\. The last one that worked was at/)
    const table = screen.getByRole('table', { name: 'Scheduled backup files' })
    expect(table).toHaveTextContent('telltail-metadata-20261206-000000-000.ttbackup')
    expect(table).toHaveTextContent('2.0 KB')
  })

  it('says when scheduled backups are off', async () => {
    stubBackup(off)
    renderApp('/settings/backup')
    expect(await screen.findByText(/^Off\./)).toHaveTextContent('Backup:Enabled')
  })

  it('lists event data snapshots and the last run, and takes one now', async () => {
    const user = userEvent.setup()
    let status: SnapshotStatus = {
      ...noSnapshots,
      schedule: { enabled: true, intervalSeconds: 86_400, retain: 7, maxAgeSeconds: 0 },
      lastRun: {
        at: '2026-12-06T00:00:00Z',
        succeeded: true,
        scheduled: true,
        id: '20261206-000000-000-abcdef',
        files: 30,
        copiedFiles: 4,
        copiedBytes: 4096,
        snapshotsDeleted: 1,
        error: null,
        warning: null,
      },
      nextRunAt: '2026-12-07T00:00:00Z',
      snapshots: [
        {
          id: '20261206-000000-000-abcdef',
          createdAt: '2026-12-06T00:00:00Z',
          serverVersion: '1.2.3',
          scheduled: true,
          own: true,
          segments: 12,
          hotRows: 3456,
          files: 30,
          bytes: 3 * 1024 * 1024,
          copiedFiles: 4,
          copiedBytes: 4096,
          missingFiles: [],
        },
      ],
    }
    const fetchMock = stubBackup(off, {
      snapshots: () => status,
      snapshot: () => {
        status = { ...status, running: true, currentId: '20261206-100000-000-abcdef' }
        return Response.json({ running: true, destination: '/data/snapshots', id: '20261206-100000-000-abcdef' }, { status: 202 })
      },
    })

    renderApp('/settings/backup')

    const section = await screen.findByRole('region', { name: 'Event data snapshots' })
    expect(await screen.findByText(/Every 1 day, keeping the newest 7 \(and as many taken on request\)\./)).toBeInTheDocument()
    expect(section).toHaveTextContent('/data/snapshots')
    expect(screen.getByRole('status')).toHaveTextContent('30 files, 4 copied (4.0 KB), 1 old ones deleted.')
    const table = screen.getByRole('table', { name: 'Event data snapshots' })
    expect(table).toHaveTextContent('20261206-000000-000-abcdef')
    expect(table).toHaveTextContent('3,456')
    expect(table).toHaveTextContent('3.0 MB')
    expect(table).toHaveTextContent('Scheduled')
    expect(table).not.toHaveTextContent('taken over')

    await user.click(screen.getByRole('button', { name: 'Take a snapshot now' }))

    expect(await screen.findByRole('button', { name: 'Taking a snapshot…' })).toBeDisabled()
    const [post] = calls(fetchMock, 'POST', '/api/admin/snapshots')
    expect(post[1]?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
  })

  it('shows why a snapshot failed or was refused', async () => {
    const user = userEvent.setup()
    stubBackup(off, {
      snapshots: () => ({
        ...noSnapshots,
        lastRun: {
          at: '2026-12-06T00:00:00Z',
          succeeded: false,
          scheduled: true,
          id: null,
          files: 0,
          copiedFiles: 0,
          copiedBytes: 0,
          snapshotsDeleted: 0,
          error: 'Disk full.',
          warning: null,
        },
      }),
      snapshot: () =>
        Response.json(
          { title: 'A snapshot is already being taken. Try again once it has finished.', status: 409, code: 'busy' },
          { status: 409 },
        ),
    })

    renderApp('/settings/backup')

    expect(await screen.findByText(/The last snapshot, at .*, failed: Disk full\./)).toBeInTheDocument()
    expect(screen.getByText(/Not scheduled/)).toHaveTextContent('Snapshots:Enabled')
    await user.click(screen.getByRole('button', { name: 'Take a snapshot now' }))
    expect(await screen.findByText('A snapshot is already being taken. Try again once it has finished.')).toHaveAttribute(
      'role',
      'alert',
    )
  })

  it('says how to set a destination before any snapshot is taken', async () => {
    stubBackup(off, { snapshots: () => ({ ...noSnapshots, configured: false, destination: null }) })
    renderApp('/settings/backup')
    expect(await screen.findByText(/No destination is set/)).toHaveTextContent('Snapshots:Destination')
    expect(screen.queryByRole('button', { name: 'Take a snapshot now' })).not.toBeInTheDocument()
  })

  it('points ClickHouse servers to ClickHouse’s own backups', async () => {
    stubBackup(off, { snapshots: () => ({ ...noSnapshots, supported: false, destination: null }) })
    renderApp('/settings/backup')
    expect(await screen.findByText(/use ClickHouse’s own backups/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Take a snapshot now' })).not.toBeInTheDocument()
  })

  it('is only for admins', async () => {
    stubBackup(off, { auth: () => signedInAs('Editor') })
    renderApp('/settings/backup')
    await screen.findByRole('navigation', { name: 'Settings' })
    expect(screen.queryByRole('link', { name: 'Backup' })).not.toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Download a backup' })).not.toBeInTheDocument()
  })
})
