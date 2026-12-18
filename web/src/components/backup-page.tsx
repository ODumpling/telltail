import { useId, useRef, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Download, Upload } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { EventSnapshots } from '@/components/snapshot-section'
import {
  backupStatusQuery,
  createBackup,
  errorsFrom,
  restoreBackup,
  type BackupStatus,
  type RestoredBackup,
} from '@/lib/api'
import { saveFile } from '@/lib/export'
import { formatBytes, formatCount, formatDateTime, formatEvery } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** The server refuses shorter ones (`MetadataBackups.MinPassphraseLength`). */
const minPassphraseLength = 12

/** The largest backup file a restore takes (`MetadataBackup.MaxArchiveBytes`): checked before uploading it. */
const maxArchiveBytes = 256 * 1024 * 1024

export function BackupPage() {
  return (
    <section aria-labelledby="backup-heading" className="flex flex-col gap-6">
      <div>
        <h2 id="backup-heading" className="text-lg font-semibold tracking-tight">
          Backup
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          An encrypted copy of the server’s metadata: users and their roles, API keys, access tokens, signals, dashboards,
          alerts, HTTP checks and settings. The audit log isn’t included, nor are events and spans: those have their own snapshots, below.
          The passphrase is needed to restore it and can’t be recovered.
        </p>
      </div>
      <CreateBackup />
      <RestoreBackup />
      <ScheduledBackups />
      <EventSnapshots />
    </section>
  )
}

function CreateBackup() {
  const mounted = useMounted()
  const id = useId()
  const [passphrase, setPassphrase] = useState('')
  const [confirm, setConfirm] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const create = useMutation({
    mutationFn: createBackup,
    onSuccess: ({ blob, fileName }) => {
      saveFile(blob, fileName)
      setPassphrase('')
      setConfirm('')
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t create the backup. Try again.'))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (passphrase.length < minPassphraseLength)
      next.passphrase = `Use a passphrase of at least ${minPassphraseLength} characters.`
    else if (passphrase !== confirm) next.confirm = 'The passphrases don’t match.'
    setErrors(next)
    if (Object.keys(next).length === 0) create.mutate(passphrase)
  }

  const change = (set: (value: string) => void) => (value: string) => {
    set(value)
    setErrors({})
    create.reset()
  }

  return (
    <form
      aria-labelledby={`${id}-heading`}
      onSubmit={submit}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
    >
      <h3 id={`${id}-heading`} className="text-base font-semibold tracking-tight">
        Download a backup
      </h3>
      <PassphraseField
        id={`${id}-passphrase`}
        label="Passphrase"
        value={passphrase}
        onChange={change(setPassphrase)}
        error={errors.passphrase}
        hint={`At least ${minPassphraseLength} characters. Keep it apart from the backup file.`}
        autoComplete="new-password"
      />
      <PassphraseField
        id={`${id}-confirm`}
        label="Confirm passphrase"
        value={confirm}
        onChange={change(setConfirm)}
        error={errors.confirm}
        autoComplete="new-password"
      />
      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      <div className="flex items-center gap-3">
        <Button type="submit" disabled={create.isPending}>
          <Download aria-hidden />
          {create.isPending ? 'Creating…' : 'Download backup'}
        </Button>
        {create.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved {create.data.fileName}.
          </p>
        )}
      </div>
    </form>
  )
}

function RestoreBackup() {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const fileInput = useRef<HTMLInputElement>(null)
  const [file, setFile] = useState<File | null>(null)
  const [passphrase, setPassphrase] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const restore = useMutation({
    mutationFn: ({ archive, passphrase }: { archive: File; passphrase: string }) => restoreBackup(archive, passphrase),
    onSuccess: () => {
      setFile(null)
      setPassphrase('')
      if (fileInput.current) fileInput.current.value = ''
      // Everything may have changed, the signed-in user included: re-read it all (a 401 sends us to sign in).
      void queryClient.invalidateQueries()
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t restore the backup. Try again.'))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (!file) next.archive = 'Choose a backup file.'
    else if (file.size > maxArchiveBytes) next.archive = `A backup can be at most ${formatBytes(maxArchiveBytes)}.`
    if (passphrase === '') next.passphrase = 'Enter the backup’s passphrase.'
    setErrors(next)
    if (!file || Object.keys(next).length > 0) return
    if (
      window.confirm(
        'Replace all users, API keys, signals, dashboards, alerts and settings with the backup’s? Changes since the backup are lost, and you may need to sign in again.',
      )
    )
      restore.mutate({ archive: file, passphrase })
  }

  return (
    <form
      aria-labelledby={`${id}-heading`}
      onSubmit={submit}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
    >
      <div>
        <h3 id={`${id}-heading`} className="text-base font-semibold tracking-tight">
          Restore a backup
        </h3>
        <p className="mt-1 text-sm text-muted-foreground">
          Replaces all metadata on this server with the backup’s, in one step: nothing changes if it is refused. People
          stay signed in only if their user is in the backup, unchanged.
        </p>
      </div>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-archive`}>Backup file</Label>
        <Input
          ref={fileInput}
          id={`${id}-archive`}
          type="file"
          accept=".ttbackup"
          onChange={(e) => {
            setFile(e.target.files?.[0] ?? null)
            setErrors({})
            restore.reset()
          }}
          aria-invalid={!!errors.archive}
          aria-describedby={errors.archive ? `${id}-archive-error` : undefined}
        />
        {errors.archive && (
          <p id={`${id}-archive-error`} className="text-sm text-destructive">
            {errors.archive}
          </p>
        )}
      </div>
      <PassphraseField
        id={`${id}-passphrase`}
        label="Passphrase"
        value={passphrase}
        onChange={(value) => {
          setPassphrase(value)
          setErrors({})
          restore.reset()
        }}
        error={errors.passphrase}
        autoComplete="off"
      />
      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      <div>
        <Button type="submit" variant="destructive" disabled={restore.isPending}>
          <Upload aria-hidden />
          {restore.isPending ? 'Restoring…' : 'Restore'}
        </Button>
      </div>
      {restore.isSuccess && <Restored restored={restore.data} />}
    </form>
  )
}

function Restored({ restored }: { restored: RestoredBackup }) {
  return (
    <p role="status" className="text-sm text-muted-foreground">
      Restored {formatCount(restored.rows)} rows in {restored.tables.length} tables from a backup taken{' '}
      {formatDateTime(restored.createdAt)}
      {restored.serverVersion ? ` by version ${restored.serverVersion}` : ''} ({restored.provider}).
    </p>
  )
}

function PassphraseField({
  id,
  label,
  value,
  onChange,
  error,
  hint,
  autoComplete,
}: {
  id: string
  label: string
  value: string
  onChange: (value: string) => void
  error?: string
  hint?: string
  autoComplete: string
}) {
  const describedBy = [hint && `${id}-hint`, error && `${id}-error`].filter(Boolean).join(' ')
  return (
    <div className="flex flex-col gap-2">
      <Label htmlFor={id}>{label}</Label>
      <Input
        id={id}
        type="password"
        value={value}
        onChange={(e) => onChange(e.target.value)}
        autoComplete={autoComplete}
        aria-invalid={!!error}
        aria-describedby={describedBy || undefined}
      />
      {hint && (
        <p id={`${id}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {error && (
        <p id={`${id}-error`} className="text-sm text-destructive">
          {error}
        </p>
      )}
    </div>
  )
}

function ScheduledBackups() {
  const { data, isPending, isError } = useQuery(backupStatusQuery)
  return (
    <div className="flex max-w-3xl flex-col gap-2">
      <h3 className="text-base font-semibold tracking-tight">Scheduled backups</h3>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading scheduled backups…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load scheduled backups. Check that the server is running, then reload.
        </p>
      ) : (
        <Schedule status={data} />
      )}
    </div>
  )
}

function Schedule({ status }: { status: BackupStatus }) {
  const { schedule, lastRun } = status
  if (!schedule.enabled)
    return (
      <p className="text-sm text-muted-foreground">
        Off. Set <code className="font-mono">Backup:Enabled</code> and a passphrase in the server’s configuration to write
        backups to a folder on a schedule.
      </p>
    )

  const keep = `the newest ${schedule.retain}${schedule.maxAgeSeconds > 0 ? `, none older than ${formatEvery(schedule.maxAgeSeconds)}` : ''}`
  return (
    <div className="flex flex-col gap-3">
      <p className="text-sm text-muted-foreground">
        Every {formatEvery(schedule.intervalSeconds)}
        {schedule.directory && (
          <>
            {' '}
            to <code className="font-mono break-all">{schedule.directory}</code>
          </>
        )}
        , keeping {keep}.{status.nextRunAt ? ` Next: ${formatDateTime(status.nextRunAt)}.` : ''}
      </p>
      {lastRun && !lastRun.succeeded ? (
        <p role="alert" className="text-sm text-destructive">
          The last backup, at {formatDateTime(lastRun.at)}, failed: {lastRun.error}
          {status.lastSuccessAt ? ` The last one that worked was at ${formatDateTime(status.lastSuccessAt)}.` : ''}
        </p>
      ) : lastRun ? (
        <p className="text-sm text-muted-foreground">
          Last backup: {formatDateTime(lastRun.at)}, {formatCount(lastRun.rows)} rows.
        </p>
      ) : null}
      {status.filesError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t read the folder: {status.filesError}
        </p>
      ) : status.files.length === 0 ? (
        <p className="text-sm text-muted-foreground">No backups in the folder yet.</p>
      ) : (
        <Table aria-label="Scheduled backup files">
          <TableHeader>
            <TableRow>
              <TableHead>File</TableHead>
              <TableHead>Taken</TableHead>
              <TableHead className="text-right">Size</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {status.files.map((file) => (
              <TableRow key={file.name}>
                <TableCell className="font-mono">{file.name}</TableCell>
                <TableCell>{formatDateTime(file.createdAt)}</TableCell>
                <TableCell className="text-right tabular-nums">{formatBytes(file.size)}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
      <p className="text-sm text-muted-foreground">
        Files stay on the server; copy them elsewhere to keep them safe. Restore one here or with{' '}
        <code className="font-mono">telltail admin backup restore</code>.
      </p>
    </div>
  )
}
