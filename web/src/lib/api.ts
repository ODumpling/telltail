import { queryOptions } from '@tanstack/react-query'

export type ServerVersion = { name: string; version: string; commit: string | null }

/** The session is missing or expired (401); the app sends the user back to sign in. */
export class UnauthorizedError extends Error {}

/** Sent with every state-changing request; the server rejects cookie requests without it (CSRF). */
const csrfHeaders = { 'X-TellTail-Csrf': '1' }

async function getJson<T>(path: string): Promise<T> {
  const response = await fetch(path, { headers: { Accept: 'application/json' } })
  if (response.status === 401) throw new UnauthorizedError(`${path} failed: 401`)
  if (!response.ok) throw new Error(`${path} failed: ${response.status}`)
  return (await response.json()) as T
}

export type AuthUser = { userName: string }

/** `enabled: false` means sign-in is turned off (local dev): no setup, no login. */
export type AuthState = { enabled: boolean; setupRequired: boolean; user: AuthUser | null }

export const authStateQuery = queryOptions({
  queryKey: ['auth'],
  queryFn: () => getJson<AuthState>('/api/auth/state'),
  staleTime: Infinity,
})

export type Credentials = { userName: string; password: string }

/** A rejected setup or login; `errors` holds field messages (setup validation). */
export class AuthError extends Error {
  readonly errors: Record<string, string[]>

  constructor(message: string, errors: Record<string, string[]> = {}) {
    super(message)
    this.errors = errors
  }
}

async function postAuth(path: string, credentials: Credentials): Promise<AuthUser> {
  const response = await fetch(path, {
    method: 'POST',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json', ...csrfHeaders },
    body: JSON.stringify(credentials),
  })
  if (response.ok) return (await response.json()) as AuthUser
  const problem = (await response.json().catch(() => null)) as { title?: string; errors?: Record<string, string[]> } | null
  const message =
    response.status === 429 ? 'Too many attempts. Wait a minute and try again.' : (problem?.title ?? `Request failed (${response.status}).`)
  throw new AuthError(message, problem?.errors)
}

/** First-run setup: creates the admin and signs them in. */
export const setup = (credentials: Credentials) => postAuth('/api/auth/setup', credentials)

export const login = (credentials: Credentials) => postAuth('/api/auth/login', credentials)

export async function logout(): Promise<void> {
  const response = await fetch('/api/auth/logout', { method: 'POST', headers: csrfHeaders })
  if (!response.ok) throw new Error(`Sign out failed (${response.status}).`)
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

/** A TQL filter the server rejected; `position`/`length` locate the problem in the filter text. */
export class InvalidFilterError extends Error {
  readonly position: number
  readonly length: number

  constructor(message: string, position: number, length: number) {
    super(message)
    this.position = position
    this.length = length
  }
}

/** App-wide query retry rule: up to 3 retries, none for a rejected filter or a lost session (re-sending can't help). */
export const shouldRetry = (failures: number, error: Error) =>
  !(error instanceof InvalidFilterError) && !(error instanceof UnauthorizedError) && failures < 3

type InvalidFilterProblem = { errors?: { filter?: string[] }; position?: number; length?: number }

async function searchEvents(limit: number, filter: string): Promise<EventPage> {
  const params = new URLSearchParams({ limit: String(limit) })
  if (filter) params.set('filter', filter)
  const response = await fetch(`/api/events?${params}`, { headers: { Accept: 'application/json' } })
  if (response.status === 401) throw new UnauthorizedError('/api/events failed: 401')
  if (response.status === 400) {
    const problem = (await response.json().catch(() => null)) as InvalidFilterProblem | null
    const message = problem?.errors?.filter?.[0]
    if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
  }
  if (!response.ok) throw new Error(`/api/events failed: ${response.status}`)
  return (await response.json()) as EventPage
}

/** Newest events, optionally narrowed by a TQL `filter`. */
export const eventsQuery = ({ limit = 100, filter = '' }: { limit?: number; filter?: string } = {}) =>
  queryOptions({
    queryKey: ['events', { limit, filter }],
    queryFn: () => searchEvents(limit, filter),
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
    headers: {
      Accept: 'application/json',
      ...csrfHeaders,
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (response.ok) return response
  if (response.status === 401) throw new UnauthorizedError(`${method} ${path} failed: 401`)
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

/** A sealed Parquet segment from the catalog. `path` is relative to the data folder. */
export type Segment = {
  id: string
  path: string
  minTimestamp: string
  maxTimestamp: string
  rows: number
  bytes: number
  services: string[]
  levels: string[]
  sealedAt: string
}

export type StorageUsage = {
  totalRows: number
  totalBytes: number
  hotRows: number
  hotBytes: number
  segmentCount: number
  segmentRows: number
  segmentBytes: number
  /** Newest data first. */
  segments: Segment[]
}

export const storageQuery = queryOptions({
  queryKey: ['admin', 'storage'],
  queryFn: () => getJson<StorageUsage>('/api/admin/storage'),
})
