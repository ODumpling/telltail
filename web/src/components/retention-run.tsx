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

  const rewritten = run.segmentsRewritten ?? 0
  if (run.paused && run.segmentsDeleted === 0 && rewritten === 0) {
    return (
      <p className="text-sm text-muted-foreground">
        Last run {when}: skipped while a ClickHouse cutover was running. The next run catches up.
      </p>
    )
  }

  const spans = run.spansDeleted ?? 0
  const points = run.metricPointsDeleted ?? 0
  const samples = run.profileSamplesDeleted ?? 0
  const events = run.rowsDeleted - spans - points - samples
  const counts = [
    ...(events > 0 || spans + points + samples === 0 ? [`${formatCount(events)} ${events === 1 ? 'event' : 'events'}`] : []),
    ...(spans > 0 ? [`${formatCount(spans)} ${spans === 1 ? 'span' : 'spans'}`] : []),
    ...(points > 0 ? [`${formatCount(points)} metric ${points === 1 ? 'data point' : 'data points'}`] : []),
    ...(samples > 0 ? [`${formatCount(samples)} profile ${samples === 1 ? 'sample' : 'samples'}`] : []),
    formatBytes(run.bytesDeleted),
  ]
  const segments = (count: number) => `${formatCount(count)} ${count === 1 ? 'segment' : 'segments'}`
  return (
    <p className="text-sm text-muted-foreground">
      Last run {when}:{' '}
      {run.segmentsDeleted === 0 && rewritten === 0 ? (
        run.eventsCutoff === null ? (
          'nothing expired.'
        ) : (
          'no segments old enough to delete.'
        )
      ) : (
        <span className="text-foreground tabular-nums">
          {run.segmentsDeleted > 0 && `deleted ${segments(run.segmentsDeleted)}`}
          {run.segmentsDeleted > 0 && rewritten > 0 && ', '}
          {rewritten > 0 && `rewrote ${segments(rewritten)}`} ({counts.join(', ')}).
        </span>
      )}
      {run.paused && ' Stopped part-way: a ClickHouse migration paused retention. The next run picks up the rest.'}
    </p>
  )
}
