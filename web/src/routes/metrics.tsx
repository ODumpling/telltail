import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { MetricsPage } from '@/components/metrics-page'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

/** `query`: the metric query shown (the builder's, or one edited by hand); `range`/`from`/`to`: the time range. */
export type MetricsSearch = { query?: string } & TimeRange

export const Route = createFileRoute('/metrics')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): MetricsSearch => {
    const { query } = search
    const { range, from, to } = parseTimeRange(search)
    // No range: the last hour (a rate over all time says little).
    return { query: typeof query === 'string' && query.trim() ? query : undefined, range: range ?? (from || to ? undefined : '1h'), from, to }
  },
  component: () => (
    <AccessGate need="unrestricted">
      <MetricsPage />
    </AccessGate>
  ),
})
