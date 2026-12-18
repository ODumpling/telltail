import { createFileRoute } from '@tanstack/react-router'
import { ReportsPage } from '@/components/reports-page'
import { isText, parseVarsParam, type VarsParam } from '@/lib/dashboard-variables'
import { parseSignalsParam } from '@/lib/signals'
import { rangePresets, type RangePreset } from '@/lib/time-range'

/**
 * `new` opens a new report filled in from a link ("Schedule report" on a dashboard or Events): `dashboard` with
 * `dashboardId` and its `vars`, or `query` with the `query` and its `signals` (`1,4`). `range`: the time range it was
 * viewed with, as the report's.
 */
export type ReportsSearch = {
  new?: 'dashboard' | 'query'
  dashboardId?: number
  vars?: VarsParam
  query?: string
  signals?: string
  range?: RangePreset
}

export const Route = createFileRoute('/reports')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ReportsSearch => {
    const id = Number(search.dashboardId)
    const { query } = search
    return {
      new: search.new === 'dashboard' || search.new === 'query' ? search.new : undefined,
      dashboardId: Number.isSafeInteger(id) && id > 0 ? id : undefined,
      vars: parseVarsParam(search.vars),
      // `?query=true` / `?query=123` arrive as primitives (see searchSerialization); String() restores the text.
      query: (typeof query === 'string' && query.trim()) || typeof query === 'number' || typeof query === 'boolean' ? String(query) : undefined,
      signals: parseSignalsParam(search.signals),
      range: isText(search.range) && rangePresets.some((p) => p.key === search.range) ? (search.range as RangePreset) : undefined,
    }
  },
  component: ReportsPage,
})
