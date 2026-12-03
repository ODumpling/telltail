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

export const logLevels = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'] as const

export type ApiKeyPermission = 'ingest' | 'read'

export type ApiKey = {
  id: number
  title: string
  tokenPrefix: string
  minimumLevel: string | null
  appliedProperties: Record<string, string>
  permissions: ApiKeyPermission[]
  createdAt: string
  revokedAt: string | null
}

export type CreateApiKeyRequest = {
  title: string
  minimumLevel: string | null
  appliedProperties: Record<string, string>
  permissions: ApiKeyPermission[]
}

/** The token is only ever returned here, once. */
export type CreatedApiKey = { apiKey: ApiKey; token: string }

/** A failed API call; `errors` holds field validation messages from a 400 response. */
export class ApiError extends Error {
  readonly errors: Record<string, string[]>

  constructor(message: string, errors: Record<string, string[]> = {}) {
    super(message)
    this.errors = errors
  }
}

async function send(method: string, path: string, body?: unknown): Promise<Response> {
  const response = await fetch(path, {
    method,
    headers: { Accept: 'application/json', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (response.ok) return response
  const problem = (await response.json().catch(() => null)) as { errors?: Record<string, string[]> } | null
  throw new ApiError(`${method} ${path} failed: ${response.status}`, problem?.errors)
}

export const apiKeysQuery = queryOptions({
  queryKey: ['apikeys'],
  queryFn: () => getJson<ApiKey[]>('/api/apikeys'),
})

export async function createApiKey(request: CreateApiKeyRequest): Promise<CreatedApiKey> {
  return (await (await send('POST', '/api/apikeys', request)).json()) as CreatedApiKey
}

export async function revokeApiKey(id: number): Promise<void> {
  await send('DELETE', `/api/apikeys/${id}`)
}
