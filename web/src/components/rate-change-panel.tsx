import { useId } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ArrowDown, ArrowUp, X } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { queryErrorMessage, rateChangeQuery, type SelectedSignals } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import {
  baselineOptions,
  baselineWindow,
  changeClause,
  displayValue,
  formatChange,
  formatRatio,
  formatShare,
  type BaselineOption,
  type RateChange,
  type TimeWindow,
} from '@/lib/rate-change'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/**
 * Rate change analysis: the property values whose share of the events matching the list's filter changed most from a
 * baseline window to the `spike` (picked on the histogram), the largest change first. Clicking a value adds it to the
 * filter (`onFilter` gets the clause).
 */
export function RateChangePanel({
  filter,
  signals,
  spike,
  shown,
  baseline,
  onBaselineChange,
  onFilter,
  onClose,
}: {
  filter: string
  signals?: SelectedSignals
  spike: TimeWindow
  /** The whole span the histogram shows: the `range` baseline. */
  shown: TimeWindow
  baseline: BaselineOption
  onBaselineChange: (baseline: BaselineOption) => void
  onFilter: (clause: string) => void
  onClose: () => void
}) {
  const id = useId()
  // Comparing the whole range with itself says nothing: the period before instead.
  const sameAsShown = spike.from === shown.from && spike.to === shown.to
  const option = sameAsShown && baseline === 'range' ? 'previous' : baseline
  const compared = baselineWindow(option, spike, shown)
  const { data, error, isPending } = useQuery(rateChangeQuery({ filter, signals, spike, baseline: compared }))

  return (
    <section aria-labelledby={`${id}-title`} className="flex max-h-[40vh] shrink-0 flex-col gap-2 rounded-md border p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h2 id={`${id}-title`} className="text-sm font-medium">
            What changed
          </h2>
          <p className="text-xs text-muted-foreground tabular-nums">
            {formatDateTime(spike.from)} – {formatDateTime(spike.to)}
            {data && ` (${data.events.toLocaleString()} ${data.events === 1 ? 'event' : 'events'})`}, compared with{' '}
            {formatDateTime(compared.from)} – {formatDateTime(compared.to)}
            {data && ` (${data.baselineEvents.toLocaleString()})`}.
          </p>
        </div>
        <div className="flex items-center gap-2">
          <label htmlFor={`${id}-baseline`} className="text-sm text-muted-foreground">
            Baseline
          </label>
          <select
            id={`${id}-baseline`}
            value={option}
            onChange={(e) => onBaselineChange(e.target.value as BaselineOption)}
            className={selectClass}
          >
            {baselineOptions.map((o) => (
              <option key={o.value} value={o.value} disabled={o.value === 'range' && sameAsShown}>
                {o.label}
              </option>
            ))}
          </select>
          <Button variant="ghost" size="icon" aria-label="Close the comparison" onClick={onClose}>
            <X aria-hidden />
          </Button>
        </div>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Comparing…</p>
      ) : error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(error, 'Couldn’t compare the windows. Check that the server is running, then try again.')}
        </p>
      ) : data.events === 0 && data.baselineEvents === 0 ? (
        <p className="text-sm text-muted-foreground">No matching events in either window.</p>
      ) : data.changes.length === 0 ? (
        <p className="text-sm text-muted-foreground">No property values to compare.</p>
      ) : (
        <div className="min-h-0 overflow-y-auto">
          <Table aria-label="Property values whose share changed most">
            <TableHeader>
              <TableRow>
                <TableHead>Property</TableHead>
                <TableHead>Value</TableHead>
                <TableHead className="text-right">Spike</TableHead>
                <TableHead className="text-right">Baseline</TableHead>
                <TableHead className="text-right">Change</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {data.changes.map((change) => (
                <ChangeRow key={`${change.property.name}\n${JSON.stringify(change.value)}`} change={change} onFilter={onFilter} />
              ))}
            </TableBody>
          </Table>
          {data.truncated && (
            <p className="mt-1 text-xs text-muted-foreground">Showing the {data.changes.length} largest changes.</p>
          )}
        </div>
      )}
    </section>
  )
}

function ChangeRow({ change, onFilter }: { change: RateChange; onFilter: (clause: string) => void }) {
  const clause = changeClause(change)
  const value = displayValue(change)
  const up = change.change > 0
  return (
    <TableRow>
      <TableCell className="font-mono text-xs">{change.property.name}</TableCell>
      <TableCell className="max-w-96">
        {clause ? (
          <button
            type="button"
            className="max-w-full truncate rounded-sm text-left font-mono text-xs underline-offset-2 hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50 focus-visible:outline-none"
            title={`Add ${clause} to the query`}
            aria-label={`Add ${clause} to the query`}
            onClick={() => onFilter(clause)}
          >
            {value}
          </button>
        ) : (
          <span className="block truncate font-mono text-xs" title={value}>
            {value}
          </span>
        )}
      </TableCell>
      <TableCell className="text-right tabular-nums">
        {formatShare(change.share)} <span className="text-xs text-muted-foreground">({change.events.toLocaleString()})</span>
      </TableCell>
      <TableCell className="text-right tabular-nums">
        {formatShare(change.baselineShare)} <span className="text-xs text-muted-foreground">({change.baselineEvents.toLocaleString()})</span>
      </TableCell>
      <TableCell className="text-right tabular-nums whitespace-nowrap">
        <span className="inline-flex items-center gap-1">
          {change.change !== 0 &&
            (up ? <ArrowUp className="size-3.5" aria-label="Up" /> : <ArrowDown className="size-3.5" aria-label="Down" />)}
          {formatChange(change.change)}
        </span>{' '}
        <span className="text-xs text-muted-foreground">{formatRatio(change)}</span>
      </TableCell>
    </TableRow>
  )
}
