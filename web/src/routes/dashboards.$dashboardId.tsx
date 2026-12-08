import { createFileRoute } from '@tanstack/react-router'
import { DashboardPage } from '@/components/dashboard-page'
import { parseFiltersParam, parseVarsParam, type FilterParam, type VarsParam } from '@/lib/dashboard-variables'
import { parseSignalsParam } from '@/lib/signals'
import { parseTimeRange, type RangePreset } from '@/lib/time-range'

/**
 * The viewed time range, like Events (`?range=1h` or `?from=&to=`), plus `range=all` for all time. None: the
 * dashboard's saved default. `signals`: selected signal ids (`1,4`) that narrow every panel, as on Events. `vars`: the
 * chosen variable values by name (`[]`: All; none: the default). `filters`: ad-hoc filters as `[property, operator, value]`.
 */
export type DashboardSearch = {
  range?: RangePreset | 'all'
  from?: string
  to?: string
  signals?: string
  vars?: VarsParam
  filters?: FilterParam[]
}

export const Route = createFileRoute('/dashboards/$dashboardId')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): DashboardSearch => {
    const { range, from, to } = parseTimeRange(search)
    return {
      range: range ?? (search.range === 'all' && !from && !to ? 'all' : undefined),
      from,
      to,
      signals: parseSignalsParam(search.signals),
      vars: parseVarsParam(search.vars),
      filters: parseFiltersParam(search.filters),
    }
  },
  component: function DashboardRoute() {
    const { dashboardId } = Route.useParams()
    const id = Number(dashboardId)
    // Keyed so edit state resets when another dashboard opens.
    return <DashboardPage key={dashboardId} id={Number.isSafeInteger(id) && id > 0 ? id : null} />
  },
})
