import { queryOptions } from '@tanstack/react-query'

export type ServerVersion = { name: string; version: string; commit: string | null }

async function getJson<T>(path: string): Promise<T> {
  const response = await fetch(path, { headers: { Accept: 'application/json' } })
  if (!response.ok) throw new Error(`${path} failed: ${response.status}`)
  return (await response.json()) as T
}

export const versionQuery = queryOptions({
  queryKey: ['version'],
  queryFn: () => getJson<ServerVersion>('/api/version'),
  staleTime: Infinity,
})

export type LogEvent = {
  id: string
  timestamp: string
  ingestedAt: string
  level: string
  messageTemplate: string
  message: string
  templateHash: number
  exception: string | null
  service: string | null
  environment: string | null
  traceId: string | null
  spanId: string | null
  attributes: Record<string, unknown>
  resource: Record<string, string>
  apiKeyId: number | null
}

export type EventPage = { events: LogEvent[] }

export const newestEventsQuery = (limit = 100) =>
  queryOptions({
    queryKey: ['events', { limit }],
    queryFn: () => getJson<EventPage>(`/api/events?limit=${limit}`),
  })
