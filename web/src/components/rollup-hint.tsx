import { Layers } from 'lucide-react'
import type { RollupUse } from '@/lib/api'
import { formatDateTime } from '@/lib/format'

/** What a result read from a rollup: which, and over what (the rest of the range from the events). */
function rollupDescription(rollup: RollupUse): string {
  const range = rollup.from ? `${formatDateTime(rollup.from)} to ${formatDateTime(rollup.to)}` : `the start to ${formatDateTime(rollup.to)}`
  return `Read from rollup ${rollup.name} from ${range}, and from the events for the rest of the range. Its buckets still count events retention has deleted since.`
}

/**
 * That a result was read partly from a rollup's buckets (the server's `rollup`), with what and over when on hover and
 * for screen readers. `compact`: the icon alone (a dashboard panel's header).
 */
export function RollupHint({ rollup, compact = false }: { rollup?: RollupUse; compact?: boolean }) {
  if (!rollup) return null
  const description = rollupDescription(rollup)
  return (
    <span className="inline-flex shrink-0 items-center gap-1 text-xs text-muted-foreground" title={description}>
      <Layers aria-hidden className="size-3.5" />
      {compact ? <span className="sr-only">{description}</span> : <span>From rollup {rollup.name}</span>}
      {!compact && <span className="sr-only">. {description}</span>}
    </span>
  )
}
