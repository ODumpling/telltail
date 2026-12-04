import { createFileRoute } from '@tanstack/react-router'
import { EventsPage } from '@/components/events-page'
import { canonicalEventId } from '@/lib/api'
import { parseSignalsParam } from '@/lib/signals'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

/** `event` is the id of the event open in the details panel; `signals` the selected signal ids (`1,4`). */
export type EventsSearch = { filter?: string; signals?: string; event?: string } & TimeRange

export const Route = createFileRoute('/events/')({
  // `?filter=true` / `?filter=123` arrive as primitives (see searchSerialization); String() restores the text.
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): EventsSearch => {
    const { filter, signals, event } = search
    const { range, from, to } = parseTimeRange(search)
    return {
      filter:
        (typeof filter === 'string' && filter.trim()) || typeof filter === 'number' || typeof filter === 'boolean'
          ? String(filter)
          : undefined,
      signals: parseSignalsParam(signals),
      event: typeof event === 'string' && event ? canonicalEventId(event) : undefined,
      range,
      from,
      to,
    }
  },
  component: EventsPage,
})
