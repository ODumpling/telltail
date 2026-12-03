import { createFileRoute } from '@tanstack/react-router'
import { EventsPage } from '@/components/events-page'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export type EventsSearch = { filter?: string } & TimeRange

export const Route = createFileRoute('/events')({
  // `?filter=true` / `?filter=123` arrive as primitives (see searchSerialization); String() restores the text.
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): EventsSearch => {
    const { filter } = search
    const { range, from, to } = parseTimeRange(search)
    return {
      filter:
        (typeof filter === 'string' && filter.trim()) || typeof filter === 'number' || typeof filter === 'boolean'
          ? String(filter)
          : undefined,
      range,
      from,
      to,
    }
  },
  component: EventsPage,
})
