import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Camera } from 'lucide-react'
import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { createSnapshot, errorsFrom, snapshotStatusQuery, type SnapshotStatus } from '@/lib/api'
import { formatBytes, formatCount, formatDateTime, formatEvery } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** Event data snapshots (`/api/admin/snapshots`): list them, take one now, and the last result. Restore is offline. */
export function EventSnapshots() {
  const { data, isPending, isError } = useQuery(snapshotStatusQuery)
  return (
    <section aria-labelledby="snapshots-heading" className="flex max-w-3xl flex-col gap-2">
      <h3 id="snapshots-heading" className="text-base font-semibold tracking-tight">
        Event data snapshots
      </h3>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading snapshots…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load snapshots. Check that the server is running, then reload.
        </p>
      ) : !data.supported ? (
        <p className="text-sm text-muted-foreground">
          Snapshots are for the embedded store. This server stores events in ClickHouse: use ClickHouse’s own backups.
        </p>
      ) : !data.configured ? (
        <p className="text-sm text-muted-foreground">
          No destination is set. Set <code className="font-mono">Snapshots:Destination</code> in the server’s configuration
          to a folder (best on another volume than the data folder) or <code className="font-mono">s3://bucket/prefix</code>,
          then restart it.
        </p>
      ) : (
        <Snapshots status={data} />
      )}
    </section>
  )
}

function Snapshots({ status }: { status: SnapshotStatus }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [error, setError] = useState<string>()
  const start = useMutation({
    mutationFn: createSnapshot,
    onSuccess: () => queryClient.invalidateQueries({ queryKey: snapshotStatusQuery.queryKey }),
    onError: (e) => {
      const errors = errorsFrom(e, 'Couldn’t start a snapshot. Try again.')
      if (mounted()) setError(errors.form ?? Object.values(errors).join(' '))
    },
  })
  const { schedule, lastRun } = status
  const keep = `the newest ${schedule.retain}${schedule.maxAgeSeconds > 0 ? `, none older than ${formatEvery(schedule.maxAgeSeconds)}` : ''}`
  const running = status.running || start.isPending

  return (
    <div className="flex flex-col gap-3">
      <p className="text-sm text-muted-foreground">
        Segments, the catalog and recent events, copied to{' '}
        {status.destination ? (
          <code className="font-mono break-all">{status.destination}</code>
        ) : (
          'where the server’s operator chose'
        )}
        . Each snapshot copies only files the earlier
        ones don’t have.{' '}
        {schedule.enabled ? (
          <>
            Every {formatEvery(schedule.intervalSeconds)}, keeping {keep} (and as many taken on request).
            {status.nextRunAt ? ` Next: ${formatDateTime(status.nextRunAt)}.` : ''}
          </>
        ) : (
          <>
            Not scheduled: set <code className="font-mono">Snapshots:Enabled</code> to take them on a schedule.
          </>
        )}
      </p>
      <div className="flex items-center gap-3">
        <Button
          type="button"
          variant="outline"
          disabled={running}
          onClick={() => {
            setError(undefined)
            start.mutate()
          }}
        >
          <Camera aria-hidden />
          {running ? 'Taking a snapshot…' : 'Take a snapshot now'}
        </Button>
      </div>
      {error && (
        <p role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
      {lastRun && !lastRun.succeeded ? (
        <p role="alert" className="text-sm text-destructive">
          The last snapshot, at {formatDateTime(lastRun.at)}, failed: {lastRun.error}
          {status.lastSuccessAt ? ` The last one that worked was at ${formatDateTime(status.lastSuccessAt)}.` : ''}
        </p>
      ) : lastRun ? (
        <p role="status" className="text-sm text-muted-foreground">
          Last snapshot: {formatDateTime(lastRun.at)}, {formatCount(lastRun.files)} files, {formatCount(lastRun.copiedFiles)}{' '}
          copied ({formatBytes(lastRun.copiedBytes)})
          {lastRun.snapshotsDeleted > 0 ? `, ${formatCount(lastRun.snapshotsDeleted)} old ones deleted` : ''}.
          {lastRun.warning ? ` ${lastRun.warning}` : ''}
        </p>
      ) : null}
      {status.unreadable.length > 0 && (
        <p role="alert" className="text-sm text-destructive">
          {status.unreadable.length === 1 ? 'A manifest' : `${status.unreadable.length} manifests`} couldn’t be read (
          {status.unreadable.join(', ')}): old snapshots’ files are kept until it’s fixed or removed.
        </p>
      )}
      {status.snapshotsError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t list the snapshots: {status.snapshotsError}
        </p>
      ) : status.snapshots.length === 0 ? (
        <p className="text-sm text-muted-foreground">No snapshots yet.</p>
      ) : (
        <Table aria-label="Event data snapshots">
          <TableHeader>
            <TableRow>
              <TableHead>Snapshot</TableHead>
              <TableHead>Taken</TableHead>
              <TableHead>Kind</TableHead>
              <TableHead className="text-right">Segments</TableHead>
              <TableHead className="text-right">Recent rows</TableHead>
              <TableHead className="text-right">Size</TableHead>
              <TableHead className="text-right">Copied</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {status.snapshots.map((snapshot) => (
              <TableRow key={snapshot.id}>
                <TableCell className="font-mono">{snapshot.id}</TableCell>
                <TableCell>{formatDateTime(snapshot.createdAt)}</TableCell>
                <TableCell>
                  {snapshot.scheduled ? 'Scheduled' : 'On request'}
                  {snapshot.own ? '' : ', taken over'}
                </TableCell>
                <TableCell className="text-right tabular-nums">{formatCount(snapshot.segments)}</TableCell>
                <TableCell className="text-right tabular-nums">{formatCount(snapshot.hotRows)}</TableCell>
                <TableCell className="text-right tabular-nums">{formatBytes(snapshot.bytes)}</TableCell>
                <TableCell className="text-right tabular-nums">{formatBytes(snapshot.copiedBytes)}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
      <p className="text-sm text-muted-foreground">
        Restore one into an empty data folder with the server’s{' '}
        <code className="font-mono">snapshot restore</code> command while it is stopped, then restore a metadata backup
        from the same time.
      </p>
    </div>
  )
}
