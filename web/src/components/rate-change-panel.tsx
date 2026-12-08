import { useId, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ArrowDown, ArrowUp, X } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { queryErrorMessage, rateChangeQuery, type SelectedSignals } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { compareInstants, fromLocalInput, toLocalInput } from '@/lib/time-range'
import {
  baselineOptions,
  baselineWindow,
  changeClause,
  displayValue,
  formatChange,
  formatRatio,
  formatShare,
  overlapNote,
  type BaselineOption,
  type RateChange,
  type TimeWindow,
} from '@/lib/rate-change'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/**
 * Rate change analysis: the property values whose share of the events matching the list's filter changed most from a
 * baseline window to the `spike` (picked on the histogram, or typed in here: `onSpikeChange`), significant changes
 * first, then the largest. Clicking a value adds it to the filter (`onFilter` gets the clause).
 */
export function RateChangePanel({
  filter,
  signals,
  spike,
  shown,
  baseline,
  onSpikeChange,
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
  onSpikeChange: (spike: TimeWindow) => void
  onBaselineChange: (baseline: BaselineOption) => void
  onFilter: (clause: string) => void
  onClose: () => void
}) {
  const id = useId()
  // Comparing the whole range with itself says nothing: the period before instead. Compared as instants: the same one
  // can be written more than one way (`.0005Z`, `.00050Z`, an offset).
  const sameAsShown = compareInstants(spike.from, shown.from) === 0 && compareInstants(spike.to, shown.to) === 0
  const option = sameAsShown && baseline === 'range' ? 'previous' : baseline
  const compared = baselineWindow(option, spike, shown)
  const overlap = overlapNote(spike, compared)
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
            {overlap && ` ${overlap}`}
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
      <SpikeForm key={`${spike.from}/${spike.to}`} spike={spike} onSpikeChange={onSpikeChange} />
      {isPending ? (
        <p className="text-sm text-muted-foreground">Comparing…</p>
      ) : error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(error, 'Couldn’t compare the windows. Check that the server is running, then try again.')}
        </p>
      ) : data.events === 0 && data.baselineEvents === 0 ? (
        <p className="text-sm text-muted-foreground">No matching events in either window.</p>
      ) : data.changes.length === 0 && data.truncated ? (
        <p className="text-sm text-muted-foreground">
          Only values that can’t be listed (objects or arrays) changed their share by half a point or more.
        </p>
      ) : data.changes.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No value of the {data.properties} {data.properties === 1 ? 'property' : 'properties'} compared changed its share by half a
          point or more.
        </p>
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
          {data.truncated && <p className="mt-1 text-xs text-muted-foreground">Showing the {data.changes.length} largest changes.</p>}
          {data.changes.some((c) => !c.significant) && (
            <p className="mt-1 text-xs text-muted-foreground">
              Changes marked “may be chance” can’t be told from chance: they rest on too few events (5 at least, and more the more
              values were compared), are one of many values that come and go in both windows (a session among sessions), or
              aren’t borne out by the windows’ time outside each other. They come last.
            </p>
          )}
        </div>
      )}
    </section>
  )
}

/**
 * The spike's bounds as inputs, so it can be picked from the keyboard too (to the second). A bound left as shown keeps
 * its exact time, so editing one doesn't round the other.
 */
function SpikeForm({ spike, onSpikeChange }: { spike: TimeWindow; onSpikeChange: (spike: TimeWindow) => void }) {
  const id = useId()
  const shownFrom = toLocalInput(spike.from, { seconds: true })
  const shownTo = toLocalInput(spike.to, { seconds: true })
  const [from, setFrom] = useState(shownFrom)
  const [to, setTo] = useState(shownTo)
  const [error, setError] = useState<string | null>(null)
  return (
    <form
      aria-label="Spike window"
      className="flex flex-wrap items-center gap-2"
      onSubmit={(e) => {
        e.preventDefault()
        const next = {
          from: from === shownFrom ? spike.from : fromLocalInput(from),
          to: to === shownTo ? spike.to : fromLocalInput(to),
        }
        if (!next.from || !next.to || !(compareInstants(next.from, next.to) < 0)) {
          setError('Give a spike start before its end.')
          return
        }
        setError(null)
        onSpikeChange({ from: next.from, to: next.to })
      }}
    >
      <label htmlFor={`${id}-from`} className="text-sm text-muted-foreground">
        Spike from
      </label>
      <Input
        id={`${id}-from`}
        type="datetime-local"
        step="1"
        className="h-8 w-auto"
        value={from}
        onChange={(e) => setFrom(e.target.value)}
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${id}-error` : undefined}
      />
      <label htmlFor={`${id}-to`} className="text-sm text-muted-foreground">
        to
      </label>
      <Input
        id={`${id}-to`}
        type="datetime-local"
        step="1"
        className="h-8 w-auto"
        value={to}
        onChange={(e) => setTo(e.target.value)}
        aria-invalid={error ? true : undefined}
        aria-describedby={error ? `${id}-error` : undefined}
      />
      <Button type="submit" variant="outline" size="sm">
        Compare this window
      </Button>
      {error && (
        <p id={`${id}-error`} role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
    </form>
  )
}

function ChangeRow({ change, onFilter }: { change: RateChange; onFilter: (clause: string) => void }) {
  const clause = changeClause(change)
  const value = displayValue(change)
  const up = change.change > 0
  const { significant } = change
  return (
    <TableRow className={significant ? undefined : 'text-muted-foreground'}>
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
        {!significant && (
          <span
            className="ml-1 text-xs text-muted-foreground italic"
            title={`Can’t be told from chance: too few events, one of many values that come and go, or not borne out outside the overlap${change.zScore === null ? '' : ` (z = ${change.zScore.toFixed(1)})`}`}
          >
            may be chance
          </span>
        )}
      </TableCell>
    </TableRow>
  )
}
