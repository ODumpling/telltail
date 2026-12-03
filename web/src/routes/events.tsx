import { createFileRoute } from '@tanstack/react-router'
import { EventsPage } from '@/components/events-page'

export type EventsSearch = { filter?: string }

export const Route = createFileRoute('/events')({
  // `?filter=true` / `?filter=123` arrive as primitives (see searchSerialization); String() restores the text.
  validateSearch: ({ filter }: Record<string, unknown>): EventsSearch =>
    (typeof filter === 'string' && filter.trim()) || typeof filter === 'number' || typeof filter === 'boolean'
      ? { filter: String(filter) }
      : {},
  component: EventsPage,
})
