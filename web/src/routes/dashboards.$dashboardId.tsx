import { createFileRoute } from '@tanstack/react-router'
import { DashboardPage } from '@/components/dashboard-page'
import { parseTimeRange, type RangePreset } from '@/lib/time-range'

/**
 * The viewed time range, like Events (`?range=1h` or `?from=&to=`), plus `range=all` for all time. None: the
 * dashboard's saved default.
 */
export type DashboardSearch = { range?: RangePreset | 'all'; from?: string; to?: string }

export const Route = createFileRoute('/dashboards/$dashboardId')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): DashboardSearch => {
    const { range, from, to } = parseTimeRange(search)
    return { range: range ?? (search.range === 'all' && !from && !to ? 'all' : undefined), from, to }
  },
  component: function DashboardRoute() {
    const { dashboardId } = Route.useParams()
    const id = Number(dashboardId)
    // Keyed so edit state resets when another dashboard opens.
    return <DashboardPage key={dashboardId} id={Number.isSafeInteger(id) && id > 0 ? id : null} />
  },
})
