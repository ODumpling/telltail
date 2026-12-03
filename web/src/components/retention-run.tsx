import type { RetentionRun } from '@/lib/api'
import { formatBytes, formatCount } from '@/lib/format'

/** One line on the last retention pass: when it ran and what it deleted, or why it failed. */
export function RetentionRunSummary({ run }: { run: RetentionRun | null }) {
  if (!run) return <p className="text-sm text-muted-foreground">Retention hasn’t run since the server started.</p>

  const when = (
    <time dateTime={run.finishedAt} className="tabular-nums">
      {new Date(run.finishedAt).toLocaleString()}
    </time>
  )
  if (run.error) {
    return (
      <p role="alert" className="text-sm text-destructive">
        Last run {when} failed: {run.error}
      </p>
    )
  }

  return (
    <p className="text-sm text-muted-foreground">
      Last run {when}:{' '}
      {run.eventsCutoff === null ? (
        'events are kept forever, nothing to delete.'
      ) : run.segmentsDeleted === 0 ? (
        'no segments old enough to delete.'
      ) : (
        <span className="text-foreground tabular-nums">
          deleted {formatCount(run.segmentsDeleted)} {run.segmentsDeleted === 1 ? 'segment' : 'segments'} (
          {formatCount(run.rowsDeleted)} events, {formatBytes(run.bytesDeleted)}).
        </span>
      )}
    </p>
  )
}
