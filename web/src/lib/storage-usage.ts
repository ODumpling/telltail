import type { StorageUsageBreakdown, UsageBy, UsageGroup } from '@/lib/api'
import { propertyFilter, type FilterBuiltIn } from '@/lib/property-filter'
import { rangePresets } from '@/lib/time-range'
import type { TimeSeries } from '@/lib/time-series'

/** The ranges the usage breakdown offers: each view is one scan of the range, so no open-ended "all time". */
export const usageRanges = rangePresets.filter((p) => ['1h', '4h', '24h', '7d', '30d'].includes(p.key))

export type UsageRange = (typeof usageRanges)[number]['key']

export const defaultUsageRange: UsageRange = '24h'

export const isUsageRange = (value: unknown): value is UsageRange => usageRanges.some((p) => p.key === value)

/** The groupings the breakdown table offers (the trend is `time`). */
export const usageBreakdowns = [
  { key: 'service', label: 'Service' },
  { key: 'level', label: 'Level' },
  { key: 'eventType', label: 'Event type' },
  { key: 'signal', label: 'Signal' },
] as const satisfies readonly { key: UsageBy; label: string }[]

export type UsageBreakdown = (typeof usageBreakdowns)[number]['key']

export const isUsageBreakdown = (value: unknown): value is UsageBreakdown => usageBreakdowns.some((b) => b.key === value)

/** Settings › Storage search params: the breakdown's range (default 24h), grouping (default service) and sort (default size). */
export type StorageSearch = { range?: UsageRange; by?: UsageBreakdown; sort?: 'events' }

/** Concrete ISO bounds for `range` ending at `now`. */
export function usageBounds(range: UsageRange, now: number) {
  const preset = usageRanges.find((p) => p.key === range)!
  return { from: new Date(now - preset.ms).toISOString(), to: new Date(now).toISOString() }
}

/** Events per bucket over every bucket from the one holding `from` to the last before `to`; buckets without events are 0. */
export function trendSeries(trend: StorageUsageBreakdown): TimeSeries | null {
  const width = trend.bucketMs
  if (!width) return null
  const counts = new Map(trend.groups.map((g) => [Date.parse(String(g.key)), g.events]))
  const times: number[] = []
  for (let t = Math.floor(Date.parse(trend.from) / width) * width; t < Date.parse(trend.to); t += width) times.push(t)
  return { times, hidden: 0, series: [{ label: 'Events', values: times.map((t) => counts.get(t) ?? 0) }] }
}

const builtIns: Partial<Record<UsageBy, FilterBuiltIn>> = { service: 'Service', level: 'Level', eventType: 'EventType' }

/** What a group is called: its key (`(no service)` for none), an event type's template, or a signal's title. */
export function groupName(by: UsageBy, group: UsageGroup): string {
  if (by === 'signal' || by === 'eventType') return group.label ?? String(group.key)
  return group.key === null ? '(no service)' : String(group.key)
}

/** The Events page search that shows a group's events: a filter on its key, or the signal selected. */
export function groupEventsSearch(by: UsageBy, group: UsageGroup): { filter?: string; signals?: string } | null {
  if (by === 'signal') return { signals: String(group.key) }
  const builtIn = builtIns[by]
  const filter = builtIn && propertyFilter({ builtIn }, group.key, 'include')
  return filter ? { filter } : null
}

/** `part` as a percentage of `total`, one decimal (`<0.1%` for a sliver). */
export function formatShare(part: number, total: number): string {
  if (total <= 0) return '0%'
  const percent = (part / total) * 100
  if (percent > 0 && percent < 0.1) return '<0.1%'
  return `${percent.toFixed(1)}%`
}
