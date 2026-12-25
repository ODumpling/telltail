import { useMemo, useState, type FormEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { ArrowDown, RefreshCw, Search } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Sparkline, StatusActions, StatusBadge } from '@/components/error-group-parts'
import { TimeRangePicker } from '@/components/time-range-picker'
import {
  authStateQuery,
  defaultErrorRange,
  errorGroupsQuery,
  queryErrorMessage,
  type ErrorGroup,
  type ErrorGroupSort,
  type ErrorGroupStatusFilter,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatCount, formatDateTime, timeAgo as ago } from '@/lib/format'
import type { TimeRange } from '@/lib/time-range'
import type { ErrorsSearch } from '@/routes/errors.index'

const tabs: { status: ErrorGroupStatusFilter; label: string }[] = [
  { status: 'unresolved', label: 'Unresolved' },
  { status: 'resolved', label: 'Resolved' },
  { status: 'ignored', label: 'Ignored' },
  { status: 'all', label: 'All' },
]

/**
 * Errors: exceptions and span errors grouped by fingerprint, with their counts and trend over the range, by status.
 * A row opens the group; Editors resolve or ignore from the row.
 */
export function ErrorsPage() {
  const search = useSearch({ from: '/errors/' })
  const { status = 'unresolved', sort = 'lastSeen', q = '', service = '' } = search
  const range = useMemo<TimeRange>(
    () =>
      search.range || search.from || search.to
        ? { ...(search.range && { range: search.range }), ...(search.from && { from: search.from }), ...(search.to && { to: search.to }) }
        : { range: defaultErrorRange },
    [search.range, search.from, search.to],
  )
  const navigate = useNavigate({ from: '/errors/' })
  const queryClient = useQueryClient()
  const query = errorGroupsQuery({ status, sort, q, service, range })
  const { data, error, isPending, isFetching } = useQuery(query)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')

  const update = (next: Partial<ErrorsSearch>) => void navigate({ search: (prev) => ({ ...prev, ...next }) })
  const reload = () => void queryClient.resetQueries({ queryKey: query.queryKey, exact: true })
  const applyRange = (next: TimeRange) => update({ range: next.range, from: next.from, to: next.to })

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Errors</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            Exceptions and failed spans, grouped by type and where they were thrown.
            {data?.truncated && <span> Only the most recently seen groups were read; narrow the range to see others.</span>}
          </p>
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} />
          <Button variant="outline" size="sm" onClick={reload} disabled={isFetching}>
            <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      <div className="flex flex-wrap items-center justify-between gap-3">
        <nav aria-label="Status" className="flex gap-1">
          {tabs.map((tab) => (
            <Button
              key={tab.status}
              variant={tab.status === status ? 'secondary' : 'ghost'}
              size="sm"
              aria-current={tab.status === status ? 'page' : undefined}
              onClick={() => update({ status: tab.status === 'unresolved' ? undefined : tab.status })}
            >
              {tab.label}
              {tab.status !== 'all' && data && (
                <span className="text-xs text-muted-foreground tabular-nums">{formatCount(data.counts[tab.status])}</span>
              )}
            </Button>
          ))}
        </nav>
        <Filters key={`${q}\0${service}`} q={q} service={service} filtersRows={auth?.user?.access?.filtersRows === true} onApply={(next) => update(next)} />
      </div>
      <div className="min-h-0 flex-1 overflow-auto">
        {isPending ? (
          <p className="text-sm text-muted-foreground">Loading errors…</p>
        ) : error ? (
          <p role="alert" className="text-sm text-destructive">
            {queryErrorMessage(error, 'Couldn’t load errors. Check that the server is running, then refresh.')}
          </p>
        ) : data.groups.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            {q || service
              ? 'No error groups match in this time range.'
              : status === 'unresolved'
                ? 'No unresolved errors in this time range.'
                : `No ${status === 'all' ? '' : `${status} `}error groups in this time range.`}
          </p>
        ) : (
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Error</TableHead>
                <TableHead>Trend</TableHead>
                <SortableHead label="Count" by="count" sort={sort} onSort={(s) => update({ sort: s === 'lastSeen' ? undefined : s })} align="right" />
                <TableHead>Services</TableHead>
                <SortableHead label="Last seen" by="lastSeen" sort={sort} onSort={() => update({ sort: undefined })} />
                <SortableHead label="First seen" by="firstSeen" sort={sort} onSort={(s) => update({ sort: s })} />
                {canEdit && (
                  <TableHead>
                    <span className="sr-only">Actions</span>
                  </TableHead>
                )}
              </TableRow>
            </TableHeader>
            <TableBody>
              {data.groups.map((group) => (
                <GroupRow
                  key={group.fingerprint}
                  group={group}
                  canEdit={canEdit}
                  range={range}
                  open={() => void navigate({ to: '/errors/$fingerprint', params: { fingerprint: group.fingerprint }, search: range })}
                />
              ))}
            </TableBody>
          </Table>
        )}
        {data && data.total > data.groups.length && (
          <p className="mt-2 text-xs text-muted-foreground tabular-nums">
            Showing {formatCount(data.groups.length)} of {formatCount(data.total)} groups.
          </p>
        )}
      </div>
    </div>
  )
}

function GroupRow({ group, canEdit, range, open }: { group: ErrorGroup; canEdit: boolean; range: TimeRange; open: () => void }) {
  return (
    <TableRow className="cursor-pointer" onClick={open}>
      <TableCell className="max-w-xl">
        <div className="flex items-center gap-2">
          <Link
            to="/errors/$fingerprint"
            params={{ fingerprint: group.fingerprint }}
            search={range}
            className="truncate font-medium hover:underline"
            title={group.title}
            onClick={(e) => e.stopPropagation()}
          >
            {group.title}
          </Link>
          {(group.regressed || group.status !== 'unresolved') && <StatusBadge group={group} />}
          {group.source === 'span' && <Badge variant="outline">span</Badge>}
        </div>
        {group.culprit && <div className="truncate font-mono text-xs text-muted-foreground">{group.culprit}</div>}
      </TableCell>
      <TableCell>
        <Sparkline trend={group.trend} label={`${formatCount(group.count)} in the range`} />
      </TableCell>
      <TableCell className="text-right tabular-nums">{formatCount(group.count)}</TableCell>
      <TableCell className="max-w-48 truncate text-sm" title={group.services.join(', ')}>
        {group.services.length > 0 ? group.services.join(', ') : <span className="text-muted-foreground">unknown</span>}
      </TableCell>
      <TableCell className="text-sm whitespace-nowrap tabular-nums" title={group.lastSeen ? formatDateTime(group.lastSeen) : undefined}>
        {group.lastSeen ? ago(group.lastSeen) : '—'}
      </TableCell>
      <TableCell className="text-sm whitespace-nowrap tabular-nums" title={formatDateTime(group.firstSeen)}>
        {ago(group.firstSeen)}
      </TableCell>
      {canEdit && (
        <TableCell>
          <StatusActions group={group} size="xs" />
        </TableCell>
      )}
    </TableRow>
  )
}

function Filters({
  q,
  service,
  filtersRows,
  onApply,
}: {
  q: string
  service: string
  /** A row filter: the server searches only the title (named from an occurrence the user may read) and the fingerprint. */
  filtersRows: boolean
  onApply: (next: { q?: string; service?: string }) => void
}) {
  const [text, setText] = useState(q)
  const [svc, setSvc] = useState(service)
  const submit = (e: FormEvent) => {
    e.preventDefault()
    onApply({ q: text.trim() || undefined, service: svc.trim() || undefined })
  }
  return (
    <form role="search" className="flex items-center gap-2" onSubmit={submit}>
      <Input aria-label="Search errors" placeholder={filtersRows ? 'Search title' : 'Search title, type or frame'} className="h-8 w-64" value={text} onChange={(e) => setText(e.target.value)} />
      <Input aria-label="Service" placeholder="Service" className="h-8 w-40" value={svc} onChange={(e) => setSvc(e.target.value)} />
      <Button type="submit" variant="outline" size="sm">
        <Search aria-hidden />
        Search
      </Button>
    </form>
  )
}

function SortableHead({
  label,
  by,
  sort,
  onSort,
  align,
}: {
  label: string
  by: ErrorGroupSort
  sort: ErrorGroupSort
  onSort: (sort: ErrorGroupSort) => void
  align?: 'right'
}) {
  const active = sort === by
  return (
    <TableHead aria-sort={active ? 'descending' : undefined} className={align === 'right' ? 'text-right' : undefined}>
      <button
        type="button"
        className={`inline-flex items-center gap-1 hover:text-foreground ${active ? 'text-foreground' : ''}`}
        onClick={() => onSort(by)}
      >
        {label}
        {active && <ArrowDown className="size-3.5" aria-hidden />}
      </button>
    </TableHead>
  )
}
