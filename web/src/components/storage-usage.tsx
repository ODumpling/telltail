import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { TimeSeriesChart } from '@/components/aggregate-results'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { queryErrorMessage, storageUsageQuery, type StorageUsageBreakdown, type UsageBy, type UsageGroup } from '@/lib/api'
import { formatBytes, formatCount, formatEvery } from '@/lib/format'
import {
  formatShare,
  groupEventsSearch,
  groupName,
  trendSeries,
  usageBounds,
  usageBreakdowns,
  usageRanges,
  type UsageBreakdown,
  type UsageRange,
} from '@/lib/storage-usage'

type Sort = 'bytes' | 'events'

/**
 * Groups the breakdown lists, and event types listed as the noisiest: the same, so the noisiest and the breakdown by
 * event type ranked by events are one query.
 */
const usageTop = 10

/**
 * Settings › Storage, for Admins: what fills the store over a time range. Events over time, a breakdown by service,
 * level, event type or signal, and the noisiest event types with links to their events. `now` is when the range ends,
 * so the three views and their links cover the same span.
 */
export function StorageUsageSection({
  range,
  by,
  sort,
  now,
  onChange,
}: {
  range: UsageRange
  by: UsageBreakdown
  sort: Sort
  now: number
  onChange: (change: { range?: UsageRange; by?: UsageBreakdown; sort?: Sort }) => void
}) {
  const bounds = useMemo(() => usageBounds(range, now), [range, now])

  return (
    <section aria-labelledby="usage-heading" className="flex flex-col gap-4">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div>
          <h3 id="usage-heading" className="text-base font-semibold tracking-tight">
            What fills the store
          </h3>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Events and their estimated size. Sizes count each event’s text uncompressed, so they show each group’s share
            of the store; on disk, compressed, it all takes less.
          </p>
        </div>
        <ToggleGroup
          label="Usage time range"
          options={usageRanges.map((p) => ({ key: p.key, label: p.label }))}
          value={range}
          onChange={(key) => onChange({ range: key })}
        />
      </div>
      <UsageTrend {...bounds} />
      <UsageBreakdownTable {...bounds} by={by} sort={sort} onChange={onChange} />
      <NoisyEventTypes {...bounds} />
    </section>
  )
}

// Counts only: the chart shows events, and the breakdown below gives the range's size.
function UsageTrend({ from, to }: { from: string; to: string }) {
  const { data, error, isPending, isPlaceholderData } = useQuery(storageUsageQuery({ by: 'time', from, to, bytes: false }))
  const series = useMemo(() => (data ? trendSeries(data) : null), [data])

  return (
    <div className="flex flex-col gap-1">
      <h4 className="text-sm font-medium">Events over time</h4>
      <p className="text-sm text-muted-foreground">
        Buckets follow each event’s own timestamp, not when it was ingested.
      </p>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading events over time…</p>
      ) : error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(error, 'Couldn’t load events over time.')}
        </p>
      ) : (
        <div className={isPlaceholderData ? 'opacity-60' : undefined} aria-busy={isPlaceholderData}>
          <p className="text-sm text-muted-foreground tabular-nums">
            {formatCount(data.total.events)} {data.total.events === 1 ? 'event' : 'events'}
            {data.bucketMs ? ` · ${formatEvery(data.bucketMs / 1000)} per point` : ''}
          </p>
          {series && data.total.events > 0 && <TimeSeriesChart data={series} height={160} label="Events over time" />}
        </div>
      )}
    </div>
  )
}

function UsageBreakdownTable({
  from,
  to,
  by,
  sort,
  onChange,
}: {
  from: string
  to: string
  by: UsageBreakdown
  sort: Sort
  onChange: (change: { by?: UsageBreakdown; sort?: Sort }) => void
}) {
  const { data, error, isPending, isPlaceholderData } = useQuery(storageUsageQuery({ by, from, to, sort, top: usageTop }))

  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <ToggleGroup label="Break down by" options={usageBreakdowns} value={by} onChange={(key) => onChange({ by: key })} />
        <ToggleGroup
          label="Rank by"
          options={[
            { key: 'bytes', label: 'Size' },
            { key: 'events', label: 'Events' },
          ]}
          value={sort}
          onChange={(key) => onChange({ sort: key })}
        />
      </div>
      {by === 'signal' && (
        <p className="text-sm text-muted-foreground">
          An event can match several signals, or none, so each signal counts on its own and together they can add up to
          more than the whole range.
        </p>
      )}
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading the breakdown…</p>
      ) : error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(error, 'Couldn’t load the breakdown.')}
        </p>
      ) : (
        // The previous range or grouping stays, dimmed, while the next loads; it names what it shows itself (`data.by`).
        <div className={`flex flex-col gap-2${isPlaceholderData ? ' opacity-60' : ''}`} aria-busy={isPlaceholderData}>
          {data.groups.length === 0 ? (
            data.by === 'signal' && data.skipped > 0 ? (
              <SkippedSignals skipped={data.skipped} />
            ) : (
              <p className="text-sm text-muted-foreground">{data.by === 'signal' ? 'No signals yet.' : 'No events in this range.'}</p>
            )
          ) : (
            <>
              <p className="text-sm text-muted-foreground tabular-nums">
                {formatCount(data.total.events)} {data.total.events === 1 ? 'event' : 'events'} in this range · about{' '}
                {formatBytes(data.total.bytes)}
              </p>
              <UsageTable
                data={data}
                sort={sort}
                label={`Usage by ${breakdownTitle(data.by).toLowerCase()}`}
                nameHeading={breakdownTitle(data.by)}
              />
              {data.skipped > 0 && <SkippedSignals skipped={data.skipped} />}
            </>
          )}
        </div>
      )}
    </div>
  )
}

function breakdownTitle(by: UsageBy) {
  return usageBreakdowns.find((b) => b.key === by)?.label ?? by
}

function SkippedSignals({ skipped }: { skipped: number }) {
  return (
    <p className="text-sm text-muted-foreground">
      {formatCount(skipped)} {skipped === 1 ? 'signal isn’t' : 'signals aren’t'} counted: only the first 50 are, up to
      32,000 characters of filters in all, and a signal whose filter no longer parses is skipped.
    </p>
  )
}

// Keeps sizes (its table shows them), so it can't be count-only; ranked by events with the breakdown's top, the breakdown
// by event type ranked by events is this same query.
function NoisyEventTypes({ from, to }: { from: string; to: string }) {
  const { data, error, isPending, isPlaceholderData } = useQuery(
    storageUsageQuery({ by: 'eventType', from, to, sort: 'events', top: usageTop }),
  )

  return (
    <div className="flex flex-col gap-2">
      <h4 className="text-sm font-medium">Noisiest event types</h4>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading event types…</p>
      ) : error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(error, 'Couldn’t load the event types.')}
        </p>
      ) : data.groups.length === 0 ? (
        <p className="text-sm text-muted-foreground">No events in this range.</p>
      ) : (
        <div className={isPlaceholderData ? 'opacity-60' : undefined} aria-busy={isPlaceholderData}>
          <UsageTable data={data} sort="events" label="Noisiest event types" nameHeading="Template" showOther={false} />
        </div>
      )}
    </div>
  )
}

/** Groups with their events, estimated size and share (of what `sort` ranks by), each linking to its events. */
function UsageTable({
  data,
  sort,
  label,
  nameHeading,
  showOther = true,
}: {
  data: StorageUsageBreakdown
  sort: Sort
  label: string
  nameHeading: string
  showOther?: boolean
}) {
  const total = data.total[sort]
  return (
    <Table aria-label={label}>
      <TableHeader>
        <TableRow>
          <TableHead>{nameHeading}</TableHead>
          <TableHead className="text-right">Events</TableHead>
          <TableHead className="text-right">Estimated size</TableHead>
          <TableHead className="w-40">Share of {sort === 'bytes' ? 'size' : 'events'}</TableHead>
          <TableHead>
            <span className="sr-only">Events page</span>
          </TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {data.groups.map((group) => (
          <TableRow key={String(group.key)}>
            <TableCell className="max-w-md truncate" title={title(data.by, group)}>
              {groupName(data.by, group)}
            </TableCell>
            <TableCell className="text-right tabular-nums">{formatCount(group.events)}</TableCell>
            <TableCell className="text-right tabular-nums">{formatBytes(group.bytes)}</TableCell>
            <TableCell>
              <ShareBar part={group[sort]} total={total} />
            </TableCell>
            <TableCell className="text-right">
              <EventsLink by={data.by} group={group} from={data.from} to={data.to} />
            </TableCell>
          </TableRow>
        ))}
        {showOther && data.other && (
          <TableRow>
            <TableCell className="text-muted-foreground">
              Other ({formatCount(data.other.groups)} more)
            </TableCell>
            <TableCell className="text-right tabular-nums">{formatCount(data.other.events)}</TableCell>
            <TableCell className="text-right tabular-nums">{formatBytes(data.other.bytes)}</TableCell>
            <TableCell>
              <ShareBar part={data.other[sort]} total={total} />
            </TableCell>
            <TableCell />
          </TableRow>
        )}
      </TableBody>
    </Table>
  )
}

// The full name on hover: an event type's template with its number, a signal's title.
function title(by: UsageBy, group: UsageGroup) {
  return by === 'eventType' ? `${group.label ?? ''} (@EventType = ${group.key})` : groupName(by, group)
}

function ShareBar({ part, total }: { part: number; total: number }) {
  const share = formatShare(part, total)
  const width = total > 0 ? Math.min(100, (part / total) * 100) : 0
  return (
    <div className="flex items-center gap-2">
      <div className="h-1.5 flex-1 overflow-hidden rounded-full bg-muted" aria-hidden>
        <div className="h-full rounded-full bg-(--series-1)" style={{ width: `${width}%` }} />
      </div>
      <span className="w-12 text-right text-xs text-muted-foreground tabular-nums">{share}</span>
    </div>
  )
}

function EventsLink({ by, group, from, to }: { by: UsageBy; group: UsageGroup; from: string; to: string }) {
  const search = groupEventsSearch(by, group)
  if (!search) return null
  return (
    <Link
      to="/events"
      search={{ ...search, from, to }}
      className="text-xs whitespace-nowrap underline underline-offset-2"
      aria-label={`View events: ${groupName(by, group)}`}
    >
      View events
    </Link>
  )
}

function ToggleGroup<K extends string>({
  label,
  options,
  value,
  onChange,
}: {
  label: string
  options: readonly { key: K; label: string }[]
  value: K
  onChange: (key: K) => void
}) {
  return (
    <div role="group" aria-label={label} className="flex flex-wrap gap-1">
      {options.map((option) => (
        <Button
          key={option.key}
          type="button"
          variant={value === option.key ? 'secondary' : 'ghost'}
          size="sm"
          aria-pressed={value === option.key}
          onClick={() => onChange(option.key)}
        >
          {option.label}
        </Button>
      ))}
    </div>
  )
}
