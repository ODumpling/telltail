import {
  lazy,
  Suspense,
  useId,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
  type FormEvent,
  type KeyboardEvent,
  type MouseEvent,
  type ReactNode,
} from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useRouter, useSearch } from '@tanstack/react-router'
import { ArrowLeft, ArrowRight, ArrowUpRight, Mail, Pencil, Plus, RefreshCw, Trash2 } from 'lucide-react'
import { ResultTable, TimeSeriesChart } from '@/components/aggregate-results'
import { drillFor, pickPoint, useOpenDrill, type Drill, type DrillLink } from '@/components/drilldown'
import { FilterBar, VariableControls, VariablesEditor } from '@/components/dashboard-variables'
import type { MapPlace } from '@/components/geo-map'
import { ExportMenu } from '@/components/export-menu'
import { RollupHint } from '@/components/rollup-hint'
import { PanelOptionsEditor } from '@/components/panel-options-editor'
import { BarChart, Gauge, HeatmapChart, PieChart, SingleValue, Summary } from '@/components/panel-visualizations'
import { QueryEditor } from '@/components/query-editor'
import { SignalPicker } from '@/components/signal-picker'
import { TimeRangePicker } from '@/components/time-range-picker'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  aggregateQuery,
  ApiError,
  authStateQuery,
  dashboardQuery,
  dashboardsQuery,
  deleteDashboard,
  InvalidFilterError,
  isAggregateQuery,
  isMetricQuery,
  NotFoundError,
  panelColumns,
  panelMaxHeight,
  queryErrorMessage,
  refreshIntervals,
  signalsQuery,
  updateDashboard,
  type AggregateQueryResult,
  type Dashboard,
  type DashboardInput,
  type DashboardPanel,
  panelVisualizations,
  type PanelVisualization,
  type SelectedSignals,
  type AdHocFilter,
  type VariableValues,
  workspacesQuery,
} from '@/lib/api'
import { accessAllows, hasRole } from '@/lib/auth'
import {
  fromDraftVariable,
  newDraftVariable,
  toDraftVariable,
  toFilterParam,
  toFilters,
  useDashboardVariables,
  validateVariables,
  valuesFor,
  withVariable,
  type DraftVariable,
} from '@/lib/dashboard-variables'
import { aggregateExportOptions, saveAggregate } from '@/lib/export'
import { formatSignalIds, maxSelectedSignals, selectSignals, signalIds } from '@/lib/signals'
import { rangePresets, type RangePreset, type TimeRange } from '@/lib/time-range'
import {
  checkNumbers,
  defaultLimit,
  maxHeatmapCells,
  numberAggregate,
  seriesColor,
  singleNumber,
  toCategories,
  toHeatmap,
  compactOptions,
  mapRowIndex,
  toMapData,
  visualizationLabels,
  type Categories,
  type Heatmap,
  type HeatmapBucket,
  type MapData,
} from '@/lib/panels'
import { formatValue, toTimeSeries, type TimeSeries } from '@/lib/time-series'
import { useMounted } from '@/lib/use-mounted'
import type { DashboardSearch } from '@/routes/dashboards.$dashboardId'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** One grid row, in px (`auto-rows-[11rem]`), and the gap between rows (`gap-4`). */
const rowHeight = 176
const rowGap = 16
/** Panel padding, header and the chart legend: what a chart's plot area leaves of the panel. */
const chartChrome = 92

const unitMs = { s: 1_000, m: 60_000, h: 3_600_000 } as const

/** `30s` → 30000; undefined for anything else. */
function intervalMs(interval: string | null): number | undefined {
  const match = interval ? /^(\d+)([smh])$/.exec(interval) : null
  return match ? Number(match[1]) * unitMs[match[2] as keyof typeof unitMs] : undefined
}

/** The range in the URL, else the dashboard's default. */
function viewedRange(search: DashboardSearch, fallback: RangePreset | null): TimeRange {
  if (search.from || search.to) return { ...(search.from && { from: search.from }), ...(search.to && { to: search.to }) }
  if (search.range === 'all') return {}
  if (search.range) return { range: search.range }
  return fallback ? { range: fallback } : {}
}

/** Spans `width` of 12 columns from the md breakpoint (full width below), and `height` rows. */
const panelStyle = (panel: Pick<DashboardPanel, 'width' | 'height'>) =>
  ({ '--panel-width': panel.width, gridRow: `span ${panel.height} / span ${panel.height}` }) as CSSProperties

const panelClass = 'col-span-12 flex min-w-0 flex-col gap-2 rounded-md border p-3 md:[grid-column:span_var(--panel-width)/span_var(--panel-width)]'

export function DashboardPage({ id }: { id: number | null }) {
  const { data, error, isPending } = useQuery({ ...dashboardQuery(id ?? 0), enabled: id !== null })
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [editing, setEditing] = useState(false)

  if (id === null || error instanceof NotFoundError) {
    return (
      <div className="flex flex-col gap-2 p-6">
        <h1 className="text-xl font-semibold tracking-tight">Dashboard not found</h1>
        <p className="text-sm text-muted-foreground">
          It may have been deleted.{' '}
          <Link to="/dashboards" className="underline underline-offset-4">
            Back to dashboards
          </Link>
        </p>
      </div>
    )
  }
  if (isPending || !data) {
    return (
      <div className="p-6">
        {error ? (
          <p role="alert" className="text-sm text-destructive">
            Couldn’t load the dashboard. Check that the server is running, then reload.
          </p>
        ) : (
          <p className="text-sm text-muted-foreground">Loading dashboard…</p>
        )}
      </div>
    )
  }
  return editing ? (
    <DashboardEditor dashboard={data} onDone={() => setEditing(false)} />
  ) : (
    <DashboardView dashboard={data} canEdit={canEdit} onEdit={() => setEditing(true)} />
  )
}

function DashboardView({ dashboard, canEdit, onEdit }: { dashboard: Dashboard; canEdit: boolean; onEdit: () => void }) {
  const search = useSearch({ from: '/dashboards/$dashboardId' })
  const navigate = useNavigate({ from: '/dashboards/$dashboardId' })
  const queryClient = useQueryClient()
  const range = useMemo(() => viewedRange(search, dashboard.timeRange), [search, dashboard.timeRange])
  const refreshMs = intervalMs(dashboard.refreshInterval)
  // Signals in the URL (the first maxSelectedSignals) narrow every panel (and the Events pages they open), combined as
  // on Events. Panels wait for the list, so they run once. Ids it lacks still go (the server skips unknown ones); the
  // key carries the listed ones' filters and groups, so editing one reruns the panels.
  const { data: signalList, isPending: signalsPending } = useQuery(signalsQuery)
  const linkedIds = useMemo(() => signalIds(search.signals), [search.signals])
  const selectedIds = useMemo(() => linkedIds.slice(0, maxSelectedSignals), [linkedIds])
  const droppedSignals = linkedIds.length - selectedIds.length
  const signals = useMemo(() => selectSignals(selectedIds, signalList, { keepUnknown: true }), [selectedIds, signalList])
  const signalsReady = selectedIds.length === 0 || !signalsPending
  const variables = dashboard.variables ?? []
  const { states: variableStates, resolved } = useDashboardVariables(variables, search.vars, range, refreshMs)
  const filters = useMemo(() => toFilters(search.filters), [search.filters])
  // Ad-hoc filters narrow event panels; metric panels ignore them, so a dashboard of only those offers none.
  const filtersApply = dashboard.panels.some((p) => !isMetricQuery(p.query))

  const applyRange = (next: TimeRange) =>
    void navigate({
      search: (prev) => ({ ...prev, range: next.range ?? (next.from || next.to ? undefined : 'all'), from: next.from, to: next.to }),
    })
  const applySignals = (ids: number[]) => void navigate({ search: (prev) => ({ ...prev, signals: formatSignalIds(ids) }) })
  const applyVariable = (name: string, values: string[]) => void navigate({ search: (prev) => ({ ...prev, vars: withVariable(prev.vars, name, values) }) })
  const applyFilters = (next: AdHocFilter[]) => void navigate({ search: (prev) => ({ ...prev, filters: toFilterParam(next) }) })
  // Reruns every panel on screen, and the variables' values; a relative range moves to now.
  const refresh = () => {
    void queryClient.refetchQueries({ queryKey: ['variable-options'], type: 'active' })
    void queryClient.refetchQueries({ queryKey: ['query'], type: 'active' })
  }

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <Link to="/dashboards" className="text-sm text-muted-foreground underline-offset-4 hover:underline">
            Dashboards
          </Link>
          <h1 className="truncate text-xl font-semibold tracking-tight">{dashboard.title}</h1>
        </div>
        <div className="flex shrink-0 flex-wrap items-center gap-2">
          {dashboard.refreshInterval && (
            <span className="text-sm text-muted-foreground">Refreshes every {dashboard.refreshInterval}</span>
          )}
          <SignalPicker selected={selectedIds} onChange={applySignals} />
          <TimeRangePicker value={range} onChange={applyRange} />
          <Button variant="outline" size="sm" onClick={refresh}>
            <RefreshCw aria-hidden />
            Refresh
          </Button>
          {canEdit && (
            <Button variant="outline" size="sm" asChild>
              {/* The variables as chosen here; signals and ad-hoc filters aren't part of a report. */}
              <Link
                to="/reports"
                search={{
                  new: 'dashboard',
                  dashboardId: dashboard.id,
                  vars: search.vars,
                  query: undefined,
                  signals: undefined,
                  range: search.range === 'all' ? undefined : search.range,
                }}
              >
                <Mail aria-hidden />
                Schedule report
              </Link>
            </Button>
          )}
          {canEdit && (
            <Button size="sm" onClick={onEdit}>
              <Pencil aria-hidden />
              Edit
            </Button>
          )}
        </div>
      </div>

      {(variableStates.length > 0 || filtersApply) && (
        <div className="flex flex-wrap items-end gap-x-6 gap-y-3">
          <VariableControls states={variableStates} onChange={applyVariable} />
          {filtersApply && <FilterBar filters={filters} onChange={applyFilters} />}
        </div>
      )}

      {droppedSignals > 0 && (
        <p role="status" className="text-sm text-muted-foreground">
          This link selects {selectedIds.length + droppedSignals} signals; only the first {maxSelectedSignals} narrow the panels.
        </p>
      )}

      {dashboard.panels.length === 0 ? (
        <p className="text-sm text-muted-foreground">No panels yet.{canEdit ? ' Choose Edit to add one.' : ''}</p>
      ) : (
        <div className="grid auto-rows-[11rem] grid-cols-12 gap-4">
          {dashboard.panels.map((panel, i) => {
            // Only the variables it names, so choosing another value reruns just the panels that use it.
            const { values, waiting } = valuesFor(panel.query, variables, resolved)
            return (
              <PanelView
                key={i}
                panel={panel}
                range={range}
                signals={signals}
                signalsParam={formatSignalIds(selectedIds)}
                variables={values}
                filters={filters}
                ready={signalsReady && !waiting}
                refreshMs={refreshMs}
              />
            )
          })}
        </div>
      )}
    </div>
  )
}

/**
 * Runs its own query, narrowed by the selected `signals` and ad-hoc `filters`, with the values of the `variables` it
 * names: a failing panel shows its error and the others still load. The title, and a click on the chart, table or
 * value, open the query in Events with the same signals (`signalsParam`), the variables' values and the filters
 * written in (the query as run); the title is the keyboard and screen reader route.
 */
function PanelView({
  panel,
  range,
  signals,
  signalsParam,
  variables,
  filters,
  ready,
  refreshMs,
}: {
  panel: DashboardPanel
  range: TimeRange
  signals: SelectedSignals
  signalsParam: string | undefined
  variables?: VariableValues
  filters: AdHocFilter[]
  ready: boolean
  refreshMs?: number
}) {
  const { data, error, isPending } = useQuery({
    ...aggregateQuery({ query: panel.query, range, signals, variables, filters }),
    enabled: ready,
    refetchInterval: refreshMs ?? false,
  })
  const height = panel.height * rowHeight + (panel.height - 1) * rowGap - chartChrome
  // A metric panel opens in the metrics explorer (signals don't apply to it), any other in Events: not when the user's
  // access policies keep metrics from them (the server refuses the panel's query too).
  const metric = isMetricQuery(panel.query)
  const { data: auth } = useQuery(authStateQuery)
  const refused = metric && !accessAllows(auth, 'metrics')
  // As run: with variables or filters, the server prints the query back with their values written in. Until then (and
  // when it couldn't: a failed query, or one that can't be written out as TQL, such as one too long with its values
  // written in) there is nothing to open, as Events and the metrics explorer refuse {{name}}.
  const bound = variables !== undefined || (!metric && filters.length > 0)
  const query = bound ? data?.query : panel.query
  const events =
    query === undefined || refused
      ? undefined
      : metric
        ? ({ to: '/metrics', search: { query, range: range.range, from: range.from, to: range.to } } as const)
        : ({
            to: '/events',
            search: { filter: query, signals: signalsParam, range: range.range, from: range.from, to: range.to },
          } as const)
  const target = metric ? 'Metrics' : 'Events'
  const unopenable = refused
    ? 'Metrics isn’t available to you'
    : isPending
      ? `Opens in ${target} once the query has run`
      : error
        ? `Can’t open in ${target}: the query failed`
        : `Can’t open in ${target} with these values written into the query`
  const navigate = useNavigate()
  const router = useRouter()
  const openDrill = useOpenDrill()
  // Where the pointer went down: a drag (zooming the chart, selecting text) ends in a click that isn't one.
  const down = useRef<{ x: number; y: number } | null>(null)
  // The result's summary and the Enter hint describe the focusable result.
  const summaryId = useId()
  const hintId = useId()
  // Drilldowns: a click on a group (a point, bar, slice, cell, place or row) opens its events over the bounds the
  // result ran over (the title link keeps the live range) unless it is a time bucket's, with the signals (a metric's
  // series opens in Metrics). Only for the result shown. A count(P) note names only the column the marks draw.
  const drill = useMemo(
    () => (data && !error && !refused ? drillFor(data, metric ? undefined : signalsParam, shownColumn(panel, data)) : undefined),
    [data, error, refused, metric, signalsParam, panel],
  )
  // Whether its groups have links to tab to: a table's rows, a bar or pie's entries (a chart's points and a heatmap's
  // cells are only clicked; a map's summary says whether its largest places are links), for the Enter hint to mention.
  const groupLinks = useMemo(() => Boolean(drill && data && !['chart', 'heatmap', 'map'].includes(shape(panel, data)?.kind ?? 'table')), [drill, data, panel])
  // A single value or gauge shows its first row: a click (or Enter) on it opens that row's events rather than the query.
  const whole = drill && data && (panel.visualization === 'value' || panel.visualization === 'gauge') ? drill(data.rows[0] ?? []) : null

  function open(event: KeyboardEvent | MouseEvent) {
    if (whole) openDrill(whole, event)
    else if (!events) return
    else if (event.metaKey || event.ctrlKey || event.shiftKey) window.open(router.buildLocation(events).href, '_blank', 'noopener')
    else void navigate(events)
  }

  // Enter on the focused result opens it too (the title link is the other keyboard route).
  function openFromKeyboard(event: KeyboardEvent) {
    if (!(whole || events) || event.key !== 'Enter' || event.target !== event.currentTarget) return
    event.preventDefault()
    open(event)
  }

  function openEvents(event: MouseEvent) {
    const start = down.current
    // A group's own drilldown handled it.
    if (!(whole || events) || event.defaultPrevented) return
    if (start && Math.hypot(event.clientX - start.x, event.clientY - start.y) > 4) return
    // Not when selecting text to copy, or clicking something interactive of its own (the chart legend toggles a series).
    if (window.getSelection()?.type === 'Range' || (event.target as Element).closest('a, button, input, select, textarea, .u-legend')) return
    open(event)
  }

  return (
    <section aria-label={panel.title} style={panelStyle(panel)} className={`${panelClass} overflow-hidden`}>
      <div className="flex items-center justify-between gap-2">
        <h2 className="min-w-0 truncate text-sm font-medium">
          {events ? (
            <Link {...events} className="group inline-flex max-w-full items-center gap-1 underline-offset-4 hover:underline" title={`Open in ${target}: ${query}`}>
              <span className="truncate">{panel.title}</span>
              <ArrowUpRight aria-hidden className="size-3.5 shrink-0 text-muted-foreground opacity-0 group-hover:opacity-100 group-focus-visible:opacity-100" />
            </Link>
          ) : (
            <span className="block truncate" title={unopenable}>
              {panel.title}
            </span>
          )}
        </h2>
        <div className="flex shrink-0 items-center gap-1">
          {data && !error && <RollupHint rollup={data.rollup} compact />}
          {/* Only while the panel shows the result it would save (a failed refresh keeps the old data). */}
          {data && !error && data.rows.length > 0 && (
            <ExportMenu
              compact
              label={`Download ${panel.title}`}
              options={aggregateExportOptions}
              onExport={(format) => saveAggregate(data, format, panel.title)}
              note="The panel’s result table, every row."
            />
          )}
        </div>
      </div>
      {/* Focusable, so keyboard users reach each panel's result and hear its summary, and that Enter opens it. */}
      <div
        role="group"
        tabIndex={0}
        aria-label={`${panel.title} (${visualizationLabels[panel.visualization].toLowerCase()})`}
        aria-describedby={`${summaryId} ${hintId}`}
        className={`-m-1 flex min-h-0 flex-1 ${whole || events ? 'cursor-pointer ' : ''}flex-col rounded-sm p-1 outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50`}
        title={whole?.title}
        onMouseDown={(e) => (down.current = { x: e.clientX, y: e.clientY })}
        onClick={openEvents}
        onKeyDown={openFromKeyboard}
      >
        <span id={hintId} className="sr-only">
          {whole
            ? `Press Enter to view its ${metric ? 'series in Metrics' : 'events'}.`
            : events
              ? `Press Enter to open in ${target}.${groupLinks ? ` Its groups link to their ${metric ? 'series in Metrics' : 'events'}.` : ''}`
              : `${unopenable}.`}
        </span>
        {isPending ? (
          <p id={summaryId} className="text-sm text-muted-foreground">
            {ready ? 'Running query…' : 'Waiting for variables…'}
          </p>
        ) : error ? (
          <p id={summaryId} role="alert" className="text-sm text-destructive">
            {error instanceof InvalidFilterError ? error.message : queryErrorMessage(error, 'Couldn’t run the query. Try Refresh.')}
          </p>
        ) : (
          <PanelResult panel={panel} result={data} chartHeight={height} summaryId={summaryId} drill={drill} />
        )}
      </div>
    </section>
  )
}

/** What a panel draws: its visualization's shape of the result, or null when the result doesn't have that shape. */
type Shaped =
  | { kind: 'chart'; series: TimeSeries }
  | { kind: 'categories'; data: Categories }
  | { kind: 'heatmap'; data: Heatmap }
  | { kind: 'map'; data: MapData }
  | null

function shape(panel: DashboardPanel, result: AggregateQueryResult): Shaped {
  switch (panel.visualization) {
    case 'chart': {
      const series = toTimeSeries(result)
      return series && { kind: 'chart', series }
    }
    case 'pie':
    case 'bar': {
      if (result.truncated || result.rows.length === 0) return null
      const data = toCategories(result, panel.options?.limit ?? defaultLimit[panel.visualization])
      // A pie of negative shares means nothing.
      return data && (panel.visualization === 'bar' || data.items.some((c) => c.value > 0)) ? { kind: 'categories', data } : null
    }
    case 'heatmap': {
      const data = toHeatmap(result)
      return data && data !== 'too-large' ? { kind: 'heatmap', data } : null
    }
    case 'map': {
      if (result.truncated) return null
      const data = toMapData(result)
      return data && { kind: 'map', data }
    }
    default:
      return null
  }
}

/**
 * The aggregate column every mark of a panel draws: a single value's (the first aggregate; a gauge's first number
 * one, if any), or a pie, bar, heatmap or map's number aggregate. Undefined for a chart (each line draws its own, see
 * `pickPoint`) and a table (each row shows every column).
 */
function shownColumn(panel: DashboardPanel, result: AggregateQueryResult): number | undefined {
  const first = result.columns.findIndex((c) => c.kind === 'aggregate')
  if (panel.visualization === 'value') return first < 0 ? undefined : first
  if (panel.visualization === 'gauge') return numberAggregate(result) >= 0 ? numberAggregate(result) : first < 0 ? undefined : first
  const kind = shape(panel, result)?.kind
  return kind === 'categories' || kind === 'heatmap' || kind === 'map' ? numberAggregate(result) : undefined
}

/** Why a panel shows a table instead of its visualization. */
function fallbackNote(visualization: PanelVisualization, result: AggregateQueryResult): string {
  if (result.truncated) return `Too many rows to show as a ${visualizationLabels[visualization].toLowerCase()}; showing a table.`
  if (result.rows.length === 0) return 'No groups matched.'
  if (numberAggregate(result) < 0) return 'No number aggregate to show; showing a table.'
  const hasTime = result.columns.some((c) => c.type === 'time')
  if ((visualization === 'chart' || visualization === 'heatmap') && result.columns.filter((c) => c.type === 'time').length > 1)
    return 'More than one time(…) column to place rows by; showing a table.'
  // With its time and keys there, it is two rows for one point or cell: a piped query left a key out (fields) or
  // replaced one (eval), Neon r5, Sol r6.
  const shared = 'Two rows share a time bucket and keys (the query leaves a key out, or replaces one); showing a table.'
  switch (visualization) {
    case 'chart':
      return hasTime ? shared : 'Group by time(…) to chart this; showing a table.'
    case 'pie':
      return hasTime ? 'A pie groups by a category, not time(…); showing a table.' : 'Nothing positive to show as a pie; showing a table.'
    case 'bar':
      return 'Bars group by a category, not time(…); showing a table.'
    case 'heatmap':
      if (toHeatmap(result) === 'too-large')
        return `Too many time buckets × values for a heatmap (over ${maxHeatmapCells.toLocaleString()} cells): use a longer time(…) or wider buckets; showing a table.`
      if (hasTime && result.columns.filter((c) => c.kind === 'group' && c.type !== 'time').length === 1) return shared
      return hasTime
        ? 'Group by time(…) and one other key (a bucket such as Elapsed - Elapsed % 100) for a heatmap; showing a table.'
        : 'Group by time(…) and one other key for a heatmap; showing a table.'
    case 'map':
      return 'Group by a country code (client_geo.country_code), or by latitude and longitude, for a map; showing a table.'
    default:
      return ''
  }
}

const GeoMap = lazy(() => import('@/components/geo-map'))

/**
 * Drilldowns of what a visualization draws: a chart's point (bucket and line), a heatmap's cell (time and row), a map's
 * place (one group's only: a country matched by several is many groups).
 */
function groupDrills(result: AggregateQueryResult, shaped: Shaped, drill: Drill) {
  const timeIndex = result.columns.findIndex((c) => c.type === 'time')
  const keyIndex = result.columns.findIndex((c, i) => c.kind === 'group' && i !== timeIndex)
  // A map's rows, read once into lookups on its first place (a map works out every place's link).
  let rowsAt: ReturnType<typeof mapRowIndex> | undefined
  return {
    point: shaped?.kind === 'chart' ? pickPoint(result, shaped.series, drill) : undefined,
    cell: (time: number, bucket: HeatmapBucket): DrillLink | null => {
      const values: unknown[] = []
      values[timeIndex] = time
      values[keyIndex] = bucket.value
      return drill(values, bucket.label)
    },
    place: (place: MapPlace): DrillLink | 'several' | null => {
      rowsAt ??= mapRowIndex(result)
      const rows = rowsAt(place)
      return rows.length > 1 ? 'several' : rows.length === 1 ? drill(rows[0]) : null
    },
  }
}

/** A chart's lines, named, for screen readers (the drawing itself has no text). */
function chartSummary(series: TimeSeries): string {
  const names = series.series.slice(0, 5).map((s) => s.label)
  const more = series.series.length - names.length
  return `${series.series.length === 1 ? '1 line' : `${series.series.length} lines`}: ${names.join(', ')}${more > 0 ? ` and ${more} more` : ''}.`
}

/**
 * What a panel draws; `summaryId` goes on what summarises it (a visualization's label, or a short text), to describe the
 * panel by. With `drill`, its groups open their events.
 */
function PanelResult({
  panel,
  result,
  chartHeight,
  summaryId,
  drill,
}: {
  panel: DashboardPanel
  result: AggregateQueryResult
  chartHeight: number
  summaryId: string
  drill?: Drill
}) {
  const shaped = useMemo(() => shape(panel, result), [panel, result])
  const open = useOpenDrill()
  const drills = useMemo(() => drill && groupDrills(result, shaped, drill), [result, shaped, drill])
  // Every series' colour when some are chosen, so the others skip the chosen ones.
  const colors = useMemo(
    () =>
      panel.options?.colors?.length && shaped?.kind === 'chart'
        ? shaped.series.series.map((_, i) => seriesColor(panel.options, i))
        : undefined,
    [panel.options, shaped],
  )
  const label = `${visualizationLabels[panel.visualization]}: ${panel.title}`

  if (panel.visualization === 'value' || panel.visualization === 'gauge') {
    const number = singleNumber(result)
    if (panel.visualization === 'gauge' && number)
      return <Gauge value={number.value} name={number.name} options={panel.options} label={label} id={summaryId} />
    const index = result.columns.findIndex((c) => c.kind === 'aggregate')
    const value = index >= 0 ? result.rows[0]?.[index] : undefined
    const text = value === null || value === undefined ? '—' : formatValue(value)
    return (
      <div id={summaryId} className="flex min-h-0 flex-1 flex-col">
        {panel.visualization === 'gauge' && (
          <p className="mb-1 text-xs text-muted-foreground">A gauge needs a number aggregate (select avg(Elapsed)); showing the value.</p>
        )}
        <SingleValue
          value={typeof value === 'number' ? value : null}
          text={text}
          name={index >= 0 ? result.columns[index].name : undefined}
          rows={result.rows.length}
          options={panel.options}
        />
      </div>
    )
  }
  if (shaped?.kind === 'chart')
    return (
      <>
        <Summary id={summaryId} text={`${label}: ${chartSummary(shaped.series)}`} />
        <TimeSeriesChart
          data={shaped.series}
          height={chartHeight}
          label={label}
          colors={colors}
          pickTitle={result.drilldown?.metric != null ? 'Click a point to view its series in Metrics' : undefined}
          onPick={drills?.point && ((index, line, event) => {
            const link = drills.point?.(index, line)
            if (link) open(link, event)
            return Boolean(link)
          })}
          describe={drills?.point && ((index, line) => drills.point?.(index, line)?.title)}
        />
      </>
    )
  if (shaped?.kind === 'categories')
    return panel.visualization === 'pie' ? (
      <PieChart data={shaped.data} options={panel.options} label={label} id={summaryId} drill={drill} />
    ) : (
      <BarChart data={shaped.data} options={panel.options} label={label} id={summaryId} drill={drill} />
    )
  if (shaped?.kind === 'heatmap') return <HeatmapChart data={shaped.data} options={panel.options} label={label} id={summaryId} drill={drills?.cell} />
  if (shaped?.kind === 'map')
    return (
      <Suspense
        fallback={
          <p id={summaryId} className="text-sm text-muted-foreground">
            Loading map…
          </p>
        }
      >
        <GeoMap
          data={shaped.data}
          options={panel.options}
          label={label}
          id={summaryId}
          drill={drills?.place}
          metric={result.drilldown?.metric != null}
        />
      </Suspense>
    )
  const note = panel.visualization === 'table' ? '' : fallbackNote(panel.visualization, result)
  return (
    <>
      {/* Described by why it's a table, or else by its size. */}
      {note ? (
        <p id={summaryId} className="mb-1 text-xs text-muted-foreground">
          {note}
        </p>
      ) : (
        <Summary id={summaryId} text={result.rows.length === 1 ? 'Table, 1 row.' : `Table, ${result.rows.length.toLocaleString()} rows.`} />
      )}
      <ResultTable result={result} label={panel.title} drill={drill} />
    </>
  )
}

type DraftPanel = DashboardPanel & { key: number }

type Draft = Omit<DashboardInput, 'panels' | 'variables'> & { panels: DraftPanel[]; variables: DraftVariable[] }

const newPanel = (key: number): DraftPanel => ({
  key,
  title: 'Events over time',
  query: 'select count(*) group by time(5m)',
  visualization: 'chart',
  width: 6,
  height: 2,
})

/** The item at `index` moved `by` places. */
function moved<T>(items: T[], index: number, by: number): T[] {
  const next = [...items]
  const [item] = next.splice(index, 1)
  next.splice(index + by, 0, item)
  return next
}

/** The query shape each visualization needs, under its settings. */
const visualizationHints: Record<PanelVisualization, string> = {
  chart: 'Group by time(…); each other key and aggregate is a line.',
  table: 'Any aggregate query.',
  value: 'The first aggregate of the first row.',
  pie: 'Group by a category (not time): select count(*) group by @Service.',
  bar: 'Group by a category (not time): select count(*) group by @Service.',
  heatmap: 'Group by time(…) and one bucket: select count(*) group by time(5m), Elapsed - Elapsed % 100.',
  gauge: 'One number: select avg(Elapsed).',
  map: 'Group by client_geo.country_code, or by client_geo.latitude, client_geo.longitude (geoip enrichment).',
}

const widthLabel = (columns: number) => (columns === panelColumns ? 'Full width' : `${columns} of ${panelColumns} columns`)

function validate(draft: Draft): Record<string, string> {
  const errors: Record<string, string> = validateVariables(draft.variables)
  if (!draft.title.trim()) errors.title = 'Enter a title.'
  draft.panels.forEach((panel, i) => {
    if (!panel.title.trim()) errors[`panels[${i}].title`] = 'Enter a title.'
    if (!isAggregateQuery(panel.query) && !isMetricQuery(panel.query))
      errors[`panels[${i}].query`] = 'Enter an aggregate query (select count(*) …) or a metric query (metric rate(…) …).'
    // Half-typed or empty required numbers, which the server would read as none.
    for (const [field, message] of Object.entries(checkNumbers(panel.visualization, panel.options).errors))
      errors[`panels[${i}].options.${field}`] = message
  })
  return errors
}

/** Field errors from a failed save (keys like `panels[0].query`), or `form` with a fallback message. */
function errorsFrom(error: Error): Record<string, string> {
  if (error instanceof ApiError && error.status === 409)
    return { form: 'Someone else saved this dashboard since this edit started. Cancel to load their version, then edit again.' }
  const fieldErrors = error instanceof ApiError ? error.errors : {}
  return Object.keys(fieldErrors).length > 0
    ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
    : { form: (error instanceof ApiError && error.title) || 'Couldn’t save the dashboard. Try again.' }
}

/** Edits title, defaults and panels (add, remove, reorder, resize); saving replaces the dashboard at once. */
function DashboardEditor({ dashboard, onDone }: { dashboard: Dashboard; onDone: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const id = useId()
  const [draft, setDraft] = useState<Draft>(() => ({
    title: dashboard.title,
    timeRange: dashboard.timeRange,
    refreshInterval: dashboard.refreshInterval,
    variables: (dashboard.variables ?? []).map(toDraftVariable),
    panels: dashboard.panels.map((panel, key) => ({ ...panel, key })),
  }))
  const [nextKey, setNextKey] = useState(Math.max(dashboard.panels.length, dashboard.variables?.length ?? 0))
  // The version this edit started from, kept when the dashboard is refetched meanwhile.
  const [version] = useState(dashboard.version)
  const [errors, setErrors] = useState<Record<string, string>>({})

  const save = useMutation({
    // From the version this edit started from: someone else's save in between is refused, not overwritten.
    mutationFn: (input: DashboardInput) => updateDashboard(dashboard.id, { ...input, version }),
    onSuccess: (saved) => {
      queryClient.setQueryData(dashboardQuery(dashboard.id).queryKey, saved)
      void queryClient.invalidateQueries({ queryKey: dashboardsQuery.queryKey, exact: true })
      onDone()
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error))
      // Saved meanwhile: fetch their version, shown on Cancel (the draft is kept).
      if (error instanceof ApiError && error.status === 409)
        void queryClient.invalidateQueries({ queryKey: dashboardQuery(dashboard.id).queryKey, exact: true })
    },
  })
  const remove = useMutation({
    mutationFn: () => deleteDashboard(dashboard.id),
    onSuccess: () => {
      queryClient.removeQueries({ queryKey: dashboardQuery(dashboard.id).queryKey })
      void queryClient.invalidateQueries({ queryKey: dashboardsQuery.queryKey, exact: true })
      // Workspaces drop a deleted dashboard.
      void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
      void navigate({ to: '/dashboards' })
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error))
    },
  })
  const busy = save.isPending || remove.isPending

  const setPanel = (key: number, changes: Partial<DashboardPanel>) =>
    setDraft((d) => ({ ...d, panels: d.panels.map((p) => (p.key === key ? { ...p, ...changes } : p)) }))
  const setVariable = (key: number, changes: Partial<DraftVariable>) =>
    setDraft((d) => ({ ...d, variables: d.variables.map((v) => (v.key === key ? { ...v, ...changes } : v)) }))
  // Errors are keyed by position: drop them when panels move or go.
  const restructure = (change: (d: Draft) => Draft) => {
    setDraft(change)
    setErrors({})
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(draft)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    save.mutate({
      title: draft.title.trim(),
      timeRange: draft.timeRange,
      refreshInterval: draft.refreshInterval,
      variables: draft.variables.map(fromDraftVariable),
      panels: draft.panels.map(({ key: _key, options, ...panel }) => {
        // Only the settings that are set (half-typed numbers the visualization doesn't show dropped); none at all is
        // sent as no options.
        const set = compactOptions(checkNumbers(panel.visualization, options).options)
        return { ...panel, title: panel.title.trim(), query: panel.query.trim(), ...(set && { options: set }) }
      }),
    })
  }

  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[field] ? `${id}-${field}-error` : undefined)

  return (
    <form aria-label={`Edit ${dashboard.title}`} onSubmit={submit} noValidate className="flex flex-col gap-4 p-6">
      <div className="flex flex-wrap items-end gap-4">
        <div className="flex min-w-64 flex-1 flex-col gap-2">
          <Label htmlFor={`${id}-title`}>Dashboard title</Label>
          <Input
            id={`${id}-title`}
            value={draft.title}
            onChange={(e) => setDraft((d) => ({ ...d, title: e.target.value }))}
            autoComplete="off"
            aria-invalid={!!errors.title}
            aria-describedby={describedBy('title')}
          />
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-range`}>Default time range</Label>
          <select
            id={`${id}-range`}
            className={selectClass}
            value={draft.timeRange ?? ''}
            onChange={(e) => setDraft((d) => ({ ...d, timeRange: (e.target.value || null) as RangePreset | null }))}
          >
            <option value="">All time</option>
            {rangePresets.map((p) => (
              <option key={p.key} value={p.key}>
                {p.label}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-refresh`}>Auto-refresh</Label>
          <select
            id={`${id}-refresh`}
            className={selectClass}
            value={draft.refreshInterval ?? ''}
            onChange={(e) => setDraft((d) => ({ ...d, refreshInterval: e.target.value || null }))}
          >
            <option value="">Off</option>
            {refreshIntervals.map((interval) => (
              <option key={interval} value={interval}>
                Every {interval}
              </option>
            ))}
          </select>
        </div>
        <div className="flex gap-2">
          <Button type="submit" disabled={busy}>
            {save.isPending ? 'Saving…' : 'Save'}
          </Button>
          <Button type="button" variant="ghost" onClick={onDone} disabled={busy}>
            Cancel
          </Button>
          <Button
            type="button"
            variant="outline"
            disabled={busy}
            onClick={() => {
              if (window.confirm(`Delete “${dashboard.title}”? This can’t be undone.`)) remove.mutate()
            }}
          >
            <Trash2 aria-hidden />
            Delete dashboard
          </Button>
        </div>
      </div>
      {fieldError('title')}
      {fieldError('timeRange')}
      {fieldError('refreshInterval')}
      {fieldError('variables')}
      {fieldError('panels')}
      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      {Object.keys(errors).length > 0 && !errors.form && (
        <p role="alert" className="text-sm text-destructive">
          Fix the highlighted fields, then save.
        </p>
      )}

      <VariablesEditor
        variables={draft.variables}
        errors={errors}
        onChange={setVariable}
        onAdd={() => {
          restructure((d) => ({ ...d, variables: [...d.variables, newDraftVariable(nextKey, d.variables.map((v) => v.name))] }))
          setNextKey((k) => k + 1)
        }}
        onMove={(index, by) => restructure((d) => ({ ...d, variables: moved(d.variables, index, by) }))}
        onRemove={(key) => restructure((d) => ({ ...d, variables: d.variables.filter((v) => v.key !== key) }))}
      />

      <div className="grid auto-rows-[minmax(11rem,auto)] grid-cols-12 gap-4">
        {draft.panels.map((panel, i) => (
          <PanelEditor
            key={panel.key}
            panel={panel}
            index={i}
            count={draft.panels.length}
            errors={errors}
            onChange={(changes) => setPanel(panel.key, changes)}
            onMove={(by) => restructure((d) => ({ ...d, panels: moved(d.panels, i, by) }))}
            onRemove={() => restructure((d) => ({ ...d, panels: d.panels.filter((p) => p.key !== panel.key) }))}
          />
        ))}
        <button
          type="button"
          onClick={() => {
            restructure((d) => ({ ...d, panels: [...d.panels, newPanel(nextKey)] }))
            setNextKey((k) => k + 1)
          }}
          className={`${panelClass} items-center justify-center border-dashed text-sm text-muted-foreground hover:bg-accent hover:text-accent-foreground`}
          style={panelStyle({ width: 6, height: 1 })}
        >
          <Plus aria-hidden className="size-4" />
          Add panel
        </button>
      </div>
    </form>
  )
}

function PanelEditor({
  panel,
  index,
  count,
  errors,
  onChange,
  onMove,
  onRemove,
}: {
  panel: DraftPanel
  index: number
  count: number
  errors: Record<string, string>
  onChange: (changes: Partial<DashboardPanel>) => void
  onMove: (by: number) => void
  onRemove: () => void
}) {
  const id = useId()
  const n = index + 1
  const key = (field: string) => `panels[${index}].${field}`
  const error = (field: string) =>
    errors[key(field)] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[key(field)]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[key(field)] ? `${id}-${field}-error` : undefined)
  // The server's errors for this panel's options, keyed below `options.` (`limit`, `thresholds[1].value`).
  const optionsKey = key('options.')
  const optionErrors = Object.fromEntries(
    Object.entries(errors).flatMap(([field, message]) => (field.startsWith(optionsKey) ? [[field.slice(optionsKey.length), message]] : [])),
  )
  const select = (field: 'visualization' | 'width' | 'height', label: string, options: ReactNode) => (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={`${id}-${field}`} className="text-xs">
        {label}
      </Label>
      <select
        id={`${id}-${field}`}
        className={selectClass}
        value={panel[field]}
        onChange={(e) =>
          onChange({ [field]: field === 'visualization' ? (e.target.value as PanelVisualization) : Number(e.target.value) })
        }
        aria-describedby={describedBy(field)}
      >
        {options}
      </select>
    </div>
  )

  return (
    <fieldset aria-label={`Panel ${n}`} style={panelStyle(panel)} className={panelClass}>
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs font-medium text-muted-foreground">Panel {n}</span>
        <div className="flex gap-1">
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Move panel ${n} earlier`} disabled={index === 0} onClick={() => onMove(-1)}>
            <ArrowLeft aria-hidden />
          </Button>
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Move panel ${n} later`} disabled={index === count - 1} onClick={() => onMove(1)}>
            <ArrowRight aria-hidden />
          </Button>
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Remove panel ${n}`} onClick={onRemove}>
            <Trash2 aria-hidden />
          </Button>
        </div>
      </div>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor={`${id}-title`} className="text-xs">
          Title
        </Label>
        <Input
          id={`${id}-title`}
          value={panel.title}
          onChange={(e) => onChange({ title: e.target.value })}
          autoComplete="off"
          aria-invalid={!!errors[key('title')]}
          aria-describedby={describedBy('title')}
        />
        {error('title')}
      </div>
      <div className="flex flex-col gap-1.5">
        <span className="text-xs font-medium">Query</span>
        <QueryEditor
          label={`Panel ${n} query`}
          value={panel.query}
          onChange={(query) => onChange({ query })}
          onSubmit={() => undefined}
          error={null}
          describedBy={describedBy('query')}
        />
        {error('query')}
      </div>
      <div className="flex flex-wrap gap-2">
        {select(
          'visualization',
          'Show as',
          panelVisualizations.map((v) => (
            <option key={v} value={v}>
              {visualizationLabels[v]}
            </option>
          )),
        )}
        {select(
          'width',
          'Width',
          Array.from({ length: panelColumns }, (_, i) => i + 1).map((w) => (
            <option key={w} value={w}>
              {widthLabel(w)}
            </option>
          )),
        )}
        {select(
          'height',
          'Height',
          Array.from({ length: panelMaxHeight }, (_, i) => i + 1).map((h) => (
            <option key={h} value={h}>
              {h === 1 ? '1 row' : `${h} rows`}
            </option>
          )),
        )}
      </div>
      {error('visualization')}
      {error('width')}
      {error('height')}
      <p className="text-xs text-muted-foreground">{visualizationHints[panel.visualization]}</p>
      <PanelOptionsEditor
        visualization={panel.visualization}
        options={panel.options}
        onChange={(options) => onChange({ options })}
        errors={optionErrors}
        panel={`Panel ${n}`}
      />
    </fieldset>
  )
}
