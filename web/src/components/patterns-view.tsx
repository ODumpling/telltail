import { useMemo, useState, type ReactNode } from 'react'
import { ArrowDown, ArrowUp, List, Minus, Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import type { EventPattern, EventPatterns } from '@/lib/api'
import { formatShare, labelText, sortPatterns, type PatternSort } from '@/lib/patterns'

const defaultSort: PatternSort = { by: 'count', descending: true }

// What the server masks in a message (`MessageMasker`), and a template's holes (`{Name}`, `{@Order}`, `{Elapsed:0.0}`).
const masked = /<(?:n|str|jwt|guid|email|path|hex|ts|ip|mac|id|pod|\*)>/g
const holes = /\{\{|\}\}|\{[^{}\s]+\}/g

/** A pattern's text with what varies (masked tokens or template holes) marked. */
export function PatternText({ pattern }: { pattern: Pick<EventPattern, 'text' | 'templated'> }) {
  const parts: ReactNode[] = []
  const regex = pattern.templated ? holes : masked
  let last = 0
  for (const match of pattern.text.matchAll(regex)) {
    // `{{` and `}}` are a template's literal braces.
    if (match[0] === '{{' || match[0] === '}}') continue
    if (match.index > last) parts.push(pattern.text.slice(last, match.index))
    parts.push(
      <mark key={match.index} className="rounded-sm bg-primary/10 px-0.5 text-primary">
        {match[0]}
      </mark>,
    )
    last = match.index + match[0].length
  }
  if (last < pattern.text.length) parts.push(pattern.text.slice(last))
  return <span className="font-mono text-xs break-all whitespace-pre-wrap">{parts}</span>
}

/** A trend as a small line, scaled to its own peak; described for screen readers. */
export function Sparkline({ values, bucket }: { values: number[]; bucket: string | null }) {
  const width = 96
  const height = 24
  const peak = Math.max(...values, 0)
  const step = values.length > 1 ? width / (values.length - 1) : width
  const points = values.map((v, i) => `${(i * step).toFixed(1)},${(height - 1 - (peak ? (v / peak) * (height - 2) : 0)).toFixed(1)}`)
  return (
    <svg
      role="img"
      aria-label={`Trend: at most ${peak.toLocaleString()} per ${bucket ?? 'bucket'}`}
      width={width}
      height={height}
      viewBox={`0 0 ${width} ${height}`}
      className="overflow-visible text-primary"
    >
      <polyline points={points.join(' ')} fill="none" stroke="currentColor" strokeWidth={1.5} strokeLinejoin="round" />
    </svg>
  )
}

/**
 * The log patterns of the events the search finds: each pattern's text (what varies marked), events, share and trend,
 * with actions to narrow the search to it, leave it out, or list its events.
 */
export function PatternsView({
  data,
  filtered,
  ranged,
  onFilter,
  onExclude,
  onViewEvents,
}: {
  data: EventPatterns
  filtered: boolean
  ranged: boolean
  onFilter: (pattern: EventPattern) => void
  onExclude: (pattern: EventPattern) => void
  onViewEvents: (pattern: EventPattern) => void
}) {
  const [sort, setSort] = useState<PatternSort>(defaultSort)
  const rows = useMemo(() => sortPatterns(data.patterns, sort), [data.patterns, sort])

  if (data.patterns.length === 0) {
    return (
      <p className="text-sm text-muted-foreground">
        {filtered ? 'No events match this search' : 'No events'}
        {ranged ? ' in this time range.' : '.'}
      </p>
    )
  }

  const toggle = (by: PatternSort['by']) =>
    setSort((current) => (current.by === by ? { by, descending: !current.descending } : { by, descending: by === 'count' }))

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-2">
      <p className="text-sm text-muted-foreground tabular-nums">
        {data.truncated
          ? `The ${data.patterns.length.toLocaleString()} largest of ${data.groups.toLocaleString()} patterns`
          : `${data.groups.toLocaleString()} ${data.groups === 1 ? 'pattern' : 'patterns'}`}{' '}
        in {data.total.toLocaleString()} {data.total === 1 ? 'event' : 'events'}.
        {data.trendsOmitted && ' Trends are left out: the server’s row limit (Query:MaxRows) can’t hold them for this many patterns.'}
      </p>
      <div className="min-h-0 flex-1 overflow-auto rounded-md border">
        <Table aria-label="Log patterns">
          <TableHeader>
            <TableRow>
              <SortableHead label="Pattern" by="text" sort={sort} onSort={toggle} />
              <SortableHead label="Events" by="count" sort={sort} onSort={toggle} className="text-right" />
              <TableHead className="text-right">Share</TableHead>
              <TableHead>Trend</TableHead>
              <TableHead className="sr-only">Actions</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((pattern) => (
              <TableRow key={pattern.key ?? `type-${pattern.eventType ?? ''}`}>
                <TableCell className="max-w-xl align-top whitespace-normal">
                  <div className="flex flex-col gap-1">
                    <div className="flex items-start gap-2">
                      <PatternText pattern={pattern} />
                      {pattern.templated && (
                        <Badge variant="outline" className="shrink-0" title="Grouped by its message template">
                          Template
                        </Badge>
                      )}
                      {pattern.key === null && (
                        <Badge variant="outline" className="shrink-0" title="Stored before log patterns: grouped by event type">
                          Event type
                        </Badge>
                      )}
                    </div>
                    <span className="truncate text-xs text-muted-foreground" title={pattern.sample}>
                      <span className="sr-only">Latest: </span>
                      {pattern.sample}
                    </span>
                  </div>
                </TableCell>
                <TableCell className="text-right align-top tabular-nums">{pattern.count.toLocaleString()}</TableCell>
                <TableCell className="text-right align-top tabular-nums">{formatShare(pattern.count, data.total)}</TableCell>
                <TableCell className="align-top">
                  {pattern.trend && pattern.trend.length > 1 ? (
                    <Sparkline values={pattern.trend} bucket={data.bucket} />
                  ) : (
                    <span className="text-xs text-muted-foreground">—</span>
                  )}
                </TableCell>
                <TableCell className="text-right align-top whitespace-nowrap">
                  <Button variant="ghost" size="icon-xs" aria-label={`Include pattern ${labelText(pattern.text)}`} title="Only this pattern" onClick={() => onFilter(pattern)}>
                    <Plus aria-hidden />
                  </Button>
                  <Button variant="ghost" size="icon-xs" aria-label={`Exclude pattern ${labelText(pattern.text)}`} title="Leave this pattern out" onClick={() => onExclude(pattern)}>
                    <Minus aria-hidden />
                  </Button>
                  <Button variant="ghost" size="icon-xs" aria-label={`View events of pattern ${labelText(pattern.text)}`} title="List this pattern’s events" onClick={() => onViewEvents(pattern)}>
                    <List aria-hidden />
                  </Button>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </div>
    </div>
  )
}

function SortableHead({
  label,
  by,
  sort,
  onSort,
  className,
}: {
  label: string
  by: PatternSort['by']
  sort: PatternSort
  onSort: (by: PatternSort['by']) => void
  className?: string
}) {
  const active = sort.by === by
  const Arrow = sort.descending ? ArrowDown : ArrowUp
  return (
    <TableHead aria-sort={active ? (sort.descending ? 'descending' : 'ascending') : undefined} className={className}>
      <button
        type="button"
        className={`inline-flex items-center gap-1 hover:text-foreground ${active ? 'text-foreground' : ''}`}
        onClick={() => onSort(by)}
      >
        {label}
        {active && <Arrow className="size-3.5" aria-hidden />}
      </button>
    </TableHead>
  )
}
