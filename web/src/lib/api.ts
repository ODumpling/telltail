import { infiniteQueryOptions, keepPreviousData, queryOptions } from '@tanstack/react-query'
import { bucketCount, bucketFor, extentBucket, histogramExtent, histogramQuery, maxBuckets, toHistogram, type Histogram } from '@/lib/histogram'
import { isRawJson, parseJson, type RawJson } from '@/lib/json'
import type { RateChangeResult, TimeWindow } from '@/lib/rate-change'
import { resolveTimeRange, type RangePreset, type TimeRange } from '@/lib/time-range'

export type ServerVersion = { name: string; version: string; commit: string | null }

/** The session is missing or expired (401); the app sends the user back to sign in. */
export class UnauthorizedError extends Error {}

/** The user's role no longer allows this (403); the app re-reads the session so the UI matches the new role. */
export class ForbiddenError extends Error {}

/** The resource doesn't exist (404). */
export class NotFoundError extends Error {}

/**
 * The server stopped or refused a query to protect itself: it ran past the timeout (503 `query_timeout`), its time
 * range is too wide (400 `range_too_large`) or its selected signals are too large to run with the filter (400
 * `signals_too_large`). The message is the server's, saying what to change.
 */
export class QueryLimitError extends Error {
  readonly code: string

  constructor(message: string, code: string) {
    super(message)
    this.code = code
  }
}

/** The {@link QueryLimitError} a failed response carries, if any (the body stays readable). */
async function queryLimitError(response: Response): Promise<QueryLimitError | null> {
  if (response.status !== 400 && response.status !== 503) return null
  const problem = (await response.clone().json().catch(() => null)) as { code?: string; detail?: string } | null
  return problem?.code === 'query_timeout' ||
    problem?.code === 'range_too_large' ||
    problem?.code === 'signals_too_large' ||
    problem?.code === 'busy'
    ? new QueryLimitError(problem.detail ?? 'The server stopped the query.', problem.code)
    : null
}

/** What to show for a failed query: the server's reason when it hit a limit, else `fallback`. */
export const queryErrorMessage = (error: Error | null, fallback: string) => (error instanceof QueryLimitError ? error.message : fallback)

/** Sent with every state-changing request; the server rejects cookie requests without it (CSRF). */
const csrfHeaders = { 'X-TellTail-Csrf': '1' }

/** GET returning the response body as text; throws the typed errors below for failures. */
async function getText(path: string, signal?: AbortSignal): Promise<string> {
  const response = await fetch(path, { headers: { Accept: 'application/json' }, signal })
  if (response.status === 401) throw new UnauthorizedError(`${path} failed: 401`)
  if (response.status === 403) throw new ForbiddenError(`${path} failed: 403`)
  if (response.status === 404) throw new NotFoundError(`${path} failed: 404`)
  const limited = await queryLimitError(response)
  if (limited) throw limited
  if (!response.ok) throw new Error(`${path} failed: ${response.status}`)
  return await response.text()
}

const getJson = async <T,>(path: string): Promise<T> => JSON.parse(await getText(path)) as T

export type Role = 'Admin' | 'Editor' | 'Viewer'

/** Highest first. */
export const roles: readonly Role[] = ['Admin', 'Editor', 'Viewer']

/**
 * What access policies (#181) take away from the signed-in user: `null` when none apply. `filtersRows`: they read only
 * some events and spans; `hidden`: attribute names (as TQL writes them) kept from them; `refused`: the reads they are
 * refused, worked out by the server; `problem`: a policy can't be applied, so they read nothing.
 */
export type UserAccess = { policies: string[]; filtersRows: boolean; hidden: string[]; refused: NamedRead[]; problem: string | null }

/**
 * The reads an access policy may refuse: error groups, the service map, service performance, profiles, HTTP checks, the
 * storage overview and metrics.
 */
export type NamedRead = 'errors' | 'serviceMap' | 'servicePerformance' | 'profiles' | 'httpChecks' | 'storage' | 'metrics'

export type AuthUser = { userName: string; role: Role | null; access?: UserAccess | null }

/**
 * `enabled: false` means sign-in is turned off (local dev): no setup, no login. `oidc` and `saml` are set when that
 * single sign-on is configured, `ldap` when directory accounts sign in with the user name and password form, `windows`
 * when Windows integrated sign-in is (`autoSignIn`: the login page tries it on its own, once).
 */
export type AuthState = {
  enabled: boolean
  setupRequired: boolean
  user: AuthUser | null
  oidc?: { displayName: string } | null
  ldap?: { displayName: string } | null
  saml?: { displayName: string } | null
  windows?: { displayName: string; autoSignIn: boolean } | null
  /** Set on the super-admins' console (`admin.<base domain>`, `Tenants:Enabled`), and nowhere else. */
  console?: ConsoleState | null
}

/**
 * The console's sign-in: `user`, the super-admin signed in; `baseDomain`, which tenants' host names end with;
 * `noSuperAdmins`, nobody can sign in yet (the first one is added on the server); `sso`, the console's own ways of single
 * sign-on that are set up (OIDC, then SAML), each a button, null without; `requireTwoFactor`, super-admins with a password must sign in
 * with two factors.
 */
export type ConsoleState = {
  user: ConsoleUser | null
  baseDomain: string
  noSuperAdmins: boolean
  sso?: ConsoleSso[] | null
  requireTwoFactor?: boolean
}

/** A way of the console's single sign-on: "Sign in with `displayName`" starts at `loginUrl`. */
export type ConsoleSso = { displayName: string; loginUrl: string }

/**
 * A signed-in super-admin. `external`: with single sign-on (OIDC or SAML), so without a password, access tokens or the
 * console's two-factor sign-in. `twoFactor`: signs in with a code of an authenticator app too.
 * `twoFactorSetupRequired`: must set that up before anything else (`Tenants:Console:RequireTwoFactor`).
 */
export type ConsoleUser = { userName: string; external?: boolean; twoFactor?: boolean; twoFactorSetupRequired?: boolean }

/** Starts the console's single sign-on (a full-page navigation); comes back to `returnUrl`, one of its pages. */
export function consoleSsoHref(sso: Pick<ConsoleSso, 'loginUrl'>, returnUrl: string): string {
  return `${sso.loginUrl}?returnUrl=${encodeURIComponent(returnUrl)}`
}

/** Starts single sign-on (a full-page navigation); comes back to `redirect` (a same-app path) once signed in. */
export function oidcLoginHref(redirect?: string): string {
  return `/api/auth/oidc/login?redirect=${encodeURIComponent(redirect ?? '/events')}`
}

/** Starts SAML sign-in (a full-page navigation), like {@link oidcLoginHref}. */
export function samlLoginHref(redirect?: string): string {
  return `/api/auth/saml/login?redirect=${encodeURIComponent(redirect ?? '/events')}`
}

/** Starts Windows integrated sign-in (a full-page navigation), like {@link oidcLoginHref}. */
export function windowsLoginHref(redirect?: string): string {
  return `/api/auth/windows/login?redirect=${encodeURIComponent(redirect ?? '/events')}`
}

export const authStateQuery = queryOptions({
  queryKey: ['auth'],
  queryFn: () => getJson<AuthState>('/api/auth/state'),
  staleTime: Infinity,
})

export type Credentials = { userName: string; password: string }

/** A rejected setup or login (HTTP `status`); `errors` holds field messages (setup validation). */
export class AuthError extends Error {
  readonly status: number
  readonly errors: Record<string, string[]>

  constructor(message: string, status: number, errors: Record<string, string[]> = {}) {
    super(message)
    this.status = status
    this.errors = errors
  }
}

async function postAuth<T = AuthUser>(path: string, body: object): Promise<T> {
  const response = await fetch(path, {
    method: 'POST',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json', ...csrfHeaders },
    body: JSON.stringify(body),
  })
  if (response.ok) return (await response.json()) as T
  const problem = (await response.json().catch(() => null)) as { title?: string; errors?: Record<string, string[]> } | null
  const message =
    response.status === 429 ? 'Too many attempts. Wait a minute and try again.' : (problem?.title ?? `Request failed (${response.status}).`)
  throw new AuthError(message, response.status, problem?.errors)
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
  /** The error group fingerprint (`@ErrorGroup`); null without an exception, or stored before error grouping. */
  errorGroup?: string | null
  /** The log pattern key (`@Pattern`); null or missing for events stored before patterns. */
  pattern?: string | null
}

/**
 * `next` is the cursor for the following page; null when there is none. Ordered by relevance (one page, no `next`):
 * `ranked` is how many matching events were ranked, `truncated` true when more may match than were.
 */
export type EventPage = { events: LogEvent[]; next: string | null; ranked?: number; truncated?: boolean }

/** Most events the server ranks by relevance: the newest that match (`EventEndpoints.RelevanceCandidates`). */
export const relevanceCandidates = 10_000

/**
 * Whether a filter has a word search (`property search '...'`, outside strings and quoted names), which
 * `order=relevance` ranks events by.
 */
export const hasWordSearch = (query: string) =>
  /(?<![\p{L}\p{N}_.@`$])search\s*''/iu.test(
    // Each string as '' (a value), each quoted name as a space, read left to right as the server's lexer reads them.
    query.replace(/'(?:[^']|'')*'|"(?:[^"]|"")*"|`(?:[^`]|``)*`/g, (quoted) => (quoted.startsWith('`') ? ' ' : "''")),
  )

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

/** App-wide query retry rule: up to 3 retries, none for a rejected filter or query, a lost session or a 404 (re-sending can't help). */
export const shouldRetry = (failures: number, error: Error) =>
  !(error instanceof InvalidFilterError) &&
  !(error instanceof QueryLimitError) &&
  !(error instanceof UnauthorizedError) &&
  !(error instanceof ForbiddenError) &&
  !(error instanceof NotFoundError) &&
  failures < 3

type InvalidFilterProblem = { errors?: { filter?: string[] }; position?: number; length?: number }

export const eventsPageSize = 500

/** `signals`: saved signal ids whose filters the server ANDs with `filter`; `relevance`: best matches first, in one page. */
type EventsRequest = { filter: string; signals?: number[]; from?: string; to?: string; after?: string; relevance?: boolean }

async function searchEvents({ filter, signals, from, to, after, relevance }: EventsRequest): Promise<EventPage> {
  const params = new URLSearchParams({ limit: String(eventsPageSize) })
  if (filter) params.set('filter', filter)
  if (relevance) params.set('order', 'relevance')
  if (signals?.length) params.set('signals', signals.join(','))
  if (from) params.set('from', from)
  if (to) params.set('to', to)
  if (after) params.set('after', after)
  const response = await fetch(`/api/events?${params}`, { headers: { Accept: 'application/json' } })
  if (response.status === 401) throw new UnauthorizedError('/api/events failed: 401')
  const limited = await queryLimitError(response)
  if (limited) throw limited
  if (response.status === 400) {
    const problem = (await response.json().catch(() => null)) as InvalidFilterProblem | null
    const message = problem?.errors?.filter?.[0]
    if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
  }
  if (!response.ok) throw new Error(`/api/events failed: ${response.status}`)
  return parseJson<EventPage>(await response.text())
}

export type EventExportFormat = 'csv' | 'json' | 'clef'

/** An export the server refused or cut short; the message says what to change. */
export class ExportError extends Error {}

/**
 * Downloads `GET /api/events/export` (streamed by the server, newest first, at most `Query:MaxRows` events) for the
 * filter, signals and concrete bounds. Fails like a search: {@link InvalidFilterError}, {@link QueryLimitError}, or a
 * plain error when the server cut the download short (a timeout after the first page).
 */
export async function exportEvents({
  format,
  filter,
  signals,
  from,
  to,
}: Omit<EventsRequest, 'after'> & { format: EventExportFormat }): Promise<{ blob: Blob; fileName: string }> {
  const params = new URLSearchParams({ format })
  if (filter) params.set('filter', filter)
  if (signals?.length) params.set('signals', signals.join(','))
  if (from) params.set('from', from)
  if (to) params.set('to', to)
  const response = await fetch(`/api/events/export?${params}`)
  if (response.status === 401) throw new UnauthorizedError('/api/events/export failed: 401')
  if (response.status === 403) throw new ForbiddenError('/api/events/export failed: 403')
  const limited = await queryLimitError(response)
  if (limited) throw limited
  if (response.status === 400) {
    const problem = (await response.json().catch(() => null)) as (InvalidFilterProblem & { errors?: Record<string, string[]> }) | null
    const message = problem?.errors?.filter?.[0]
    if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
    const other = Object.values(problem?.errors ?? {})[0]?.[0]
    if (other) throw new ExportError(other)
  }
  if (!response.ok) throw new Error(`/api/events/export failed: ${response.status}`)
  const fileName = /filename="?([^";]+)"?/.exec(response.headers.get('Content-Disposition') ?? '')?.[1] ?? `telltail-events.${format}`
  try {
    return { blob: await response.blob(), fileName }
  } catch {
    throw new ExportError('The download was cut short, usually by the query timeout. Narrow the time range or the filter, then try again.')
  }
}

/** A loaded page plus the concrete bounds it was searched with. */
type EventsPageResult = EventPage & { from?: string; to?: string }

/**
 * Newest-first events, optionally narrowed by a TQL `filter` and a time range, one keyset page at a time.
 * A relative range is resolved once, by the first page, and later pages reuse those bounds, so scrolling
 * never shifts. Not refetched in place (a refetch would re-run every page): reset it to reload. With `relevance`,
 * the best matches of the filter's word searches first, in one page.
 */
export const eventsInfiniteQuery = ({
  filter = '',
  range = {},
  signals = noSignals,
  relevance = false,
}: { filter?: string; range?: TimeRange; signals?: SelectedSignals; relevance?: boolean } = {}) =>
  infiniteQueryOptions({
    queryKey: ['events', { filter, ...range, ...(signals.ids.length > 0 && { signals: signals.key }), ...(relevance && { relevance }) }],
    initialPageParam: null as EventsRequest | null,
    queryFn: async ({ pageParam }): Promise<EventsPageResult> => {
      const request = pageParam ?? { filter, signals: signals.ids, ...resolveTimeRange(range), relevance }
      return { ...(await searchEvents(request)), from: request.from, to: request.to }
    },
    getNextPageParam: (last): EventsRequest | undefined =>
      last.next ? { filter, signals: signals.ids, from: last.from, to: last.to, after: last.next } : undefined,
    staleTime: Infinity,
    gcTime: 0,
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })

/** The first page (newest first) of events matching `filter` between two ISO instants; `next` set means there are more. */
export const eventsPageQuery = ({ filter, from, to }: { filter: string; from: string; to: string }) =>
  queryOptions({
    queryKey: ['events', 'page', { filter, from, to }],
    queryFn: () => searchEvents({ filter, from, to }),
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })

/**
 * One log pattern of `GET /api/events/patterns`. `key` is null for events stored before patterns, which group by
 * `eventType`. `text` is the message template (`templated`) or the message with what varies masked (`<n>`, `<ip>`, ...);
 * `filter` is the TQL that finds its events; `trend` counts them per bucket of {@link EventPatterns.times}.
 */
export type EventPattern = {
  key: string | null
  eventType: number | null
  text: string
  templated: boolean
  count: number
  sample: string
  filter: string
  trend: number[] | null
}

/**
 * The patterns of the events a search finds, the most events first; `truncated` when `groups` has more than listed;
 * `trendsOmitted` when they are listed without trends (`Query:MaxRows` can't hold them).
 */
export type EventPatterns = {
  total: number
  groups: number
  truncated: boolean
  from: string | null
  to: string
  bucket: string | null
  times: string[]
  patterns: EventPattern[]
  trendsOmitted: boolean
}

/** Patterns listed by the events page (the server's default; at most 200). */
export const patternsLimit = 50

/**
 * The log patterns of the events matching `filter` and the signals in the time range (a relative range is resolved
 * when it runs). Fails like a search: {@link InvalidFilterError}, {@link QueryLimitError}. Reset it to rerun.
 */
export const patternsQuery = ({
  filter = '',
  range = {},
  signals = noSignals,
}: { filter?: string; range?: TimeRange; signals?: SelectedSignals } = {}) =>
  queryOptions({
    queryKey: ['patterns', { filter, ...range, ...(signals.ids.length > 0 && { signals: signals.key }) }],
    queryFn: async (): Promise<EventPatterns> => {
      const { from, to } = resolveTimeRange(range)
      const params = new URLSearchParams({ limit: String(patternsLimit) })
      if (filter) params.set('filter', filter)
      if (signals.ids.length) params.set('signals', signals.ids.join(','))
      if (from) params.set('from', from)
      if (to) params.set('to', to)
      const response = await fetch(`/api/events/patterns?${params}`, { headers: { Accept: 'application/json' } })
      if (response.status === 401) throw new UnauthorizedError('/api/events/patterns failed: 401')
      if (response.status === 403) throw new ForbiddenError('/api/events/patterns failed: 403')
      const limited = await queryLimitError(response)
      if (limited) throw limited
      if (response.status === 400) {
        const problem = (await response.json().catch(() => null)) as InvalidFilterProblem | null
        const message = problem?.errors?.filter?.[0]
        if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
      }
      if (!response.ok) throw new Error(`/api/events/patterns failed: ${response.status}`)
      return (await response.json()) as EventPatterns
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/** An event plus the server's JSON for it, copied as is. */
export type EventDetail = { event: LogEvent; json?: string }

/** One event by id (hot or sealed); fails with {@link NotFoundError} when it isn't stored (or was deleted). */
export const eventQuery = (id: string) =>
  queryOptions({
    queryKey: ['event', id],
    queryFn: async (): Promise<EventDetail> => {
      const json = await getText(`/api/events/${encodeURIComponent(id)}`)
      return { event: parseJson<LogEvent>(json), json }
    },
    staleTime: Infinity,
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })

/** What surrounding events can be narrowed to: the event's service, all its resource attributes, or its trace. */
export type ContextNarrowing = 'service' | 'resource' | 'trace'

export const contextNarrowings: readonly ContextNarrowing[] = ['service', 'resource', 'trace']

/** Most resource attributes the server narrows on (one comparison each). */
export const maxContextResourceAttributes = 64

/** Whether `event` has what `narrowing` matches on (the server refuses it otherwise). */
export const canNarrowContext = (event: LogEvent, narrowing: ContextNarrowing) =>
  narrowing === 'service'
    ? Boolean(event.service)
    : narrowing === 'resource'
      ? Object.keys(event.resource).length > 0 && Object.keys(event.resource).length <= maxContextResourceAttributes
      : Boolean(event.traceId)

/**
 * An event and its neighbours by timestamp, nearest first: `older` newest first, `newer` oldest first. A side is null
 * when the page didn't ask for it. The sides stay within `from` (inclusive) and `to` (exclusive).
 */
export type EventContext = { event: LogEvent; older: EventPage | null; newer: EventPage | null; from: string; to: string }

export const contextPageSize = 25

type ContextPageParam = { direction: 'older' | 'newer'; after: string } | null

async function fetchEventContext(id: string, same: readonly ContextNarrowing[], page: ContextPageParam): Promise<EventContext> {
  const params = new URLSearchParams({ limit: String(contextPageSize) })
  if (same.length) params.set('same', same.join(','))
  if (page) {
    params.set('direction', page.direction)
    params.set('after', page.after)
  }
  const path = `/api/events/${encodeURIComponent(id)}/context`
  const response = await fetch(`${path}?${params}`, { headers: { Accept: 'application/json' } })
  if (response.status === 401) throw new UnauthorizedError(`${path} failed: 401`)
  if (response.status === 403) throw new ForbiddenError(`${path} failed: 403`)
  if (response.status === 404) throw new NotFoundError(`${path} failed: 404`)
  const limited = await queryLimitError(response)
  if (limited) throw limited
  if (response.status === 400) {
    const problem = (await response.json().catch(() => null)) as { title?: string; errors?: Record<string, string[]> } | null
    throw new ApiError(`${path} failed: 400`, problem?.errors, problem?.title)
  }
  if (!response.ok) throw new Error(`${path} failed: ${response.status}`)
  return parseJson<EventContext>(await response.text())
}

/**
 * The events around one event, whatever the search filter: the first page holds both sides; later pages extend one
 * side each, older ones as next pages and newer ones as previous pages. `same` narrows both sides. Never refetch it in
 * place (it would re-run pages only forward from the first, dropping the rest): reset it to reload.
 */
export const eventContextQuery = (id: string, same: readonly ContextNarrowing[]) =>
  infiniteQueryOptions({
    queryKey: ['event-context', id, same.join(',')],
    initialPageParam: null as ContextPageParam,
    queryFn: ({ pageParam }) => fetchEventContext(id, same, pageParam),
    // Previous pages are prepended and next pages appended, so the first page is the newest side's farthest and the
    // last the oldest side's farthest.
    getNextPageParam: (last): ContextPageParam | undefined =>
      last.older?.next ? { direction: 'older', after: last.older.next } : undefined,
    getPreviousPageParam: (first): ContextPageParam | undefined =>
      first.newer?.next ? { direction: 'newer', after: first.newer.next } : undefined,
    staleTime: Infinity,
    gcTime: 0,
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })

export type ColumnType = 'time' | 'string' | 'number' | 'json'

/**
 * A result column: a `group by` key or an aggregate, named by its TQL text (`time(5m)`, `count(*)`). `of`, for a piped
 * query's column of a stats key or aggregate named otherwise (`count(*) as n`), is that key's or aggregate's text.
 */
export type ResultColumn = { name: string; type: ColumnType; kind: 'group' | 'aggregate'; of?: string }

/** What a result column holds, as TQL: its key's or aggregate's text, even when `as` named it otherwise. */
export const columnText = (column: ResultColumn) => column.of ?? column.name

/**
 * An aggregate query's result: group keys then aggregates, one row (values in column order) per group.
 * `time` values are ISO instants, `json` values any JSON value; missing values are null.
 */
export type AggregateResult = {
  columns: ResultColumn[]
  rows: unknown[][]
  truncated: boolean
  /** With dashboard variables or ad-hoc filters: the query as run, printed back as TQL (their values written in). */
  query?: string
  /** How a row opens what it counts (see `drillDown`); missing when its rows can't be opened. */
  drilldown?: Drilldown
  /** The rollup whose buckets answered for part of the range (the rest from the events); missing when read from the events alone. */
  rollup?: RollupUse
}

/**
 * The server's `Drilldown`: a row opens `where and key = value ...` (each `keys[i]` the TQL its column's value is
 * compared with; null for the time bucket, aggregates and keys no comparison stands for; `nulls[i]`, where set, the
 * filter for its group of no value instead of `key = null`), over its time bucket (`bucket` ms wide). A metric
 * query's row opens `metric where ... group by groupBy` in the metrics explorer.
 */
export type Drilldown = {
  where: string | null
  keys: (string | null)[]
  nulls?: (string | null)[]
  /** Per column, a key left out (`keys[i]` null) for using a computed field defined with now(), which would be read again. */
  readsNow?: boolean[]
  bucket: number | null
  metric?: string
  groupBy?: string
  /** The instant the query ran (ISO, UTC, whole milliseconds): the end of a range without one (all time, or only a start). */
  now?: string
  /**
   * The range the result ran over (ISO): `from` as given (left out for none), `to` as given or else `now` (or `from`,
   * when that is later); `to` left out when the request asked for an open end (`openEnd`).
   */
  from?: string
  to?: string
  /** The selected signals are written into `where` (they use now()): the row opens without them. */
  signalsInWhere?: boolean
}

/**
 * A piped query (`filter | stage | ...`) has a `|` outside strings, quoted names (a quote that isn't closed runs to the
 * end) and parentheses (a joined query's are its own). The server's `TqlParser.IsPipeline` takes any `|`: they differ
 * only for text that is no query either way.
 */
export const isPipelineQuery = (text: string) => {
  let depth = 0
  for (const c of text.replace(/'(?:[^']|'')*(?:'|$)|"(?:[^"]|"")*(?:"|$)|`(?:[^`]|``)*(?:`|$)/g, ' ')) {
    if (c === '(') depth++
    else if (c === ')') depth = Math.max(0, depth - 1)
    else if (c === '|' && depth === 0) return true
  }
  return false
}

/**
 * Whether the query returns a table (runs with `POST /api/query`), as the server decides: a piped query, or `select`
 * followed by a name other than `like`/`ci_contains`/`matches`/`search`/`in`/`not` (so `select = 1` and
 * `select like 'x'` stay filters on an attribute called select).
 */
export const isAggregateQuery = (text: string) =>
  isPipelineQuery(text) || /^\s*select(?![\p{L}\p{N}_.])\s*(?!(?:like|ci_contains|matches|search|in|not)(?![\p{L}\p{N}_.]))[@\p{L}_]/iu.test(text)

/** Same rule as the server: `metric`, a function name and `(` (so `metric = 1` stays a filter on an attribute called metric). */
export const isMetricQuery = (text: string) => /^\s*metric\s+[\p{L}_][\p{L}\p{N}_]*\s*\(/iu.test(text)

/** Server maximum (`EventAggregation.MaxLimit`; `Query:MaxRows` may lower it). */
export const aggregateRowLimit = 10_000

/**
 * A loaded aggregate result plus the concrete bounds it ran over, whether the query set the row order (`order by`),
 * and whether it may leave out groups that have events (`having` or `limit`).
 */
export type AggregateQueryResult = AggregateResult & { from?: string; to?: string; ordered?: boolean; partial?: boolean }

/** The query without its strings and quoted names (a quote inside one is doubled, as the server's lexer reads them). */
export const unquoted = (query: string) => query.replace(/'(?:[^']|'')*'|"(?:[^"]|"")*"|`(?:[^`]|``)*`/g, ' ')

/**
 * A piped query's stages, each its text after its `|` (outside strings, quoted names and parentheses: a joined query's
 * stages are its own, not the query's).
 */
function stageTexts(query: string): string[] {
  const text = unquoted(query)
  const stages: string[] = []
  let depth = 0
  let start = -1
  for (let i = 0; i < text.length; i++) {
    const c = text[i]
    if (c === '(') depth++
    else if (c === ')') depth = Math.max(0, depth - 1)
    else if (c === '|' && depth === 0) {
      if (start >= 0) stages.push(text.slice(start, i))
      start = i + 1
    }
  }
  if (start >= 0) stages.push(text.slice(start))
  return stages
}

/** A stage's keyword (lower case), from its text. */
const keywordOf = (stage: string) => /^\s*([\p{L}_]+)/u.exec(stage)?.[1].toLowerCase()

/** A piped query's stages, by their keywords (lower case), in order. */
const stagesOf = (query: string) => stageTexts(query).map(keywordOf)

/**
 * Whether an aggregate query has `order by` (outside strings and quoted names), or a piped one a `sort` stage that orders
 * its result: after its last `stats` (one before it sorts the rows that `stats` groups, not the result).
 */
export const hasOrderBy = (query: string) => {
  if (!isPipelineQuery(query)) return /(?<![\p{L}\p{N}_.@`])order\s+by(?![\p{L}\p{N}_.])/iu.test(unquoted(query))
  const stages = stagesOf(query)
  return stages.slice(stages.lastIndexOf('stats') + 1).includes('sort')
}

/**
 * Whether an aggregate query has `having` or `limit` (outside strings and quoted names), or a piped query a `limit`
 * stage or a `where` after its `stats`, which drop groups. `having` is the clause unless what follows makes it an
 * attribute's name (an operator, a comma, `and`, `in`, `asc`, ... or the end); a false positive only shows empty chart
 * buckets as gaps. `limit` is the clause when a number follows.
 */
export const dropsGroups = (query: string) => (isPipelineQuery(query) ? pipelineDropsRows(query) : selectDropsGroups(query))

/** A piped query's `limit` stage, or `where` or `join inner` after its `stats`, drops rows. */
function pipelineDropsRows(query: string) {
  const texts = stageTexts(query)
  const stages = texts.map(keywordOf)
  const stats = stages.indexOf('stats')
  const after = stats >= 0 ? texts.slice(stats + 1) : []
  return stages.includes('limit') || after.some((stage) => keywordOf(stage) === 'where' || /^\s*join\s+inner(?![\p{L}\p{N}_.])/iu.test(stage))
}

const selectDropsGroups = (query: string) =>
  /(?<![\p{L}\p{N}_.@`])(?:having(?![\p{L}\p{N}_.@`])(?!\s*(?:(?:and|or|asc|desc|in|like|ci_contains|matches|search|not\s+in)(?![\p{L}\p{N}_.])|[=<>!,)+*/%[]|$))|limit\s+\d)/iu.test(
    unquoted(query),
  )

type InvalidQueryProblem = { errors?: Record<string, string[] | undefined>; position?: number; length?: number }

/**
 * A dashboard's variable values for a query: name → values, null for All (`{{name}}` in the query; see
 * `QueryVariables` on the server).
 */
export type VariableValues = Record<string, string[] | null>

/** Operators of an ad-hoc filter, as TQL writes them (the server's `TqlParser.FilterOperators`). */
export const filterOperators = ['=', '!=', '<', '<=', '>', '>=', 'like', 'ci_contains', 'matches', 'search'] as const

export type FilterOperator = (typeof filterOperators)[number]

/** A dashboard's ad-hoc filter: `property operator value`, ANDed with every event panel's `where` (the value bound, never parsed). */
export type AdHocFilter = { property: string; operator: FilterOperator; value: string }

/**
 * Runs a TQL `select` (or a `metric` query, which signals and ad-hoc filters don't narrow) over the time range (a
 * relative range is resolved when it runs), with a dashboard's `variables` and `filters` when given. Reset it to rerun.
 */
export const aggregateQuery = ({
  query,
  range = {},
  signals: selected = noSignals,
  variables,
  filters: givenFilters = [],
}: {
  query: string
  range?: TimeRange
  signals?: SelectedSignals
  variables?: VariableValues
  filters?: AdHocFilter[]
}) => {
  const metric = isMetricQuery(query)
  const signals = metric ? noSignals : selected
  const filters = metric ? [] : givenFilters
  return queryOptions({
    queryKey: [
      'query',
      {
        query,
        ...range,
        ...(signals.ids.length > 0 && { signals: signals.key }),
        ...(variables && { variables: variableKey(variables) }),
        ...(filters.length > 0 && { filters }),
      },
    ],
    queryFn: async (): Promise<AggregateQueryResult> => {
      const bounds = resolveTimeRange(range)
      return {
        ...(await runAggregate(query, bounds, signals.ids, { variables, filters })),
        ...bounds,
        ordered: hasOrderBy(query),
        partial: dropsGroups(query),
      }
    },
    staleTime: Infinity,
    gcTime: 0,
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })
}

/** Most values a query variable offers (the server's `DashboardVariable.MaxOptions`). */
export const maxVariableOptions = 100

/**
 * Longest value a query is given: a text variable's or an ad-hoc filter's (the server's `QueryVariables.MaxValueLength`;
 * a variable's saved options and defaults are shorter, `DashboardVariable.MaxValueLength`).
 */
export const maxValueLength = 1000

/**
 * Variables' values in a query key: as [name, values] pairs, since the key's hash copies objects key by key, and a
 * variable called `__proto__` would be lost (two values would share one cache entry).
 */
const variableKey = (variables: VariableValues) => Object.entries(variables).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))

/**
 * The values a dashboard's query variable offers: its query's first column (text as is, other values as JSON), in row
 * order, without repeats, nulls or values a query can't be given (over `maxValueLength` characters, or with a NUL), at
 * most `maxVariableOptions`. `variables`: the values of the variables before it.
 */
export const variableOptionsQuery = ({ query, range = {}, variables }: { query: string; range?: TimeRange; variables?: VariableValues }) =>
  queryOptions({
    queryKey: ['variable-options', { query, ...range, ...(variables && { variables: variableKey(variables) }) }],
    queryFn: async (): Promise<string[]> => {
      // Open-ended, as before ending a query at now: a value seen only on events stamped after now is still offered.
      const result = await runAggregate(query, resolveTimeRange(range), [], { variables, limit: maxVariableOptions, openEnd: true })
      const values: string[] = []
      for (const row of result.rows) {
        const value = row[0]
        if (value === null || value === undefined) continue
        const text = typeof value === 'string' ? value : isRawJson(value) ? value.rawJSON : typeof value === 'number' || typeof value === 'boolean' ? String(value) : JSON.stringify(value)
        // A value the server wouldn't take: picking it (or having it picked as the first) would fail every panel.
        if (text.length > maxValueLength || text.includes('\0')) continue
        if (!values.includes(text)) values.push(text)
      }
      return values.slice(0, maxVariableOptions)
    },
    staleTime: 60_000,
  })

/**
 * `POST /api/query` over concrete bounds; `signals` ids are ANDed with the query's `where` by the server, as are
 * `filters`; `variables` are what its `{{name}}` stand for. Without `to`, the server ends the range at the instant
 * the query ran, unless `openEnd`: then events stamped after now count too, as the event list shows them. A rollup
 * that matches answers for the buckets it has built (`rollup` in the result), unless `rollups` is false.
 */
async function runAggregate(
  query: string,
  bounds: { from?: string; to?: string },
  signals: number[],
  {
    variables,
    filters = [],
    limit = aggregateRowLimit,
    openEnd = false,
    rollups = true,
  }: { variables?: VariableValues; filters?: AdHocFilter[]; limit?: number; openEnd?: boolean; rollups?: boolean } = {},
): Promise<AggregateResult> {
  const response = await fetch('/api/query', {
    method: 'POST',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json', ...csrfHeaders },
    // The most the server returns: charts need every bucket.
    body: JSON.stringify({
      query,
      ...bounds,
      limit,
      ...(signals.length > 0 && { signals }),
      ...(variables && { variables }),
      ...(filters.length > 0 && { filters }),
      ...(openEnd && { openEnd }),
      ...(!rollups && { rollups }),
    }),
  })
  if (response.status === 401) throw new UnauthorizedError('/api/query failed: 401')
  if (response.status === 403) throw new ForbiddenError('/api/query failed: 403')
  const limited = await queryLimitError(response)
  if (limited) throw limited
  if (response.status === 400) {
    const problem = (await response.json().catch(() => null)) as InvalidQueryProblem | null
    const message = problem?.errors?.query?.[0]
    if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
    // An ad-hoc filter (filters[0]) or the variables: no place in the query to point at.
    const filter = Object.entries(problem?.errors ?? {}).find(([key]) => key.startsWith('filters'))
    const index = /^filters\[(\d+)\]$/.exec(filter?.[0] ?? '')
    const other = filter?.[1]?.[0] ?? problem?.errors?.variables?.[0]
    if (other) throw new InvalidFilterError(index && filters[Number(index[1])] ? `Filter ${filterText(filters[Number(index[1])])}: ${other}` : other, 0, 0)
  }
  if (!response.ok) throw new Error(`/api/query failed: ${response.status}`)
  const result = parseJson<AggregateResult>(await response.text())
  // Exact digits are for json group keys; number columns (doubles) stay numbers, to chart and format.
  const numbers = result.columns.flatMap((column, i) => (column.type === 'number' ? [i] : []))
  for (const row of result.rows) {
    for (const i of numbers) {
      const value = row[i]
      if (isRawJson(value)) row[i] = Number(value.rawJSON)
    }
  }
  return result
}

/**
 * Event counts per level over time for the list's filter and the bounds its first page was searched with, so the
 * bars add up to exactly the events the list pages through (selected `signals` included). Without `to` the range is
 * left open (`openEnd`), as the list's is, so events stamped after now are counted too. With no `from` (all time) a
 * coarse pass finds where the data starts first. Never from a rollup, which may count events retention has since
 * deleted from the list. Reset `['histogram']` to rerun.
 */
export const eventHistogramQuery = ({
  filter,
  signals = noSignals,
  from,
  to,
}: {
  filter: string
  signals?: SelectedSignals
  from?: string
  to?: string
}) =>
  queryOptions({
    queryKey: ['histogram', { filter, from, to, ...(signals.ids.length > 0 && { signals: signals.key }) }],
    // `drilldown`: how the bars ran (their filter as written out, see `barFilter`); left out when it can't be written out.
    queryFn: async (): Promise<Histogram & { bucket: string; truncated: boolean; drilldown?: Drilldown }> => {
      let start = from ? Date.parse(from) : undefined
      let end = to ? Date.parse(to) : Date.now()
      if (start === undefined) {
        const days = await runAggregate(histogramQuery(filter, extentBucket.tql, false), { to }, signals.ids, { openEnd: true, rollups: false })
        const times = days.rows.map((row) => Date.parse(String(row[0])))
        if (times.length === 0) return { times: [], width: 0, levels: [], total: 0, bucket: extentBucket.tql, truncated: false }
        // Sized to the days with data (the query keeps the list's bounds), not stretched to now; rows come oldest
        // first, so a cut-short result only tells where the data starts.
        start = Math.min(...times)
        if (!days.truncated) end = Math.min(Math.max(...times) + extentBucket.ms, end)
      }
      let bucket = bucketFor(start, end)
      let result = await runAggregate(histogramQuery(filter, bucket.tql), { from, to }, signals.ids, { openEnd: true, rollups: false })
      // Data outside the expected range (e.g. events dated after now) would draw more than the maximum bars: once more,
      // sized to all of it, before drawing any. Over ~120 years even the widest bar can't fit; the same query again
      // wouldn't help.
      const [low, high] = histogramExtent(result, bucket.ms, start, end)
      const wider = bucketCount(bucket.ms, low, high) > maxBuckets ? bucketFor(low, high) : bucket
      if (wider.tql !== bucket.tql) {
        bucket = wider
        result = await runAggregate(histogramQuery(filter, bucket.tql), { from, to }, signals.ids, { openEnd: true, rollups: false })
      }
      const histogram = toHistogram(result, bucket.ms, start, end)
      return { ...histogram, bucket: bucket.tql, truncated: result.truncated, ...(result.drilldown && { drilldown: result.drilldown }) }
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/**
 * The property values whose share of the events matching `filter` (and `signals`) changed most from the `baseline`
 * window to the `spike` window (`GET /api/events/rate-change`), the largest change first.
 */
export const rateChangeQuery = ({
  filter,
  signals = noSignals,
  spike,
  baseline,
}: {
  filter: string
  signals?: SelectedSignals
  spike: TimeWindow
  baseline: TimeWindow
}) =>
  queryOptions({
    queryKey: ['rate-change', { filter, spike, baseline, ...(signals.ids.length > 0 && { signals: signals.key }) }],
    // Cancelled (and the server stops) when the windows change or the panel closes.
    queryFn: async ({ signal }) => {
      const params = new URLSearchParams({ from: spike.from, to: spike.to, baselineFrom: baseline.from, baselineTo: baseline.to })
      if (filter.trim()) params.set('filter', filter)
      if (signals.ids.length > 0) params.set('signals', signals.ids.join(','))
      return parseJson<RateChangeResult>(await getText(`/api/events/rate-change?${params}`, signal))
    },
    staleTime: Infinity,
    gcTime: 0,
    structuralSharing: false, // it would copy raw JSON numbers into plain objects
  })

export const logLevels = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal'] as const

/** Property names and common values sampled from the newest events (`GET /api/properties`), for autocomplete. */
export type PropertyCatalog = {
  sampled: number
  // An integer beyond 2^53 keeps its digits (a RawJson).
  attributes: { path: string[]; values: (string | number | boolean | RawJson)[] }[]
  resource: { key: string; values: string[] }[]
}

/** The server caches the catalog for a minute; so does the client. */
export const propertiesQuery = queryOptions({
  queryKey: ['properties'],
  queryFn: async () => parseJson<PropertyCatalog>(await getText('/api/properties')),
  staleTime: 60_000,
  retry: false,
})

export type ApiKeyPermission = 'ingest' | 'read'

export type ApiKey = {
  id: number
  title: string
  tokenPrefix: string
  minimumLevel: string | null
  appliedProperties: Record<string, string>
  permissions: ApiKeyPermission[]
  /** A public (browser) key: ingest only, used from `allowedOrigins`, rate limited. Fixed at creation. */
  public: boolean
  /** A public key's allowed origins (normalized by the server); empty for secret keys. */
  allowedOrigins: string[]
  /** A public key's requests a minute from all clients; null follows the server default. */
  requestsPerMinute: number | null
  /** A public key's requests a minute per client address; null follows the server default. */
  clientRequestsPerMinute: number | null
  /** This key's redaction rules; they override the default rules for the names they match. */
  redactionRules: RedactionRule[]
  /** This key's ingest filters, tested after the global ones on events sent with it. */
  ingestFilters: IngestFilter[]
  /** This key's parsing pipeline, run after the global one on events sent with it. */
  pipeline: PipelineProcessor[]
  createdAt: string
  revokedAt: string | null
}

export type CreateApiKeyRequest = {
  title: string
  minimumLevel: string | null
  appliedProperties: Record<string, string>
  permissions: ApiKeyPermission[]
  public?: boolean
  allowedOrigins?: string[]
  requestsPerMinute?: number | null
  clientRequestsPerMinute?: number | null
}

/** The token is only ever returned here, once. */
export type CreatedApiKey = { apiKey: ApiKey; token: string }

/** A failed API call; `errors` holds field validation messages from a 400 response, `title` the server's reason, `detail` what to do about it. */
export class ApiError extends Error {
  readonly errors: Record<string, string[]>
  readonly title: string | undefined
  readonly status: number | undefined
  readonly detail: string | undefined
  /** The problem says `retryable: true`: nothing to fix, the same request can succeed once what `title` names has passed. */
  readonly retryable: boolean

  constructor(message: string, errors: Record<string, string[]> = {}, title?: string, status?: number, detail?: string, retryable = false) {
    super(message)
    this.errors = errors
    this.title = title
    this.status = status
    this.detail = detail
    this.retryable = retryable
  }
}

/** Field errors from a failed request (one message per field), or `form` with a fallback message. */
export function errorsFrom(error: Error, fallback: string): Record<string, string> {
  const fieldErrors = error instanceof ApiError ? error.errors : {}
  return Object.keys(fieldErrors).length > 0
    ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
    : { form: (error instanceof ApiError && error.title) || fallback }
}

/** `body` is sent as JSON, or as multipart form data when it is a `FormData` (the browser sets that content type). */
async function send(method: string, path: string, body?: unknown): Promise<Response> {
  const form = body instanceof FormData
  const response = await fetch(path, {
    method,
    headers: {
      Accept: 'application/json',
      ...csrfHeaders,
      ...(body === undefined || form ? {} : { 'Content-Type': 'application/json' }),
    },
    body: body === undefined ? undefined : form ? body : JSON.stringify(body),
  })
  if (response.ok) return response
  if (response.status === 401) throw new UnauthorizedError(`${method} ${path} failed: 401`)
  if (response.status === 403) throw new ForbiddenError(`${method} ${path} failed: 403`)
  const problem = (await response.json().catch(() => null)) as {
    title?: string
    detail?: string
    errors?: Record<string, string[]>
    retryable?: boolean
  } | null
  throw new ApiError(
    `${method} ${path} failed: ${response.status}`,
    problem?.errors,
    problem?.title,
    response.status,
    problem?.detail,
    problem?.retryable === true,
  )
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

/** A public key's browser settings, replacing what it had. */
export type BrowserAccess = {
  allowedOrigins: string[]
  requestsPerMinute: number | null
  clientRequestsPerMinute: number | null
}

export async function saveApiKeyBrowserAccess(id: number, access: BrowserAccess): Promise<ApiKey> {
  return (await (await send('PUT', `/api/apikeys/${id}/browser`, access)).json()) as ApiKey
}

/** A personal access token (`Authorization: Bearer ttu_…`); the token itself is returned only on creation. */
export type AccessToken = {
  id: number
  name: string
  prefix: string
  createdAt: string
  expiresAt: string
  /** To within 5 minutes; null if never used, left out for super-admins' tokens (not kept). */
  lastUsedAt?: string | null
}

export type CreatedAccessToken = { accessToken: AccessToken; token: string }

/** Lifetimes the server takes, in days. */
export const accessTokenLifetimes = { default: 90, max: 365 } as const

export const accessTokensQuery = queryOptions({
  queryKey: ['access-tokens'],
  queryFn: () => getJson<AccessToken[]>('/api/auth/tokens'),
})

export async function createAccessToken(request: { name: string; expiresInDays: number }): Promise<CreatedAccessToken> {
  return (await (await send('POST', '/api/auth/tokens', request)).json()) as CreatedAccessToken
}

export async function revokeAccessToken(id: number): Promise<void> {
  await send('DELETE', `/api/auth/tokens/${id}`)
}

/** A user's tokens (Admins). */
export const userAccessTokensQuery = (userId: string) =>
  queryOptions({
    queryKey: ['users', userId, 'tokens'],
    queryFn: () => getJson<AccessToken[]>(`/api/users/${encodeURIComponent(userId)}/tokens`),
  })

export async function revokeUserAccessToken(userId: string, id: number): Promise<void> {
  await send('DELETE', `/api/users/${encodeURIComponent(userId)}/tokens/${id}`)
}

/** `keep` exempts a property from the default rules; API key rules only. */
export type RedactionAction = 'mask' | 'drop' | 'keep'

/** Masks or drops properties whose name matches `pattern` (glob: `*`, `?`; case-insensitive) at ingest. */
export type RedactionRule = { pattern: string; action: RedactionAction }

/** The default rules, and the built-in defaults to restore them. */
export type Redaction = { rules: RedactionRule[]; defaults: RedactionRule[] }

export const redactionQuery = queryOptions({
  queryKey: ['redaction'],
  queryFn: () => getJson<Redaction>('/api/redaction'),
})

export async function saveRedaction(rules: RedactionRule[]): Promise<Redaction> {
  return (await (await send('PUT', '/api/redaction', { rules })).json()) as Redaction
}

/** Whether the assistant is on (an Admin set an endpoint), and whether events and traces can be sent to it. */
export type AssistantStatus = { enabled: boolean; dataSharing: boolean }

/** Off when the request fails (an older server, or the assistant can't be reached): its buttons just don't show. */
export const assistantStatusQuery = queryOptions({
  queryKey: ['assistant'],
  queryFn: async (): Promise<AssistantStatus> => {
    try {
      return await getJson<AssistantStatus>('/api/assistant')
    } catch (error) {
      if (error instanceof UnauthorizedError || error instanceof ForbiddenError) throw error
      return { enabled: false, dataSharing: false }
    }
  },
  staleTime: 60_000,
})

/** Where a query from the assistant runs: the Events page (a filter or a `select` query) or the Traces page (a span filter). */
export type AssistantTarget = 'events' | 'spans'

export type AssistantQuery = { query: string; explanation: string | null }

/** The server's reason for a failed assistant request (it is off, over the hourly limit, the endpoint failed, ...). */
export const assistantErrorMessage = (error: Error) =>
  (error instanceof ApiError && error.title) ||
  (error instanceof ApiError && Object.values(error.errors)[0]?.join(' ')) ||
  'The assistant couldn’t answer. Try again.'

/** A question → a query that parses, to show (never run here). */
export async function askAssistant(question: string, target: AssistantTarget, query: string): Promise<AssistantQuery> {
  return (await (await send('POST', '/api/assistant/query', { question, target, query: query.trim() || undefined })).json()) as AssistantQuery
}

/** Why a query doesn't parse: sends the query; the server adds its parser's error. */
export async function explainQueryError(query: string, target: AssistantTarget): Promise<string> {
  return ((await (await send('POST', '/api/assistant/explain-query', { query, target })).json()) as { explanation: string }).explanation
}

/** Explains one event or trace (sent redacted to the endpoint; needs data sharing). */
export async function explainWithAssistant(subject: { eventId: string } | { traceId: string }): Promise<string> {
  return ((await (await send('POST', '/api/assistant/explain', subject)).json()) as { explanation: string }).explanation
}

export type AssistantProvider = 'openai-compatible' | 'anthropic'

/** The assistant's endpoint (Admins). The API key is never returned: `hasApiKey` says whether one is saved. */
export type AssistantSettings = {
  enabled: boolean
  provider: AssistantProvider
  baseUrl: string | null
  model: string | null
  hasApiKey: boolean
  dataSharing: boolean
  defaultAnthropicModel: string
  defaultAnthropicBaseUrl: string
  updatedAt: string | null
  /** Goes up on every save; sent back with a save, which is refused (409) if someone saved since. */
  version: number
}

/** Left-out fields stay as they are; `apiKey: ''` removes the key. */
export type AssistantSettingsInput = {
  enabled?: boolean
  provider?: AssistantProvider
  baseUrl?: string
  model?: string
  apiKey?: string
  dataSharing?: boolean
  /** The version the edit started from: a newer save refuses it (409, `ApiError.status`). */
  version?: number
}

export const assistantSettingsQuery = queryOptions({
  queryKey: ['assistant', 'settings'],
  queryFn: () => getJson<AssistantSettings>('/api/assistant/settings'),
})

export async function saveAssistantSettings(input: AssistantSettingsInput): Promise<AssistantSettings> {
  return (await (await send('PUT', '/api/assistant/settings', input)).json()) as AssistantSettings
}

export async function saveApiKeyRedaction(id: number, rules: RedactionRule[]): Promise<RedactionRule[]> {
  return (await (await send('PUT', `/api/apikeys/${id}/redaction`, { rules })).json()) as RedactionRule[]
}

/** `drop`: matching events are dropped; `keep`: only events matching a keep filter (of the same list) are kept. */
export type IngestFilterMode = 'drop' | 'keep'

/** A TQL filter tested on each event as it arrives. */
export type IngestFilter = { filter: string; mode: IngestFilterMode }

export const ingestFiltersQuery = queryOptions({
  queryKey: ['ingest-filters'],
  queryFn: () => getJson<{ filters: IngestFilter[] }>('/api/ingest-filters'),
})

export async function saveIngestFilters(filters: IngestFilter[]): Promise<{ filters: IngestFilter[] }> {
  return (await (await send('PUT', '/api/ingest-filters', { filters })).json()) as { filters: IngestFilter[] }
}

export async function saveApiKeyIngestFilters(id: number, filters: IngestFilter[]): Promise<IngestFilter[]> {
  return (await (await send('PUT', `/api/apikeys/${id}/ingest-filters`, { filters })).json()) as IngestFilter[]
}

/** The kinds of parsing pipeline processor (`PipelineProcessor` on the server). */
export type ProcessorType =
  | 'extract'
  | 'split'
  | 'json'
  | 'kv'
  | 'rename'
  | 'remove'
  | 'set'
  | 'timestamp'
  | 'level'
  | 'geoip'
  | 'useragent'
  | 'lookup'

/**
 * One parsing pipeline processor: `type` picks which settings apply (the server leaves the others out). Fields are a
 * built-in (`@Message`, `@Level`, ...) or one top-level attribute name.
 */
export type PipelineProcessor = {
  /** A processor type; for one this server can't read (`raw` set), the type it was saved with. */
  type: ProcessorType
  /**
   * Set on a saved processor this server can't read (a type or setting a newer version added): the processor as stored,
   * as JSON text (a string, so large numbers and repeated names go back exactly). Send it back unchanged to keep it; it
   * doesn't run on this server.
   */
  raw?: string
  /** A TQL filter: the processor runs only on events that match it. */
  condition?: string
  /** When true a failure is only counted, not tagged on the event. */
  ignoreFailure?: boolean
  field?: string
  pattern?: string
  delimiter?: string
  columns?: string[]
  trim?: boolean
  target?: string
  pairSeparator?: string
  valueSeparator?: string
  prefix?: string
  to?: string
  fields?: string[]
  value?: unknown
  copyFrom?: string
  formats?: string[]
  timeZone?: string
  mapping?: Record<string, string>
  /** `lookup`: the lookup table's name. */
  table?: string
  /** `lookup`: the table's column matched against the field. */
  keyColumn?: string
  /** `lookup`: match the key without regard to case. */
  ignoreCase?: boolean
}

export const pipelineQuery = queryOptions({
  queryKey: ['pipeline'],
  queryFn: () => getJson<{ processors: PipelineProcessor[] }>('/api/pipelines'),
})

/** A built-in named pattern, written `%{name:field}` in extraction patterns. */
export type NamedPattern = { name: string; pattern: string; type: 'number' | 'string'; description: string }

export const namedPatternsQuery = queryOptions({
  queryKey: ['pipeline-patterns'],
  queryFn: () => getJson<NamedPattern[]>('/api/pipelines/patterns'),
  staleTime: Infinity,
})

/**
 * What saved but may not do what was meant, keyed like validation errors (`processors[i].setting`): a processor kept
 * without this server reading it, or a rename or copy that moves a value out of redaction's reach.
 */
export type PipelineWarnings = Record<string, string[]>

export type SavedPipeline = { processors: PipelineProcessor[]; warnings?: PipelineWarnings }

export async function savePipeline(processors: PipelineProcessor[]): Promise<SavedPipeline> {
  return (await (await send('PUT', '/api/pipelines', { processors })).json()) as SavedPipeline
}

/** 409 when the key is revoked or can't send events. */
export async function saveApiKeyPipeline(id: number, processors: PipelineProcessor[]): Promise<SavedPipeline> {
  return (await (await send('PUT', `/api/apikeys/${id}/pipeline`, { processors })).json()) as SavedPipeline
}

/** A processor of a pipeline that uses a lookup table: the global pipeline's (`keyId` null) or a key's. */
export type LookupTableUse = { keyId: number | null; keyTitle: string | null; index: number }

/** An uploaded lookup table (CSV); `preview` (its first rows) only from {@link lookupTableQuery}. */
export type LookupTable = {
  name: string
  columns: string[]
  rows: number
  bytes: number
  createdAt: string
  updatedAt: string
  usedBy: LookupTableUse[]
  preview?: string[][]
}

export const lookupTablesQuery = queryOptions({
  queryKey: ['lookup-tables'],
  queryFn: () => getJson<LookupTable[]>('/api/lookup-tables'),
})

export const lookupTableQuery = (name: string) =>
  queryOptions({
    queryKey: ['lookup-tables', name],
    queryFn: () => getJson<LookupTable>(`/api/lookup-tables/${encodeURIComponent(name)}`),
  })

/** Where the table's CSV downloads from. */
export const lookupTableCsvUrl = (name: string) => `/api/lookup-tables/${encodeURIComponent(name)}/csv`

/**
 * Creates or replaces a lookup table from a CSV file. A CSV that can't be one is an {@link ApiError} with `errors.file`;
 * 409 when over the limits or when a pipeline uses a column the new file lacks; 413 when the file is too large.
 */
export async function uploadLookupTable(name: string, file: Blob): Promise<LookupTable> {
  const form = new FormData()
  form.append('file', file)
  return (await (await send('PUT', `/api/lookup-tables/${encodeURIComponent(name)}`, form)).json()) as LookupTable
}

/** 409 (an {@link ApiError} whose `title` names them) while a pipeline uses the table. */
export async function deleteLookupTable(name: string): Promise<void> {
  await send('DELETE', `/api/lookup-tables/${encodeURIComponent(name)}`)
}

/** `skipped`: its condition didn't match; `nothing`: its field was missing. */
export type StepOutcome = 'skipped' | 'nothing' | 'applied' | 'failed'

/** A field one processor changed; `before`/`after` are null when the field was or is missing. */
export type FieldChange = { field: string; before: unknown; after: unknown }

export type PipelineStep = {
  pipeline: 'global' | 'key'
  index: number
  type: ProcessorType
  outcome: StepOutcome
  error: string | null
  changes: FieldChange[]
}

export type PipelineTestResult = { input: LogEvent; output: LogEvent; steps: PipelineStep[]; warnings: PipelineWarnings }

/**
 * Runs `processors` (unsaved) on a sample `line` or `event`; with `scope: 'key'` the saved global pipeline runs first
 * (and `keyId` picks the key whose redaction rules the warnings check). Nothing is stored.
 */
export async function testPipeline(request: {
  processors: PipelineProcessor[]
  line?: string
  event?: unknown
  scope: 'global' | 'key'
  keyId?: number
}): Promise<PipelineTestResult> {
  return (await (await send('POST', '/api/pipelines/test', request)).json()) as PipelineTestResult
}

/** `otlp`: OTLP/HTTP logs (protobuf); `clef`: newline-delimited CLEF; `plugin`: a plugin instance with the output capability. */
export type ForwardingKind = 'otlp' | 'clef' | 'plugin'

export const forwardingKinds: readonly { kind: ForwardingKind; label: string }[] = [
  { kind: 'clef', label: 'CLEF' },
  { kind: 'otlp', label: 'OTLP/HTTP' },
  { kind: 'plugin', label: 'Plugin' },
]

/** One output's queue and deliveries, as the node that answered sees them. */
export type ForwardingStatus = {
  queueBytes: number
  queueEvents: number
  /** Age of the oldest queued event; null when none is queued. */
  lagSeconds: number | null
  lastSuccessAt: string | null
  lastError: string | null
  lastErrorAt: string | null
  sent: number
  dropped: number
  /** The saved filter doesn't compile: nothing is forwarded. */
  filterInvalid: boolean
}

/** A server events are forwarded to. The API key is never returned: `hasApiKey` says whether one is saved. */
export type ForwardingOutput = {
  id: number
  name: string
  kind: ForwardingKind
  url: string
  hasApiKey: boolean
  apiKeyHeader: string | null
  filter: string | null
  /** The plugin instance a `plugin` output sends to (`url` is empty). */
  pluginInstanceId: number | null
  enabled: boolean
  createdAt: string
  updatedAt: string
  /** Null when this node doesn't forward (`Forwarding:Enabled=false`). */
  status: ForwardingStatus | null
}

/** `apiKey`: null keeps the saved key, `''` removes it. */
export type ForwardingOutputInput = {
  name: string
  kind: ForwardingKind
  url: string
  apiKey: string | null
  apiKeyHeader: string | null
  filter: string | null
  /** `plugin` outputs only. */
  pluginInstanceId?: number | null
  enabled: boolean
}

export const forwardingQuery = queryOptions({
  queryKey: ['forwarding'],
  queryFn: () => getJson<{ enabled: boolean; outputs: ForwardingOutput[] }>('/api/forwarding/outputs'),
  refetchInterval: 5_000,
})

export async function createForwardingOutput(output: ForwardingOutputInput): Promise<ForwardingOutput> {
  return (await (await send('POST', '/api/forwarding/outputs', output)).json()) as ForwardingOutput
}

export async function updateForwardingOutput(id: number, output: ForwardingOutputInput): Promise<ForwardingOutput> {
  return (await (await send('PUT', `/api/forwarding/outputs/${id}`, output)).json()) as ForwardingOutput
}

export async function deleteForwardingOutput(id: number): Promise<void> {
  await send('DELETE', `/api/forwarding/outputs/${id}`)
}

/** Sends one test event to the saved output. */
export async function testForwardingOutput(id: number): Promise<{ delivered: boolean; error: string | null }> {
  return (await (await send('POST', `/api/forwarding/outputs/${id}/test`)).json()) as { delivered: boolean; error: string | null }
}

export type HttpCheckMethod = 'GET' | 'HEAD' | 'POST' | 'PUT' | 'PATCH' | 'OPTIONS'

export const httpCheckMethods: readonly HttpCheckMethod[] = ['GET', 'HEAD', 'POST', 'PUT', 'PATCH', 'OPTIONS']

/** Why a run failed, or `ok` (the events' `Outcome`). */
export type HttpCheckOutcome = 'ok' | 'status' | 'body' | 'timeout' | 'dns' | 'connect' | 'tls' | 'blocked' | 'redirect' | 'error'

/** The latest run as last saved (runs save it when the outcome changes, else at most once a minute). */
export type HttpCheckLastRun = {
  at: string
  success: boolean
  outcome: HttpCheckOutcome
  statusCode: number | null
  durationMs: number | null
  error: string | null
}

export type HttpCheck = {
  id: number
  name: string
  url: string
  method: HttpCheckMethod
  /** Header values are never returned. */
  headerNames: string[]
  /** Null for Viewers (see `hasBody`). */
  body: string | null
  hasBody: boolean
  contentType: string | null
  intervalSeconds: number
  timeoutSeconds: number
  expectedStatus: string
  expectedBody: string | null
  expectedBodyIsRegex: boolean
  followRedirects: boolean
  properties: Record<string, string>
  enabled: boolean
  createdAt: string
  updatedAt: string
  version: number
  lastRun: HttpCheckLastRun | null
}

export type HttpCheckInput = {
  name: string
  url: string
  method: HttpCheckMethod
  /** Null keeps the saved headers; a header with a null value keeps its saved value. */
  headers: { name: string; value: string | null }[] | null
  body: string | null
  contentType: string | null
  intervalSeconds: number
  timeoutSeconds: number
  expectedStatus: string
  expectedBody: string | null
  expectedBodyIsRegex: boolean
  followRedirects: boolean
  properties: Record<string, string>
  enabled: boolean
  /** On update, the version the edit started from (a newer save refuses it with 409). */
  version?: number
}

export type HttpCheckRun = {
  at: string
  success: boolean
  outcome: HttpCheckOutcome
  statusCode: number | null
  durationMs: number
  error: string | null
  certificateExpiresInDays: number | null
}

export const httpChecksQuery = queryOptions({
  queryKey: ['http-checks'],
  queryFn: () => getJson<HttpCheck[]>('/api/http-checks'),
})

/** What this server lets checks do: the methods an Admin allows (`HttpChecks:AllowedMethods`). */
export type HttpCheckConfig = { allowedMethods: HttpCheckMethod[] }

export const httpCheckConfigQuery = queryOptions({
  queryKey: ['http-checks', 'config'],
  queryFn: () => getJson<HttpCheckConfig>('/api/http-checks/config'),
  staleTime: Infinity,
})

export async function createHttpCheck(check: HttpCheckInput): Promise<HttpCheck> {
  return (await (await send('POST', '/api/http-checks', check)).json()) as HttpCheck
}

export async function updateHttpCheck(id: number, check: HttpCheckInput): Promise<HttpCheck> {
  return (await (await send('PUT', `/api/http-checks/${id}`, check)).json()) as HttpCheck
}

export async function deleteHttpCheck(id: number): Promise<void> {
  await send('DELETE', `/api/http-checks/${id}`)
}

/** Runs the saved check now and stores its event. */
export async function runHttpCheck(id: number): Promise<HttpCheckRun> {
  return (await (await send('POST', `/api/http-checks/${id}/run`)).json()) as HttpCheckRun
}

/** What a scheduled report sends: a dashboard (PDF or PNG) or a query (CSV). */
export type ReportKind = 'dashboard' | 'query'

export type ReportFormat = 'pdf' | 'png' | 'csv'

/** How a report's latest run ended. */
export type ReportStatus = 'sent' | 'partial' | 'failed' | 'skipped'

/**
 * A scheduled report as saved. `variables`: a dashboard report's values by variable name (`[]`: All); `schedule` the
 * schedule in words; `recipients` and `lastError` are null for Viewers; `nextRunAt` null when disabled.
 */
export type Report = {
  id: number
  title: string
  kind: ReportKind
  dashboardId: number | null
  dashboardTitle: string | null
  variables: Record<string, string[]>
  query: string | null
  signals: number[]
  format: ReportFormat
  cron: string | null
  intervalMinutes: number | null
  timeZone: string
  timeRange: string
  schedule: string
  recipients: string | null
  channels: number[]
  enabled: boolean
  ownerName: string | null
  createdAt: string
  updatedAt: string
  version: number
  lastRunAt: string | null
  lastStatus: ReportStatus | null
  lastError: string | null
  nextRunAt: string | null
  running: boolean
  /** Being sent by hand now (`running` says either way). */
  sending: boolean
}

/** A report to save: exactly one of `cron` and `intervalMinutes`; `version` on update (409 if it was saved since). */
export type ReportInput = {
  title: string
  kind: ReportKind
  dashboardId: number | null
  variables: Record<string, string[]> | null
  query: string | null
  signals: number[]
  format: ReportFormat
  cron: string | null
  intervalMinutes: number | null
  timeZone: string
  timeRange: string
  recipients: string | null
  channels: number[]
  enabled: boolean
  version?: number
}

/** What reports can do on this server. */
export type ReportConfig = {
  emailConfigured: boolean
  schedulerEnabled: boolean
  maxReports: number
  maxRows: number
  maxAttachmentBytes: number
  missedRunWindowMinutes: number
  minIntervalMinutes: number
  periods: string[]
}

/** How sending a report now went. */
export type ReportSendResult = { status: 'sent' | 'partial' | 'failed'; error: string | null; at: string }

/** A report made without saving or sending it: the attachment (base64) and what it left out. */
export type ReportPreview = { fileName: string; contentType: string; content: string; notes: string[]; from: string; to: string }

export const reportsQuery = queryOptions({
  queryKey: ['reports'],
  queryFn: () => getJson<Report[]>('/api/reports'),
  // While one runs, until it says how it went.
  refetchInterval: (query) => (query.state.data?.some((report) => report.running) ? 5_000 : false),
})

export const reportConfigQuery = queryOptions({
  queryKey: ['reports', 'config'],
  queryFn: () => getJson<ReportConfig>('/api/reports/config'),
  staleTime: 60_000,
})

export async function createReport(report: ReportInput): Promise<Report> {
  return (await (await send('POST', '/api/reports', report)).json()) as Report
}

export async function updateReport(id: number, report: ReportInput): Promise<Report> {
  return (await (await send('PUT', `/api/reports/${id}`, report)).json()) as Report
}

export async function deleteReport(id: number): Promise<void> {
  await send('DELETE', `/api/reports/${id}`)
}

/** Makes and sends the saved report now; its outcome is also saved as its latest run. */
export async function sendReport(id: number): Promise<ReportSendResult> {
  return (await (await send('POST', `/api/reports/${id}/send`)).json()) as ReportSendResult
}

/** Makes a report as given, without saving or sending it; fails with why it can't be made as `ApiError.title`. */
export async function previewReport(report: ReportInput): Promise<ReportPreview> {
  return (await (await send('POST', '/api/reports/preview', report)).json()) as ReportPreview
}

/**
 * A sealed Parquet segment from the catalog. `path` is relative to the data folder. `rowGroupRows`: an embedded profile
 * segment written in row groups cut below the default for its deep stacks (absent otherwise, and for one cataloged
 * before this was recorded).
 */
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
  rowGroupRows?: number
}

/**
 * Spans: `hotRows` not yet sealed (their bytes count in the hot database), span segments, newest data first.
 * `segmentBytes`: the segment files alone; `sidecarBytes`: the files beside them (embedded: trace id filters, a profile
 * segment's frames file); `totalBytes` counts both.
 */
export type SpanStorage = {
  totalRows: number
  totalBytes: number
  hotRows: number
  segmentCount: number
  segmentRows: number
  segmentBytes: number
  sidecarBytes: number
  segments: Segment[]
}

/**
 * `totalRows`, `hotRows`, `segment*`: events. `totalBytes`: everything on disk, events, spans, metrics and profiles.
 * `sidecarBytes`: the event segments' token filters, beside `segmentBytes`. `rollupBytes`: embedded rollup segment files
 * (rollup buckets sealed out of the hot database), in `totalBytes`; 0 on ClickHouse.
 */
export type StorageUsage = {
  totalRows: number
  totalBytes: number
  hotRows: number
  hotBytes: number
  segmentCount: number
  segmentRows: number
  segmentBytes: number
  sidecarBytes: number
  rollupBytes: number
  /** Newest data first. */
  segments: Segment[]
  spans: SpanStorage
  /** Metric data points, like `spans` (always sent; zero without any). */
  metrics: SpanStorage
  /**
   * Profile samples, like `spans` (always sent; zero without any). `missingFramesFiles`: embedded profile segments whose
   * frames file is missing (deleted by hand), their frames read as unknown until it is restored.
   * `cutSegmentCount`, `cutSegmentBytes`: embedded profile segments written in row groups cut below the default for
   * their deep stacks (which can make them larger), and their files' bytes, part of `segmentBytes`.
   */
  profiles: SpanStorage & { missingFramesFiles: string[]; cutSegmentCount: number; cutSegmentBytes: number }
  /** Since the server started; `null` until the first pass. */
  lastRetentionRun: RetentionRun | null
}

export const storageQuery = queryOptions({
  queryKey: ['admin', 'storage'],
  queryFn: () => getJson<StorageUsage>('/api/admin/storage'),
})

/** What a storage usage breakdown groups events by (`signal`: each saved signal; `time`: events over time). */
export type UsageBy = 'service' | 'level' | 'eventType' | 'signal' | 'time'

/** Events and their estimated bytes (each event's text uncompressed; a share, not a size on disk). */
export type UsageAmount = { events: number; bytes: number }

/**
 * One group: `key` is the service or level (null: no service), the event type (a number), the bucket start (ISO) or
 * the signal id; `label` a message template of the event type, or the signal's title.
 */
export type UsageGroup = UsageAmount & { key: string | number | null; label: string | null }

export type StorageUsageBreakdown = {
  by: UsageBy
  from: string
  to: string
  /** Every event in the range (`by=signal` with no signal counted: 0, nothing is read). */
  total: UsageAmount
  /** The largest groups; time: buckets with events, oldest first; signals: every signal counted. */
  groups: UsageGroup[]
  /** The groups past `top` together; null when none are (and for time and signals). */
  other: (UsageAmount & { groups: number }) | null
  /** `by=time`: the bucket width. */
  bucketMs: number | null
  /** `by=signal`: signals not counted (filter no longer parses, or past the first 50 or 32,000 characters of filters). */
  skipped: number
}

/**
 * Admins: the events of [`from`, `to`) broken down by `by`, the `top` largest by `sort`; `bytes: false` counts
 * events only (every `bytes` 0), a lighter scan. Each is a scan of the range, so a result is kept for 5 minutes, isn't
 * refetched on focus, and stays on screen while the next range or grouping loads (a new range, as Refresh sets, is a new
 * query).
 */
export const storageUsageQuery = (params: {
  by: UsageBy
  from: string
  to: string
  sort?: 'bytes' | 'events'
  top?: number
  bytes?: false
}) =>
  queryOptions({
    queryKey: ['admin', 'storage', 'usage', params],
    queryFn: () => {
      const search = new URLSearchParams({ by: params.by, from: params.from, to: params.to })
      if (params.sort) search.set('sort', params.sort)
      if (params.top) search.set('top', String(params.top))
      if (params.bytes === false) search.set('bytes', 'false')
      return getJson<StorageUsageBreakdown>(`/api/admin/storage/usage?${search}`)
    },
    staleTime: 5 * 60_000,
    refetchOnWindowFocus: false,
    placeholderData: keepPreviousData,
  })

/** Connection details for a ClickHouse server's HTTP interface. */
export type ClickHouseConnection = {
  host: string
  port: number
  secure: boolean
  database: string
  username: string
  password: string
}

export type MigrationPhase =
  | 'none'
  | 'copying'
  | 'pausing'
  | 'paused'
  | 'stopped'
  | 'failed'
  | 'ready'
  | 'cuttingOver'
  | 'cutOver'

/** Rows of one signal on one UTC day, in each store. */
export type DayCount = {
  signal: string
  day: string
  embedded: number
  clickHouse: number
  /** Copies of rows ClickHouse has more of than the embedded store (found when the day was checked row by row). */
  duplicates: number
  /** Copies of rows the embedded store has and ClickHouse still lacks after the check. */
  missing: number
  /** Copies of rows the check copied because ClickHouse lacked them. */
  inserted: number
  /** Rows only ClickHouse holds beside a row the segments hold with the same ids and ingest time: stored differently. */
  changed: number
  /** Rows only ClickHouse holds, deleted from the embedded store since their copy (e.g. by retention). */
  deleted: number
  /** Rows missing in ClickHouse, stored twice or stored differently: the cutover refuses. */
  failed: boolean
  /** ClickHouse holds rows deleted from the embedded store since their copy: a warning, never a refusal. */
  moreInClickHouse: boolean
  /** A few of the rows that differ: light key, then the copies in each store. */
  samples?: string[] | null
}

export type SegmentCheckpoint = { signal: string; path: string; rows: number; inserted: number; copiedAt: string }

export type MigrationStatus = {
  phase: MigrationPhase
  target: Omit<ClickHouseConnection, 'password'> | null
  startedAt: string | null
  cutOverAt: string | null
  /** Sealed segments (events and spans) as cataloged now; rate and ETA only while copying. */
  progress: {
    segmentsDone: number
    segmentsTotal: number
    rowsDone: number
    rowsTotal: number
    rowsPerSecond: number | null
    etaSeconds: number | null
    current: string | null
  } | null
  /** Newest first; each was verified present in ClickHouse. */
  recentSegments: SegmentCheckpoint[]
  error: string | null
  /** The last cutover's check; `recovery` says what to do when it failed. */
  verification: { passed: boolean; at: string; days: DayCount[]; message: string | null; recovery?: string | null } | null
  /** This server cut over: new events go to ClickHouse, reads move at the next restart. */
  restartRequired: boolean
  /**
   * The copy stopped at a profile segment whose frames file is lost (`error` names it), some frame names nowhere else:
   * resuming with `unknownFrames: 'placeholder'` copies those frames as `<unknown frame …>`.
   */
  lostFrameNames: boolean
  /** `error` is a cutover's (stopped at lost frame names): the copy had finished, nothing was switched. */
  cutOverStopped: boolean
  /**
   * The next cutover copies frame names lost since the copy as `<unknown frame …>`, as chosen after one stopped at them:
   * until a cutover switches or a copy stops at lost frame names.
   */
  cutOverPlaceholders: boolean
}

/** `unavailable`: `clickHouse` (already there), `scaled` or `tenant` (the operator's to choose). `providerOverride`: `Storage:Provider` as configured. */
export type StorageMigration = {
  available: boolean
  unavailable: 'clickHouse' | 'scaled' | 'tenant' | null
  providerOverride: string | null
  status: MigrationStatus
}

export const storageMigrationQuery = queryOptions({
  queryKey: ['admin', 'storage', 'migration'],
  queryFn: () => getJson<StorageMigration>('/api/admin/storage/migration'),
})

export async function testClickHouseConnection(connection: ClickHouseConnection): Promise<{ ok: boolean; message: string }> {
  return (await (await send('POST', '/api/admin/storage/migration/test', connection)).json()) as { ok: boolean; message: string }
}

export async function startStorageMigration(connection: ClickHouseConnection): Promise<void> {
  await send('POST', '/api/admin/storage/migration', connection)
}

/**
 * `resume-placeholders`: resume, copying profile frame names lost with a frames file as `<unknown frame …>` (this run
 * only; after a cutover stopped at them, the cutovers that follow too). A refused `cutover` is a `409` whose title says
 * why and what to do; `retryable` (on `ApiError`) when it's something to wait out or end, then cut over again.
 */
export async function changeStorageMigration(action: 'pause' | 'resume' | 'resume-placeholders' | 'cutover'): Promise<void> {
  await send(
    'POST',
    action === 'resume-placeholders'
      ? '/api/admin/storage/migration/resume?unknownFrames=placeholder'
      : `/api/admin/storage/migration/${action}`,
  )
}

/**
 * One retention pass. `eventsCutoff` is `null` when events are kept forever; `error` is set if it failed. `rowsDeleted`
 * counts events, spans, metric data points and profile samples; `spansDeleted` of them were spans,
 * `metricPointsDeleted` data points, `profileSamplesDeleted` profile samples.
 * `paused`: skipped while a ClickHouse cutover ran.
 */
export type RetentionRun = {
  startedAt: string
  finishedAt: string
  eventsCutoff: string | null
  segmentsDeleted: number
  rowsDeleted: number
  spansDeleted?: number
  metricPointsDeleted?: number
  profileSamplesDeleted?: number
  paused?: boolean
  bytesDeleted: number
  auditEntriesDeleted: number
  error: string | null
  /** Segments rewritten without the events a rule expired. */
  segmentsRewritten?: number
}

/** Events matching `filter` (TQL) are kept `days` days; the first matching rule wins. */
export type EventRetentionRule = { filter: string; days: number }

/** Days to keep each signal and the audit log; `null` keeps it forever. `eventRules` omitted keeps the saved ones. */
export type RetentionSettings = {
  eventsDays: number | null
  spansDays: number | null
  metricsDays?: number | null
  profilesDays?: number | null
  auditDays: number | null
  eventRules?: EventRetentionRule[]
}

/** `eventRulesSupported` is false on ClickHouse storage, where only the per-signal limits apply. */
export type Retention = RetentionSettings & { lastRun: RetentionRun | null; eventRulesSupported?: boolean }

export const retentionQuery = queryOptions({
  queryKey: ['retention'],
  queryFn: () => getJson<Retention>('/api/retention'),
})

export async function saveRetention(settings: RetentionSettings): Promise<Retention> {
  return (await (await send('PUT', '/api/retention', settings)).json()) as Retention
}

export async function runRetention(): Promise<RetentionRun> {
  return (await (await send('POST', '/api/retention/run')).json()) as RetentionRun
}

/** Scheduled metadata backups (`Backup:*` settings); `maxAgeSeconds` 0 keeps them by count only, `directory` is null in a tenant. */
export type BackupSchedule = { enabled: boolean; directory: string | null; intervalSeconds: number; retain: number; maxAgeSeconds: number }

/** A scheduled backup on this node since it started; `error` says why it failed. */
export type BackupRun = { at: string; succeeded: boolean; file: string | null; rows: number; error: string | null }

export type BackupFile = { name: string; size: number; createdAt: string }

/** `files`: scheduled backups in the folder, newest first; `filesError`: why the folder couldn't be read. */
export type BackupStatus = {
  schedule: BackupSchedule
  lastRun: BackupRun | null
  lastSuccessAt: string | null
  nextRunAt: string | null
  files: BackupFile[]
  filesError: string | null
}

/** What a restore replaced the metadata with. */
export type RestoredBackup = {
  createdAt: string
  schema: string
  serverVersion: string | null
  provider: string
  rows: number
  tables: { table: string; rows: number }[]
}

export const backupStatusQuery = queryOptions({
  queryKey: ['backup'],
  queryFn: () => getJson<BackupStatus>('/api/admin/backup'),
})

/** An encrypted backup of the metadata, named by the server (`telltail-metadata-<time>.ttbackup`). */
export async function createBackup(passphrase: string): Promise<{ blob: Blob; fileName: string }> {
  const response = await send('POST', '/api/admin/backup', { passphrase })
  const fileName = /filename="?([^";]+)"?/.exec(response.headers.get('Content-Disposition') ?? '')?.[1] ?? 'telltail-metadata.ttbackup'
  return { blob: await response.blob(), fileName }
}

/** Replaces all metadata with the backup's. A refusal is an {@link ApiError} whose `title` says why. */
export async function restoreBackup(archive: File, passphrase: string): Promise<RestoredBackup> {
  const form = new FormData()
  form.append('archive', archive)
  form.append('passphrase', passphrase)
  return (await (await send('POST', '/api/admin/backup/restore', form)).json()) as RestoredBackup
}

/** Scheduled event data snapshots (`Snapshots:*` settings); `maxAgeSeconds` 0 keeps them by count only. */
export type SnapshotSchedule = { enabled: boolean; intervalSeconds: number; retain: number; maxAgeSeconds: number }

/** This node's last snapshot since it started; `error` says why it failed, `warning` why old ones weren't deleted. */
export type SnapshotRun = {
  at: string
  succeeded: boolean
  scheduled: boolean
  id: string | null
  files: number
  copiedFiles: number
  copiedBytes: number
  snapshotsDeleted: number
  error: string | null
  warning: string | null
}

/**
 * A complete snapshot; `bytes` is what a restore downloads, `copiedFiles` what it didn't share with earlier ones.
 * `scheduled`: taken by the schedule (retention keeps scheduled and on-request ones apart); `own`: taken by this server's
 * store, not by one whose destination it took over.
 */
export type EventSnapshot = {
  id: string
  createdAt: string
  serverVersion: string | null
  scheduled: boolean
  own: boolean
  segments: number
  hotRows: number
  files: number
  bytes: number
  copiedFiles: number
  copiedBytes: number
  missingFiles: string[]
}

/**
 * `supported` is false on ClickHouse (nothing else is set then); `configured` false without a destination
 * (`Snapshots:Destination`). `currentId`: the snapshot being taken now. `snapshots`: complete ones in the destination,
 * newest first; `snapshotsError`: why it couldn't be listed; `unreadable`: manifests that couldn't be read; `recentRuns`:
 * this node's last 20 runs, newest first.
 */
export type SnapshotStatus = {
  supported: boolean
  configured: boolean
  destination: string | null
  schedule: SnapshotSchedule
  running: boolean
  currentId: string | null
  lastRun: SnapshotRun | null
  lastSuccessAt: string | null
  nextRunAt: string | null
  snapshots: EventSnapshot[]
  unreadable: string[]
  snapshotsError: string | null
  recentRuns: SnapshotRun[]
}

export const snapshotStatusQuery = queryOptions({
  queryKey: ['snapshots'],
  queryFn: () => getJson<SnapshotStatus>('/api/admin/snapshots'),
  // Follow a snapshot being taken until it ends.
  refetchInterval: (query) => (query.state.data?.running ? 2000 : false),
})

/**
 * Starts a snapshot in the background; its `id` is followed in the status (`currentId`, then `lastRun`). A refusal (one is
 * already running, no destination, ClickHouse) is an {@link ApiError}.
 */
export async function createSnapshot(): Promise<{ id: string; destination: string | null }> {
  return (await (await send('POST', '/api/admin/snapshots')).json()) as { id: string; destination: string | null }
}

/**
 * `sso`: signs in through the single sign-on provider; `ldap`: with a directory account; `windows`: with Windows sign-in.
 * `groups`: what their last such sign-in (`groupsProvider`, at `groupsUpdatedAt`) said they are in, which access
 * policies listing groups match; `groupsUpdatedAt` is null when none has recorded them.
 */
export type User = {
  id: string
  userName: string
  role: Role | null
  disabled: boolean
  sso?: boolean
  ldap?: boolean
  windows?: boolean
  groups?: string[]
  groupsUpdatedAt?: string | null
  groupsProvider?: string | null
}

export const usersQuery = queryOptions({
  queryKey: ['users'],
  queryFn: () => getJson<User[]>('/api/users'),
})

export type CreateUserRequest = { userName: string; password: string; role: Role }

export async function createUser(request: CreateUserRequest): Promise<User> {
  return (await (await send('POST', '/api/users', request)).json()) as User
}

/** Changes the role and/or enables or disables the user; omitted fields stay as they are. */
export async function updateUser(id: string, changes: { role?: Role; disabled?: boolean }): Promise<User> {
  return (await (await send('PATCH', `/api/users/${encodeURIComponent(id)}`, changes)).json()) as User
}

/** Sets a new password and signs the user out everywhere. */
export async function resetPassword(id: string, password: string): Promise<void> {
  await send('POST', `/api/users/${encodeURIComponent(id)}/password`, { password })
}

export async function deleteUser(id: string): Promise<void> {
  await send('DELETE', `/api/users/${encodeURIComponent(id)}`)
}

/**
 * An access policy (#181): its `filter` (TQL) is ANDed into every read of the callers it applies to, its
 * `hiddenAttributes` are kept from them. It applies to users of `roles`, to users in `groups` (single sign-on and directory
 * groups, as stored at their last sign-in), to `userIds` and to read keys `apiKeyIds`; never to an Admin. `problem`: why it can't be applied (its callers then read nothing).
 */
export type AccessPolicy = {
  id: number
  name: string
  description: string | null
  filter: string | null
  hiddenAttributes: string[]
  roles: Role[]
  groups: string[]
  /** The SID each Windows `DOMAIN\Group` name of `groups` was looked up as when saved (and is matched by), by name. */
  groupSids?: Record<string, string>
  userIds: string[]
  apiKeyIds: number[]
  createdAt: string
  updatedAt: string
  version: number
  problem: string | null
  /** What it lets through of metric data points (attributes, `@Name`, `@Service`, ...); null for none. */
  metricFilter?: string | null
  /** Whether it keeps metrics from its users and keys: its filter reads more than service, environment and resource attributes, and it has no metric filter. */
  metricsRefused?: boolean
}

/** `version`: the one read, so saving over someone else's change is refused (409). */
export type AccessPolicyInput = {
  name: string
  description: string | null
  filter: string | null
  metricFilter: string | null
  hiddenAttributes: string[]
  roles: Role[]
  groups: string[]
  userIds: string[]
  apiKeyIds: number[]
  version?: number
  /** Look up the SID of every Windows `DOMAIN\Group` name again, also of those the policy already holds. */
  lookUpGroupsAgain?: boolean
}

export const accessPoliciesQuery = queryOptions({
  queryKey: ['access-policies'],
  queryFn: () => getJson<AccessPolicy[]>('/api/access-policies'),
})

export async function createAccessPolicy(input: AccessPolicyInput): Promise<AccessPolicy> {
  return (await (await send('POST', '/api/access-policies', input)).json()) as AccessPolicy
}

export async function updateAccessPolicy(id: number, input: AccessPolicyInput): Promise<AccessPolicy> {
  return (await (await send('PUT', `/api/access-policies/${id}`, input)).json()) as AccessPolicy
}

export async function deleteAccessPolicy(id: number): Promise<void> {
  await send('DELETE', `/api/access-policies/${id}`)
}

export type AuditOutcome = 'success' | 'failure'

/** One audited action. `actor.name` is a snapshot (for a failed sign-in, the user name that was tried). */
export type AuditEntry = {
  id: number
  timestamp: string
  actor: { type: 'user' | 'apiKey' | 'system' | 'anonymous'; id: string | null; name: string | null }
  action: string
  target: { type: string; id: string | null; name: string | null } | null
  outcome: AuditOutcome
  details: string | null
  ipAddress: string | null
  userAgent: string | null
}

export type AuditPage = { entries: AuditEntry[]; next: number | null }

/** `action` is an action (`user.create`) or an area (`user`); `actor` and `target` match part of a name. */
export type AuditFilter = { action?: string; actor?: string; target?: string; outcome?: AuditOutcome }

export const auditPageSize = 100

/** Newest-first audit entries (Admins only), one keyset page at a time. */
export const auditInfiniteQuery = (filter: AuditFilter = {}) =>
  infiniteQueryOptions({
    queryKey: ['audit', filter],
    initialPageParam: null as number | null,
    queryFn: ({ pageParam }) => {
      const params = new URLSearchParams({ limit: String(auditPageSize) })
      for (const [key, value] of Object.entries(filter)) if (value) params.set(key, value)
      if (pageParam !== null) params.set('before', String(pageParam))
      return getJson<AuditPage>(`/api/audit?${params}`)
    },
    getNextPageParam: (last) => last.next ?? undefined,
  })

export type SpanEvent = { name: string; timestamp: string; attributes: Record<string, unknown> }

export type SpanLink = { traceId: string; spanId: string; attributes: Record<string, unknown> }

export type SpanKind = 'Unspecified' | 'Internal' | 'Server' | 'Client' | 'Producer' | 'Consumer'

export type SpanStatus = 'Unset' | 'Ok' | 'Error'

export type Span = {
  traceId: string
  spanId: string
  parentSpanId: string | null
  name: string
  kind: SpanKind
  /** ISO time, microsecond precision. */
  start: string
  durationNs: number
  status: SpanStatus
  statusMessage: string | null
  ingestedAt: string
  service: string | null
  environment: string | null
  attributes: Record<string, unknown>
  events: SpanEvent[]
  links: SpanLink[]
  resource: Record<string, string>
  apiKeyId: number | null
  /** The error group fingerprint of a span with status Error (`@ErrorGroup`). */
  errorGroup?: string | null
}

/** Spans ordered by start; `truncated` when the trace has more spans than the server returns. */
export type Trace = { traceId: string; spans: Span[]; truncated: boolean }

/** One trace in the list: root = the parentless span (else the earliest); duration = earliest start to latest end. */
export type TraceSummary = {
  traceId: string
  start: string
  durationNs: number
  rootName: string
  rootService: string | null
  spanCount: number
  errorCount: number
  hasRoot: boolean
}

export type TraceSort = 'start' | 'duration'

/** `truncated` when more traces matched than the server returned. */
export type TraceList = { traces: TraceSummary[]; truncated: boolean; from?: string; to?: string }

/** Server default page size (`TraceSearch.DefaultLimit`). */
export const traceListLimit = 100

/**
 * Traces with a span matching the TQL `filter` (span built-ins) in the time range, newest or longest first.
 * A relative range is resolved when it runs; reset it to rerun.
 */
export const tracesQuery = ({ filter = '', range = {}, sort = 'start' }: { filter?: string; range?: TimeRange; sort?: TraceSort }) =>
  queryOptions({
    queryKey: ['traces', 'list', { filter, sort, ...range }],
    queryFn: async (): Promise<TraceList> => {
      const bounds = resolveTimeRange(range)
      const params = new URLSearchParams({ limit: String(traceListLimit), sort })
      if (filter) params.set('filter', filter)
      if (bounds.from) params.set('from', bounds.from)
      if (bounds.to) params.set('to', bounds.to)
      const response = await fetch(`/api/traces?${params}`, { headers: { Accept: 'application/json' } })
      if (response.status === 401) throw new UnauthorizedError('/api/traces failed: 401')
      if (response.status === 403) throw new ForbiddenError('/api/traces failed: 403')
      const limited = await queryLimitError(response)
      if (limited) throw limited
      if (response.status === 400) {
        const problem = (await response.json().catch(() => null)) as InvalidFilterProblem | null
        const message = problem?.errors?.filter?.[0]
        if (message) throw new InvalidFilterError(message, problem?.position ?? 0, problem?.length ?? 0)
      }
      if (!response.ok) throw new Error(`/api/traces failed: ${response.status}`)
      return { ...((await response.json()) as TraceList), ...bounds }
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/** What a service map node stands for: a service, or something its calls reach that sends no spans. */
export type ServiceMapNodeKind = 'service' | 'database' | 'messaging' | 'external'

/** Calls in the range; percentile durations in nanoseconds. */
export type ServiceMapStats = { requests: number; errors: number; p50Ns: number; p95Ns: number; p99Ns: number }

/**
 * A node; `name` null is the service of spans without one. `stats` is null for a node added as the end of a call:
 * `truncated` when the map has more nodes than its limit and this one isn't among the busiest, else it has no calls of
 * its own in the range (it only calls others).
 */
export type ServiceMapNode = { name: string | null; kind: ServiceMapNodeKind; stats: ServiceMapStats | null; truncated: boolean }

/** Calls from service `source` to the node (`targetKind`, `target`). */
export type ServiceMapEdge = { source: string | null; target: string | null; targetKind: ServiceMapNodeKind; stats: ServiceMapStats }

/** Nodes and edges busiest first, over [`from`, `to`); `truncated` when the server left out others. */
export type ServiceMap = { from: string; to: string; nodes: ServiceMapNode[]; edges: ServiceMapEdge[]; truncated: boolean }

/** The services with spans in the time range and the calls between them. A relative range is resolved when it runs. */
export const serviceMapQuery = (range: TimeRange) =>
  queryOptions({
    queryKey: ['traces', 'service-map', range],
    queryFn: () => {
      const bounds = resolveTimeRange(range)
      const params = new URLSearchParams()
      if (bounds.from) params.set('from', bounds.from)
      if (bounds.to) params.set('to', bounds.to)
      return getJson<ServiceMap>(`/api/traces/service-map?${params}`)
    },
    staleTime: Infinity,
    gcTime: 0,
  })

export const isTraceId = (value: string) => /^[0-9a-f]{32}$/i.test(value)

/**
 * A trace's spans; fails with {@link NotFoundError} when no span of it is stored.
 */
export const traceQuery = (traceId: string) =>
  queryOptions({
    queryKey: ['traces', traceId.toLowerCase()],
    queryFn: () => getJson<Trace>(`/api/traces/${encodeURIComponent(traceId)}`),
  })

/**
 * Requests in a period: `rate` per second, `errorRate` the failed fraction, percentile durations in nanoseconds (the
 * last two null without requests).
 */
export type RequestStats = {
  requests: number
  rate: number
  errors: number
  errorRate: number | null
  p50Ns: number | null
  p95Ns: number | null
  p99Ns: number | null
}

/** A service or operation (`name` null: spans without a service) in the range and in the period as long before it. */
export type PerformanceRow = { name: string | null; current: RequestStats; previous: RequestStats }

/** List order of services and operations, the greatest first (`p95` is the slowest first). */
export type PerformanceSort = 'requests' | 'errors' | 'errorRate' | 'p50' | 'p95' | 'p99'

export const performanceSorts: readonly PerformanceSort[] = ['requests', 'errors', 'errorRate', 'p50', 'p95', 'p99']

/** Requests over [`from`, `to`), compared with [`previousFrom`, `from`); `truncated` when the server left out rows. */
export type ServicePerformance = { from: string; to: string; previousFrom: string; services: PerformanceRow[]; truncated: boolean }

/**
 * A service's operations, the service's own numbers (`total`) and the operation asked for's (`selected`, listed or not;
 * null when none was asked for or it has no requests in either period).
 */
export type ServiceOperations = {
  from: string
  to: string
  previousFrom: string
  service: string
  total: PerformanceRow
  selected: PerformanceRow | null
  operations: PerformanceRow[]
  truncated: boolean
}

/** Requests with a duration in [`minNs`, `maxNs`) (no upper bound when null), in the range and the previous period. */
export type LatencyBucket = { minNs: number; maxNs: number | null; current: number; previous: number }

export type ServiceLatency = {
  from: string
  to: string
  previousFrom: string
  service: string
  operation: string | null
  buckets: LatencyBucket[]
}

/** The requests of each step with any, from `start`; the rate is over the part of the step in the range. */
export type ServiceSeries = {
  from: string
  to: string
  stepSeconds: number
  service: string
  operation: string | null
  points: { start: string; stats: RequestStats }[]
}

const rangeParams = (range: TimeRange) => {
  const bounds = resolveTimeRange(range)
  const params = new URLSearchParams()
  if (bounds.from) params.set('from', bounds.from)
  if (bounds.to) params.set('to', bounds.to)
  return params
}

// A service in a path: '/' escaped too (the server reads %2F back as '/').
const servicePath = (service: string) => `/api/traces/services/${encodeURIComponent(service)}`

/**
 * Request rate, errors and latency per service in the time range and the period before it. Without a range the server
 * reads the last hour (less when its maximum range is shorter). A relative range is resolved when it runs.
 */
export const servicePerformanceQuery = (range: TimeRange, sort: PerformanceSort = 'requests') =>
  queryOptions({
    queryKey: ['traces', 'services', { ...range, sort }],
    queryFn: () => {
      const params = rangeParams(range)
      params.set('sort', sort)
      return getJson<ServicePerformance>(`/api/traces/services?${params}`)
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/**
 * The key every query of one service's page starts with (its operations, latency and series): resetting it refetches
 * them all.
 */
export const serviceQueriesKey = (service: string) => ['traces', 'services', service] as const

/**
 * As {@link servicePerformanceQuery}, per operation (span name) of one service; with `operation`, that operation's
 * numbers as `selected` too (listed or not); at most `limit` operations (the server's default when undefined).
 */
export const serviceOperationsQuery = (
  service: string,
  range: TimeRange,
  sort: PerformanceSort = 'requests',
  operation?: string,
  limit?: number,
) =>
  queryOptions({
    queryKey: [...serviceQueriesKey(service), 'operations', { ...range, sort, operation, limit }],
    queryFn: () => {
      const params = rangeParams(range)
      params.set('sort', sort)
      if (operation !== undefined) params.set('operation', operation)
      if (limit !== undefined) params.set('limit', String(limit))
      return getJson<ServiceOperations>(`${servicePath(service)}/operations?${params}`)
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/** A service's (or one operation's) latency histogram, in the range and the previous period. */
export const serviceLatencyQuery = (service: string, operation: string | undefined, range: TimeRange) =>
  queryOptions({
    queryKey: [...serviceQueriesKey(service), 'latency', { ...range, operation }],
    queryFn: () => {
      const params = rangeParams(range)
      if (operation !== undefined) params.set('operation', operation)
      return getJson<ServiceLatency>(`${servicePath(service)}/latency?${params}`)
    },
    staleTime: Infinity,
    gcTime: 0,
  })

/** A service's (or one operation's) requests over time in the range. */
export const serviceSeriesQuery = (service: string, operation: string | undefined, range: TimeRange) =>
  queryOptions({
    queryKey: [...serviceQueriesKey(service), 'series', { ...range, operation }],
    queryFn: () => {
      const params = rangeParams(range)
      if (operation !== undefined) params.set('operation', operation)
      return getJson<ServiceSeries>(`${servicePath(service)}/series?${params}`)
    },
    staleTime: Infinity,
    gcTime: 0,
  })

export type AlertOperator = '>' | '>=' | '<' | '<='

export const alertOperators: readonly AlertOperator[] = ['>', '>=', '<', '<=']

/**
 * A rule as saved. `query` is a TQL filter (matching events are counted) or a `select` with one aggregate, which may
 * `group by` properties (then each group is evaluated on its own: `alertGroupsQuery`). Durations are a number and a unit: `30s`, `5m`, `2h`, `1d`.
 */
export type AlertRuleInput = {
  title: string
  query: string
  operator: AlertOperator
  threshold: number
  window: string
  interval: string
  suppressFor: string
  muted: boolean
  /** Channels notified on fire and resolve (see `channelsQuery`). */
  channelIds: number[]
  /** Signals that narrow the query (OR within a group, AND across groups); a signal in use can't be deleted. */
  signalIds: number[]
  /**
   * `query` (the default): the query against the condition over the window. `errorGroups`: fires once for each error
   * group that is new or regressed (ignored groups never; resolved ones when they regress), listing them; it has no
   * query, condition, window, suppression or signals.
   */
  kind?: AlertRuleKind
  /** An `errorGroups` rule: only groups with occurrences from this service. */
  service?: string | null
  /** An `errorGroups` rule: only groups with occurrences from this environment. */
  environment?: string | null
  /**
   * Makes it an anomaly rule: it fires when the value deviates from its learned baseline instead of passing the
   * threshold (`operator` and `threshold` are then unused; the window is 1m to 1h). Null or left out: a threshold rule.
   */
  anomaly?: AlertAnomalyInput | null
}

export type AnomalyDirection = 'both' | 'above' | 'below'

export const anomalyDirections: readonly AnomalyDirection[] = ['both', 'above', 'below']

/** An anomaly condition: fire when the value is more than `sensitivity` spreads from what its baseline expects. */
export type AlertAnomalyInput = {
  /** N, 0.5 to 50 (default 3). */
  sensitivity?: number
  /** Default `both`. */
  direction?: AnomalyDirection
  /** History a series needs before it can fire: a duration, at least `1d` (default `14d`). */
  minHistory?: string
  /** Least deviation from the expected value that fires (default 0). */
  minDeviation?: number
}

/**
 * What the leader has learned for an anomaly rule: `pending` (not yet, or not since the query, window or signals
 * changed), `learning` (too little history: nothing fires yet), `ready`, `none` (no history) or `error`.
 */
export type AnomalyBaselineStatus = 'pending' | 'learning' | 'ready' | 'none' | 'error'

export type AlertAnomaly = Required<AlertAnomalyInput> & {
  baseline: {
    status: AnomalyBaselineStatus
    refreshedAt: string | null
    error: string | null
    /** Baselines learned: one, or one per group. */
    series: number
    /** Of those, how many have enough history to fire. */
    ready: number
    /** While learning: when the first will have enough history. */
    readyAt: string | null
    /** The latest start of what the baselines were learned from (the least history any was learned from). */
    learnedFrom: string | null
    /** A series had more history than one refresh reads: its oldest was left out. */
    shortened: boolean
    /**
     * The least history it needs now, where less than `minHistory`: no more can be read (Query:MaxRange, or
     * Storage:Archive:After for a rule read under access policies). Null where it needs all of `minHistory`.
     */
    needs: string | null
  }
}

export type AlertRuleKind = 'query' | 'errorGroups'

export type AlertState = {
  status: 'ok' | 'firing'
  lastEvaluatedAt: string | null
  lastValue: number | null
  /** Why the last evaluation failed. */
  lastError: string | null
  firingSince: string | null
  lastNotifiedAt: string | null
  /** Why the last notification failed. */
  notificationError: string | null
  /** A grouped rule's groups in brief (`capped`: more than `Alerts:MaxGroupsPerRule`); null for an ungrouped rule. */
  groups?: { count: number; firing: number; capped: boolean } | null
  /** An ungrouped anomaly rule: what its baseline expected at the last evaluation (null while learning). */
  lastExpected?: number | null
}

/** One group of a grouped rule, with its own state. */
export type AlertGroup = {
  /** Stable for the group's values. */
  id: string
  /** `@Service = checkout`; a missing value reads `(none)`. */
  name: string
  /** Each group key and its value (null when missing). */
  values: Record<string, unknown>
  status: 'ok' | 'firing'
  lastValue: number | null
  lastSeenAt: string
  firingSince: string | null
  lastNotifiedAt: string | null
  muted: boolean
  /** An anomaly rule: what the group's baseline expected at the last evaluation (null while learning). */
  lastExpected?: number | null
}

export type AlertRule = Omit<AlertRuleInput, 'anomaly'> & {
  id: number
  /** An anomaly rule's settings and baseline; null for a threshold rule. */
  anomaly?: AlertAnomaly | null
  /**
   * Who the rule reads as (#181): the user who last saved it (saving it makes it read as whoever saves). Null when it
   * reads everything, when that user is gone, and for Viewers.
   */
  runAs?: string | null
  state: AlertState
  createdAt: string
  updatedAt: string
}

export type AlertHistoryEntry = {
  id: number
  at: string
  kind: 'fired' | 'reminder' | 'resolved' | 'error' | 'test' | 'capped' | 'removed'
  value: number | null
  delivery: 'none' | 'sent' | 'failed' | 'muted' | 'suppressed'
  detail: string | null
  /** The group of a grouped rule the entry is about; null for the rule as a whole. */
  groupId?: string | null
  groupName?: string | null
}

/** Rules with their state; refreshed often so status changes show up. */
export const alertsQuery = queryOptions({
  queryKey: ['alerts'],
  queryFn: () => getJson<AlertRule[]>('/api/alerts'),
  refetchInterval: 10_000,
})

/** Newest first; only one group's entries when `group` is given. */
export const alertHistoryQuery = (id: number, group?: string) =>
  queryOptions({
    queryKey: group ? ['alerts', id, 'history', group] : ['alerts', id, 'history'],
    queryFn: () => getJson<AlertHistoryEntry[]>(`/api/alerts/${id}/history${group ? `?group=${encodeURIComponent(group)}` : ''}`),
    refetchInterval: 10_000,
  })

/** A grouped rule's groups, firing first. */
export const alertGroupsQuery = (id: number) =>
  queryOptions({
    queryKey: ['alerts', id, 'groups'],
    queryFn: () => getJson<AlertGroup[]>(`/api/alerts/${id}/groups`),
    refetchInterval: 10_000,
  })

/**
 * An anomaly rule's chart or a preview: one series per window-wide bucket (`times`: bucket starts, Unix ms) with what
 * was expected and the band around it (null where nothing is expected), and the buckets that deviate.
 */
export type AnomalyChart = {
  window: string
  sensitivity: number
  direction: AnomalyDirection
  minDeviation: number
  status: 'ready' | 'learning' | 'pending' | 'none' | 'error'
  message: string | null
  historyFrom: string | null
  readyAt: string | null
  learnedAt: string | null
  /** Where the series' baseline was learned from: later than `historyFrom` where its oldest history was left out. */
  learnedFrom: string | null
  /** The series to choose from: a grouped query's groups (an ungrouped one has one, with an empty id). */
  groups: { id: string; name: string | null }[]
  group: string | null
  points: {
    times: number[]
    values: (number | null)[]
    expected: (number | null)[]
    lower: (number | null)[]
    upper: (number | null)[]
    anomalies: boolean[]
  } | null
  /** The series' history was longer than the server reads: the oldest was left out (see `learnedFrom`). */
  shortened: boolean
  /** More groups than are learned: only those with the most history were. */
  capped: boolean
}

/** An anomaly rule's chart from its stored baselines: one group (default the first) over the last `days` (1 to 7). */
export const alertAnomalyQuery = (id: number, group: string | null, days: number) =>
  queryOptions({
    queryKey: ['alerts', id, 'anomaly', { group, days }],
    queryFn: () => {
      const params = new URLSearchParams({ days: String(days) })
      if (group) params.set('group', group)
      return getJson<AnomalyChart>(`/api/alerts/${id}/anomaly?${params}`)
    },
    refetchInterval: 60_000,
  })

export type AnomalyPreviewRequest = {
  query: string
  window: string
  anomaly: AlertAnomalyInput
  signalIds: number[]
  group?: string | null
  days?: number
}

/** Learns the baseline of a condition not saved yet from its history now, and charts it (nothing is saved). */
export async function previewAlert(request: AnomalyPreviewRequest): Promise<AnomalyChart> {
  return (await (await send('POST', '/api/alerts/preview', request)).json()) as AnomalyChart
}

/** Mutes or unmutes one group of a grouped rule (the rule's own mute silences every group). */
export async function setAlertGroupMuted(id: number, groupId: string, muted: boolean): Promise<AlertGroup> {
  return (await (await send('PUT', `/api/alerts/${id}/groups/${encodeURIComponent(groupId)}/muted`, { muted })).json()) as AlertGroup
}

/** Removes one group of a grouped rule (no resolve is sent); it starts afresh if an evaluation returns it again. */
export async function deleteAlertGroup(id: number, groupId: string): Promise<void> {
  await send('DELETE', `/api/alerts/${id}/groups/${encodeURIComponent(groupId)}`)
}

export async function createAlert(rule: AlertRuleInput): Promise<AlertRule> {
  return (await (await send('POST', '/api/alerts', rule)).json()) as AlertRule
}

export async function updateAlert(id: number, rule: AlertRuleInput): Promise<AlertRule> {
  return (await (await send('PUT', `/api/alerts/${id}`, rule)).json()) as AlertRule
}

export async function setAlertMuted(id: number, muted: boolean): Promise<AlertRule> {
  return (await (await send('PUT', `/api/alerts/${id}/muted`, { muted })).json()) as AlertRule
}

export async function deleteAlert(id: number): Promise<void> {
  await send('DELETE', `/api/alerts/${id}`)
}

/** Sends a test notification with the saved settings; resolves to the history entry (check `delivery`). */
export async function testAlert(id: number): Promise<AlertHistoryEntry> {
  return (await (await send('POST', `/api/alerts/${id}/test`)).json()) as AlertHistoryEntry
}

export const panelVisualizations = ['chart', 'table', 'value', 'pie', 'bar', 'heatmap', 'gauge', 'map'] as const

export type PanelVisualization = (typeof panelVisualizations)[number]

/** Palette names a panel colour may use (the theme's series colours, light and dark), besides `#rrggbb`. */
export const panelColorNames = ['blue', 'orange', 'teal', 'yellow', 'pink', 'green', 'purple', 'red', 'gray'] as const

/** Values from `value` up take `color` (a palette name or `#rrggbb`). */
export type PanelThreshold = { value: number; color: string }

/**
 * How a panel draws its result; every setting is optional (null or missing: the default) and kept whatever the
 * visualization. `limit`: categories a pie or bar shows (1–50); `min`/`max`: a gauge's scale; `unit`: after a value
 * or gauge's number; `colors`: series colours in order; `thresholds`: ascending value → colour steps.
 */
export type PanelOptions = {
  donut?: boolean | null
  orientation?: 'horizontal' | 'vertical' | null
  limit?: number | null
  min?: number | null
  max?: number | null
  unit?: string | null
  colors?: string[] | null
  thresholds?: PanelThreshold[] | null
}

/** Server limits (`PanelOptions`). */
export const panelMaxColors = 8
export const panelMaxThresholds = 10
export const panelMaxLimit = 50
export const panelMaxUnitLength = 16

/** One query-backed panel; its place in the grid is its index. `width` is in columns (of 12), `height` in rows. */
export type DashboardPanel = {
  title: string
  query: string
  visualization: PanelVisualization
  width: number
  height: number
  options?: PanelOptions | null
}

/** How a dashboard variable's value is chosen: typed in, from a fixed list, or from the values a query returns. */
export type VariableKind = 'text' | 'list' | 'query'

/**
 * A dashboard variable, named in panel queries as `{{name}}`. `options`: a list's values; `query`: a query variable's
 * TQL (its first column's values); `multi` and `includeAll` for lists and queries; `default`: the value(s) chosen
 * when the URL has none (empty: All, or the first value without All).
 */
export type DashboardVariable = {
  name: string
  label: string | null
  kind: VariableKind
  options: string[]
  query: string | null
  multi: boolean
  includeAll: boolean
  default: string[]
}

/** Server limits (`DashboardVariable`, `QueryVariables`). */
export const maxVariables = 20
export const maxVariableValueLength = 200
export const maxFilters = 20

/** `app = 'api'`-like text of an ad-hoc filter, for labels and messages. */
export const filterText = (filter: AdHocFilter) => `${filter.property} ${filter.operator} ${filter.value}`

/**
 * `timeRange` is the default relative range (`1h`; null = all time); `refreshInterval` is null when off. `variables`
 * left out of an update keeps the saved ones.
 */
export type DashboardInput = {
  title: string
  timeRange: RangePreset | null
  refreshInterval: string | null
  variables?: DashboardVariable[]
  panels: DashboardPanel[]
}

/** `version` goes up on every save; an update sends the one it started from, and a newer save refuses it (409). */
export type Dashboard = DashboardInput & { id: number; createdAt: string; updatedAt: string; version: number }

/** Server limits (`DashboardPanel.Columns` / `MaxHeight`). */
export const panelColumns = 12
export const panelMaxHeight = 4

/** Auto-refresh choices the server accepts. */
export const refreshIntervals = ['10s', '30s', '1m', '5m', '15m', '30m', '1h'] as const

/** `group`: selected signals in one group are ORed, the groups ANDed; null or empty = none (ANDed on its own). */
export type SignalInput = { title: string; filter: string; group?: string | null }

/**
 * A saved, shared TQL filter; selected signals narrow the Events page, dashboards and alerts (OR within a group, AND
 * across groups; see `describeSignals`).
 */
export type Signal = SignalInput & { id: number; group: string | null; createdAt: string; updatedAt: string }

export const signalsQuery = queryOptions({
  queryKey: ['signals'],
  queryFn: () => getJson<Signal[]>('/api/signals'),
})

export async function createSignal(signal: SignalInput): Promise<Signal> {
  return (await (await send('POST', '/api/signals', signal)).json()) as Signal
}

export async function updateSignal(id: number, signal: SignalInput): Promise<Signal> {
  return (await (await send('PUT', `/api/signals/${id}`, signal)).json()) as Signal
}

export async function deleteSignal(id: number): Promise<void> {
  await send('DELETE', `/api/signals/${id}`)
}

/** Most computed fields the server keeps. */
export const maxComputedFields = 100

/** `regex`: `pattern` picked out of the text property `source`; `expression`: a TQL expression. */
export type ComputedFieldKind = 'regex' | 'expression'

export type ComputedFieldInput = {
  name: string
  kind: ComputedFieldKind
  source?: string | null
  pattern?: string | null
  expression?: string | null
  description?: string | null
}

/**
 * A named value computed from each event when a query reads it (`$name` in TQL). `definition` is the field as TQL;
 * `type` what it holds (`property`: it stands for a property), null with `error` when the stored definition no longer parses.
 */
export type ComputedField = {
  id: number
  name: string
  kind: ComputedFieldKind
  source: string | null
  pattern: string | null
  expression: string | null
  description: string | null
  definition: string
  type: 'text' | 'number' | 'property' | null
  error: string | null
  createdAt: string
  updatedAt: string
}

export const computedFieldsQuery = queryOptions({
  queryKey: ['computed-fields'],
  queryFn: () => getJson<ComputedField[]>('/api/computed-fields'),
})

export async function createComputedField(field: ComputedFieldInput): Promise<ComputedField> {
  return (await (await send('POST', '/api/computed-fields', field)).json()) as ComputedField
}

export async function updateComputedField(id: number, field: ComputedFieldInput): Promise<ComputedField> {
  return (await (await send('PUT', `/api/computed-fields/${id}`, field)).json()) as ComputedField
}

/** Refused (409, {@link ApiError} `title` naming them) while signals, alert rules or dashboard panels use it. */
export async function deleteComputedField(id: number): Promise<void> {
  await send('DELETE', `/api/computed-fields/${id}`)
}

/** A result's rollup: its buckets were read from `from` (null: from the start) to `to`. */
export type RollupUse = { id: number; name: string; from: string | null; to: string }

/** Most rollups the server keeps. */
export const maxRollups = 50

export type RollupInput = {
  name: string
  query: string
  /** The bucket width: `5m`, `1h`, `1d`. */
  interval: string
  /** Days of buckets kept; null keeps them for good. */
  retainDays?: number | null
  description?: string | null
}

/**
 * Counts, sums, minimums and maximums of a `select` query per bucket of `interval`, which long-range queries read.
 * `status`: `pending` (not started), `building` (catching up), `ready`, `failing` (the last pass couldn't build it;
 * `error` says why, and each pass tries again), or `error` (`error` says why its query no longer parses); `builtTo`:
 * every bucket before it is built; `rows` and `bytes`: what its buckets take (`null` until it starts); `large`: past 1 GiB or
 * 100,000,000 rows, worth a second look at its group-by keys, interval and retention.
 */
export type Rollup = {
  id: number
  name: string
  description: string | null
  query: string
  interval: string
  retainDays: number | null
  status: 'pending' | 'building' | 'ready' | 'failing' | 'error'
  builtTo: string | null
  error: string | null
  /** Declared by a template directory applied at startup: a start that applies it overwrites edits made here. */
  managed: boolean
  createdAt: string
  updatedAt: string
  rows: number | null
  bytes: number | null
  large: boolean
}

export const rollupsQuery = queryOptions({
  queryKey: ['rollups'],
  queryFn: () => getJson<Rollup[]>('/api/rollups'),
})

export async function createRollup(rollup: RollupInput): Promise<Rollup> {
  return (await (await send('POST', '/api/rollups', rollup)).json()) as Rollup
}

export async function updateRollup(id: number, rollup: RollupInput): Promise<Rollup> {
  return (await (await send('PUT', `/api/rollups/${id}`, rollup)).json()) as Rollup
}

/** Builds the rollup's buckets again from the events stored now. */
export async function rebuildRollup(id: number): Promise<Rollup> {
  return (await (await send('POST', `/api/rollups/${id}/rebuild`)).json()) as Rollup
}

export async function deleteRollup(id: number): Promise<void> {
  await send('DELETE', `/api/rollups/${id}`)
}

/** One computed field's value for an event: JSON value, number or text, null when it has none; `error` if it can't be computed. */
export type ComputedValue = { name: string; value: unknown; error: string | null }

/** Each computed field's value for event `id` (`[]` when there are none). */
export const eventComputedQuery = (id: string) =>
  queryOptions({
    queryKey: ['event-computed', id],
    queryFn: () => getJson<ComputedValue[]>(`/api/events/${encodeURIComponent(id)}/computed`),
  })

/**
 * Signals applied to a search: `ids` go to the server, which combines their filters; `key` changes whenever one of
 * their filters does, so cached results and live streams restart.
 */
export type SelectedSignals = { ids: number[]; key: string }

export const noSignals: SelectedSignals = { ids: [], key: '' }

/** What a saved query runs as: an event filter or a `select` query (Events page), or a span filter (Traces page). */
export type SavedQueryKind = 'events' | 'aggregates' | 'traces'

/** `signalIds`: signals selected with it (events and aggregates), selected again when it runs. */
export type SavedQuery = { title: string; kind: SavedQueryKind; query: string; signalIds?: number[] }

/**
 * `shared` is fixed once created (true while sign-in is off); an update may leave it out. `version` (update only) is
 * the one the edit started from: a newer save refuses it (409).
 */
export type WorkspaceInput = {
  title: string
  shared?: boolean
  signalIds: number[]
  dashboardIds: number[]
  queries: SavedQuery[]
  version?: number
}

/**
 * A selection of signals, dashboards and saved queries. Shared ones are everyone's (Editors manage them); personal
 * ones are the caller's own. `isDefault`: the caller starts in it.
 */
export type Workspace = Required<Omit<WorkspaceInput, 'queries'>> & {
  queries: Required<SavedQuery>[]
  id: number
  canEdit: boolean
  isDefault: boolean
  createdAt: string
  updatedAt: string
}

/** Server limits (`Workspace.MaxItems` / `MaxQueries`). */
export const maxWorkspaceItems = 500
export const maxSavedQueries = 100
export const maxSavedQueryTitle = 200

export const workspacesQuery = queryOptions({
  queryKey: ['workspaces'],
  queryFn: () => getJson<Workspace[]>('/api/workspaces'),
})

export async function createWorkspace(workspace: WorkspaceInput): Promise<Workspace> {
  return (await (await send('POST', '/api/workspaces', workspace)).json()) as Workspace
}

/** Adds items to what the workspace holds, without replacing anything (so nobody's change is lost). */
export async function addToWorkspace(
  id: number,
  items: { signalIds?: number[]; dashboardIds?: number[]; queries?: SavedQuery[] },
): Promise<Workspace> {
  return (await (await send('POST', `/api/workspaces/${id}/items`, items)).json()) as Workspace
}

/** Replaces the title and lists; fails with 409 (`ApiError.status`) if it was changed since `version`. */
export async function updateWorkspace(id: number, workspace: WorkspaceInput): Promise<Workspace> {
  return (await (await send('PUT', `/api/workspaces/${id}`, workspace)).json()) as Workspace
}

export async function deleteWorkspace(id: number): Promise<void> {
  await send('DELETE', `/api/workspaces/${id}`)
}

/** The caller's default workspace (null: none). Needs sign-in. */
export async function setDefaultWorkspace(workspaceId: number | null): Promise<void> {
  await send('PUT', '/api/workspaces/default', { workspaceId })
}

export const dashboardsQuery = queryOptions({
  queryKey: ['dashboards'],
  queryFn: () => getJson<Dashboard[]>('/api/dashboards'),
})

export const dashboardQuery = (id: number) =>
  queryOptions({
    queryKey: ['dashboards', id],
    queryFn: () => getJson<Dashboard>(`/api/dashboards/${id}`),
  })

export async function createDashboard(dashboard: DashboardInput): Promise<Dashboard> {
  return (await (await send('POST', '/api/dashboards', dashboard)).json()) as Dashboard
}

/**
 * Replaces the dashboard's settings and panels (in order). Fails with 409 (`ApiError.status`) if it was saved since
 * `version`.
 */
export async function updateDashboard(id: number, dashboard: DashboardInput & { version: number }): Promise<Dashboard> {
  return (await (await send('PUT', `/api/dashboards/${id}`, dashboard)).json()) as Dashboard
}

export async function deleteDashboard(id: number): Promise<void> {
  await send('DELETE', `/api/dashboards/${id}`)
}

export type ChannelKind = 'webhook' | 'email' | 'slack' | 'teams' | 'plugin' | 'pagerduty' | 'opsgenie' | 'github' | 'jira'

export const channelKinds: readonly { kind: ChannelKind; label: string }[] = [
  { kind: 'email', label: 'Email' },
  { kind: 'slack', label: 'Slack' },
  { kind: 'teams', label: 'Microsoft Teams' },
  { kind: 'webhook', label: 'Webhook' },
  { kind: 'pagerduty', label: 'PagerDuty' },
  { kind: 'opsgenie', label: 'Opsgenie' },
  { kind: 'github', label: 'GitHub issues' },
  { kind: 'jira', label: 'Jira issues' },
  { kind: 'plugin', label: 'Plugin' },
]

export const channelKindLabel = (kind: ChannelKind) => channelKinds.find((k) => k.kind === kind)?.label ?? kind

/** The kinds that page (trigger and resolve) or open issues: they take a write-only token and templates. */
export type ApiChannelKind = 'pagerduty' | 'opsgenie' | 'github' | 'jira'

export const isApiChannelKind = (kind: ChannelKind): kind is ApiChannelKind =>
  kind === 'pagerduty' || kind === 'opsgenie' || kind === 'github' || kind === 'jira'

/** The placeholders title and body templates take (`{{name}}`). */
export const templatePlaceholders = [
  'title',
  'summary',
  'status',
  'rule.id',
  'rule.name',
  'rule.query',
  'group.id',
  'group.name',
  'value',
  'threshold',
  'condition',
  'window',
  'firingSince',
  'at',
  'link',
  'signals',
] as const

/**
 * A notification channel, shared by rules. `url`: webhook, Slack and Teams (the API address of the paging and issue
 * kinds; empty for the default, required for Jira); `secret`: webhook signing secret; `recipients`: email addresses,
 * comma or line separated; `pluginInstanceId`: the plugin instance a `plugin` channel delivers through (see
 * `pluginNotifiersQuery`). The paging and issue kinds take `token` (write-only: null keeps the saved one of the same
 * kind), `severity` (PagerDuty severity or Opsgenie priority), `project` (GitHub `owner/repo` or Jira project key),
 * `issueType` and `username` (Jira), `labels` (comma-separated) and `titleTemplate` / `bodyTemplate` (null: the default).
 */
export type ChannelInput = {
  name: string
  kind: ChannelKind
  url: string | null
  secret: string | null
  recipients: string | null
  pluginInstanceId?: number | null
  token?: string | null
  severity?: string | null
  project?: string | null
  issueType?: string | null
  labels?: string | null
  username?: string | null
  titleTemplate?: string | null
  bodyTemplate?: string | null
}

/** Settings are null for Viewers; the token is never returned, only `hasToken` (Editors). */
export type Channel = Omit<ChannelInput, 'token'> & {
  id: number
  hasToken?: boolean | null
  /** The secret a channel imported from a template still needs before it can deliver (Editors); null if none. */
  needsSecret?: 'url' | 'token' | null
  /** Rules that notify this channel. */
  ruleIds: number[]
  createdAt: string
  updatedAt: string
}

export const channelsQuery = queryOptions({
  queryKey: ['alerts', 'channels'],
  queryFn: () => getJson<Channel[]>('/api/alerts/channels'),
})

export async function createChannel(channel: ChannelInput): Promise<Channel> {
  return (await (await send('POST', '/api/alerts/channels', channel)).json()) as Channel
}

export async function updateChannel(id: number, channel: ChannelInput): Promise<Channel> {
  return (await (await send('PUT', `/api/alerts/channels/${id}`, channel)).json()) as Channel
}

/** Fails with 409 (`ApiError.title` names the rules) while rules still use it. */
export async function deleteChannel(id: number): Promise<void> {
  await send('DELETE', `/api/alerts/channels/${id}`)
}

/** Sends a test notification to the saved channel. */
export async function testChannel(id: number): Promise<{ delivered: boolean; error: string | null }> {
  return (await (await send('POST', `/api/alerts/channels/${id}/test`)).json()) as { delivered: boolean; error: string | null }
}

/** A pinned event, without its copy (`message` is cut to 500 characters). `pinnedBy` is null when sign-in was off. */
export type Pin = {
  eventId: string
  timestamp: string
  level: string
  message: string
  service: string | null
  note: string | null
  pinnedAt: string
  pinnedBy: string | null
}

/** Most recently pinned first. */
export const pinsQuery = queryOptions({
  queryKey: ['pins'],
  queryFn: () => getJson<Pin[]>('/api/pins'),
})

/** The event's pin, or null if it isn't pinned. */
export const pinQuery = (eventId: string) =>
  queryOptions({
    queryKey: ['pins', eventId],
    queryFn: async (): Promise<Pin | null> => {
      try {
        return await getJson<Pin>(`/api/pins/${encodeURIComponent(eventId)}`)
      } catch (error) {
        if (error instanceof NotFoundError) return null
        throw error
      }
    },
  })

/** Copies a stored event into the pin store. Fails (`ApiError`) if it isn't stored or is already pinned. */
export async function pinEvent(eventId: string, note: string): Promise<Pin> {
  return (await (await send('POST', '/api/pins', { eventId, note })).json()) as Pin
}

/** Deletes the pinned copy; once retention has removed the original, the event is gone. */
export async function unpinEvent(eventId: string): Promise<void> {
  await send('DELETE', `/api/pins/${encodeURIComponent(eventId)}`)
}

/** What a recorded query searched: event filters, `select` queries, or trace (span) filters. */
export type QueryHistoryKind = 'events' | 'aggregates' | 'traces'

/** A query the signed-in user ran (one history shared by everyone while sign-in is off). */
export type QueryHistoryEntry = { kind: QueryHistoryKind; query: string; ranAt: string }

const kindParams = (kinds: readonly QueryHistoryKind[]) => kinds.map((kind) => `kind=${kind}`).join('&')

/** The user's recent queries of these kinds, most recently run first. */
export const queryHistoryQuery = (kinds: readonly QueryHistoryKind[]) =>
  queryOptions({
    queryKey: ['query-history', ...kinds],
    queryFn: () => getJson<QueryHistoryEntry[]>(`/api/query-history?${kindParams(kinds)}`),
  })

/** Adds a run query to the user's history (moving it to the top). Fails (`ApiError`) unless it's valid TQL of `kind`. */
export async function recordQuery(kind: QueryHistoryKind, query: string): Promise<void> {
  await send('POST', '/api/query-history', { kind, query })
}

/** Deletes the user's recent queries of these kinds. */
export async function clearQueryHistory(kinds: readonly QueryHistoryKind[]): Promise<void> {
  await send('DELETE', `/api/query-history?${kindParams(kinds)}`)
}

/**
 * An event id as the server writes it (lower case, hyphenated) when `id` is any UUID form the server accepts
 * (upper case, no hyphens, braces, surrounding spaces), so links and cache keys agree; other text unchanged.
 */
export function canonicalEventId(id: string): string {
  const hex = id.trim().replace(/^[{(]|[})]$/g, '').replaceAll('-', '')
  if (!/^[0-9a-f]{32}$/i.test(hex)) return id
  const h = hex.toLowerCase()
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`
}

/** `string`, `secret` (write-only once saved), `number`, `boolean` or `select` (one of `options`). */
export type PluginSettingType = 'string' | 'secret' | 'number' | 'boolean' | 'select'

/** A setting each instance of a plugin has, from the plugin's manifest. */
export type PluginSetting = {
  name: string
  label: string
  type: PluginSettingType
  required: boolean
  /** The value of an instance that sets none; null: none. */
  default: string | number | boolean | null
  options: { value: string; label: string }[]
  help: string | null
}

export type PluginCapability = 'input' | 'output' | 'notifier'

/** A plugin installed on the node that answered (a folder under `Plugins:Path`). */
export type InstalledPlugin = {
  id: string
  name: string
  version: string
  description: string | null
  capabilities: PluginCapability[]
  settings: PluginSetting[]
  folder: string
}

export type PluginsInfo = {
  /** `Plugins:Enabled` on this node. */
  enabled: boolean
  /** The plugins folder on this node. */
  path: string | null
  plugins: InstalledPlugin[]
  /** Folders that couldn't be loaded, and why. */
  errors: { folder: string; error: string }[]
}

export type PluginState = 'starting' | 'running' | 'backoff' | 'failed' | 'stopped' | 'standby' | 'stopping'

/** An instance's process on the node that answered. */
export type PluginInstanceStatus = {
  state: PluginState
  restarts: number
  lastError: string | null
  lastErrorAt: string | null
  startedAt: string | null
  /** The capabilities this process runs with (no `input` off the leader). */
  capabilities: PluginCapability[]
  /** The version the plugin reported. */
  pluginVersion: string | null
}

/** Secret settings are never returned: `secretsSet` names those that have a value. */
export type PluginInstance = {
  id: number
  name: string
  pluginId: string
  /** Null when the plugin isn't installed (on this node). */
  pluginName: string | null
  capabilities: PluginCapability[]
  enabled: boolean
  settings: Record<string, string | number | boolean>
  secretsSet: string[]
  version: number
  createdAt: string
  updatedAt: string
  usedBy: { outputs: string[]; channels: string[] }
  /** Null when this node doesn't run plugins. */
  status: PluginInstanceStatus | null
}

/**
 * `settings`: name → value. A secret left out (or null) keeps its saved value and `''` removes it; any other setting left
 * out is unset (its default applies). `pluginId` can't change on update. Left out for an instance whose plugin isn't
 * installed: its settings are kept.
 */
export type PluginInstanceInput = {
  name: string
  pluginId: string
  settings?: Record<string, string | number | boolean | null>
  enabled: boolean
}

export const pluginsQuery = queryOptions({
  queryKey: ['plugins', 'installed'],
  queryFn: () => getJson<PluginsInfo>('/api/plugins'),
})

export const pluginInstancesQuery = queryOptions({
  queryKey: ['plugins', 'instances'],
  queryFn: () => getJson<{ enabled: boolean; leader: boolean; instances: PluginInstance[] }>('/api/plugins/instances'),
  refetchInterval: 5_000,
})

/** The instances an alert channel can deliver through (Editors). */
export const pluginNotifiersQuery = queryOptions({
  queryKey: ['plugins', 'notifiers'],
  queryFn: () => getJson<{ id: number; name: string; pluginName: string | null; enabled: boolean }[]>('/api/plugins/notifiers'),
})

export async function createPluginInstance(instance: PluginInstanceInput): Promise<PluginInstance> {
  return (await (await send('POST', '/api/plugins/instances', instance)).json()) as PluginInstance
}

export async function updatePluginInstance(id: number, instance: PluginInstanceInput): Promise<PluginInstance> {
  return (await (await send('PUT', `/api/plugins/instances/${id}`, instance)).json()) as PluginInstance
}

/** Fails with 409 (`ApiError.title` names them) while forwarding outputs or alert channels use it. */
export async function deletePluginInstance(id: number): Promise<void> {
  await send('DELETE', `/api/plugins/instances/${id}`)
}

/** Restarts the instance on every node (also out of `failed`). */
export async function restartPluginInstance(id: number): Promise<void> {
  await send('POST', `/api/plugins/instances/${id}/restart`)
}

/** Kinds of objects templates hold, as `GET /api/templates/export?kinds=` names them. */
export type TemplateKind = 'signals' | 'dashboards' | 'channels' | 'alerts' | 'rollups' | 'reports'

export const templateKinds: readonly { kind: TemplateKind; label: string }[] = [
  { kind: 'signals', label: 'Signals' },
  { kind: 'dashboards', label: 'Dashboards' },
  { kind: 'channels', label: 'Notification channels' },
  { kind: 'alerts', label: 'Alert rules' },
  { kind: 'rollups', label: 'Rollups' },
  { kind: 'reports', label: 'Scheduled reports' },
]

/** One changed field of an object (`panels[1].query`); null: no value. */
export type TemplateChange = { field: string; before: string | null; after: string | null }

/** `delete` only at startup: a managed rollup the template directory no longer declares (an import here never deletes). */
export type TemplateAction = 'create' | 'update' | 'unchanged' | 'skip' | 'delete'

/** What an import does (or would do) with one object; `errors` (by field) keep the whole import from being saved. */
export type TemplateItem = {
  kind: 'signal' | 'dashboard' | 'channel' | 'alert' | 'rollup' | 'report'
  name: string
  action: TemplateAction
  changes: TemplateChange[]
  warnings: string[]
  errors: Record<string, string[]>
}

export type TemplateImportResult = {
  dryRun: boolean
  createOnly: boolean
  applied: boolean
  valid: boolean
  summary: { create: number; update: number; unchanged: number; skip: number; invalid: number; delete: number }
  items: TemplateItem[]
}

/**
 * The chosen kinds as a template bundle (JSON text, as the server formats it: sorted, no secrets). Fails with 409
 * (`ApiError.title`, names in `ApiError.message`) when two objects of a kind share a name.
 */
export async function exportTemplates(kinds: readonly TemplateKind[]): Promise<string> {
  const path = `/api/templates/export?kinds=${kinds.join(',')}`
  const response = await fetch(path, { headers: { Accept: 'application/json' } })
  if (response.status === 401) throw new UnauthorizedError(`${path} failed: 401`)
  if (response.status === 403) throw new ForbiddenError(`${path} failed: 403`)
  if (!response.ok) {
    const problem = (await response.json().catch(() => null)) as { title?: string; detail?: string } | null
    throw new ApiError(problem?.detail ?? `${path} failed: ${response.status}`, {}, problem?.title, response.status)
  }
  return await response.text()
}

/**
 * Imports template documents (one per file, each a bundle or a single object). The plan or outcome comes back for a
 * valid import and for one with invalid objects (422, nothing saved); a body that isn't valid templates fails with
 * `ApiError.errors` keyed by `[file index] path`.
 */
export async function importTemplates(
  documents: readonly unknown[],
  { dryRun, createOnly }: { dryRun: boolean; createOnly: boolean },
): Promise<TemplateImportResult> {
  const params = new URLSearchParams()
  if (dryRun) params.set('dryRun', 'true')
  if (createOnly) params.set('createOnly', 'true')
  const query = params.toString()
  const path = `/api/templates/import${query ? `?${query}` : ''}`
  const response = await fetch(path, {
    method: 'POST',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json', ...csrfHeaders },
    body: JSON.stringify(documents),
  })
  if (response.ok || response.status === 422) return (await response.json()) as TemplateImportResult
  if (response.status === 401) throw new UnauthorizedError(`POST ${path} failed: 401`)
  if (response.status === 403) throw new ForbiddenError(`POST ${path} failed: 403`)
  const problem = (await response.json().catch(() => null)) as { title?: string; errors?: Record<string, string[]> } | null
  throw new ApiError(`POST ${path} failed: ${response.status}`, problem?.errors, problem?.title, response.status)
}

export type ErrorGroupStatus = 'unresolved' | 'resolved' | 'ignored'

/** The list's status tab; `unresolved` includes regressed groups and ignores that ran out. */
export type ErrorGroupStatusFilter = ErrorGroupStatus | 'all'

export type ErrorGroupSort = 'lastSeen' | 'firstSeen' | 'count'

/** An error group: exceptions (or span errors) with one fingerprint, with its occurrences in the range. */
export type ErrorGroup = {
  fingerprint: string
  title: string
  type: string | null
  /** The top frame (events) or span name (spans). */
  culprit: string | null
  source: 'event' | 'span'
  status: ErrorGroupStatus
  /** Unresolved because it occurred again after it was resolved. */
  regressed: boolean
  count: number
  events: number
  spans: number
  firstSeen: string
  /** Null when it has no occurrence in the range. */
  lastSeen: string | null
  services: string[]
  sampleEventId: string | null
  sampleTraceId: string | null
  sampleSpanId: string | null
  /** Occurrences per bucket over the range, oldest first. */
  trend: number[]
  resolvedAt: string | null
  ignoredUntil: string | null
  regressedAt: string | null
  statusChangedAt: string | null
  statusChangedBy: string | null
}

export type ErrorGroupPage = {
  groups: ErrorGroup[]
  from: string
  to: string
  bucketSeconds: number
  /** Groups matching the status and text, before the limit. */
  total: number
  /** Groups in the range by status. */
  counts: Record<ErrorGroupStatus, number>
  /** More groups had occurrences than one list reads; these are of the most recently seen. */
  truncated: boolean
}

export type ErrorGroupDetail = {
  group: ErrorGroup
  from: string
  to: string
  bucketSeconds: number
  sampleEvent: LogEvent | null
  sampleSpan: Span | null
}

export type ErrorGroupsRequest = {
  status?: ErrorGroupStatusFilter
  sort?: ErrorGroupSort
  q?: string
  service?: string
  range?: TimeRange
}

/** Default range of the Errors page (the server's too). */
export const defaultErrorRange: RangePreset = '24h'

/** Server's list limit (`ErrorEndpoints.DefaultLimit`). */
export const errorGroupLimit = 50

const errorBounds = (range: TimeRange = {}) => {
  const bounds = resolveTimeRange(range.range || range.from || range.to ? range : { range: defaultErrorRange })
  const params = new URLSearchParams()
  if (bounds.from) params.set('from', bounds.from)
  if (bounds.to) params.set('to', bounds.to)
  return params
}

export type MetricType = 'gauge' | 'sum' | 'histogram'

/** One metric with a data point in the range: what its newest points say about it. */
export type MetricInfo = {
  name: string
  type: MetricType
  unit: string | null
  description: string | null
  /** `Delta`, `Cumulative` or `Unspecified` (gauges). */
  temporality: string
  monotonic: boolean
  points: number
  lastSeen: string
}

/** `GET /api/metrics`: the metrics, and whether more matched than the limit. */
export type MetricList = { metrics: MetricInfo[]; truncated: boolean }

/** Attribute and resource attribute names on a metric's newest data points. */
export type MetricAttributes = { attributes: string[]; resource: string[] }

/** Error groups with occurrences in the range, as the Errors page lists them. A relative range resolves when it runs. */
export const errorGroupsQuery = ({ status = 'unresolved', sort = 'lastSeen', q = '', service = '', range = {} }: ErrorGroupsRequest) =>
  queryOptions({
    queryKey: ['errors', 'list', { status, sort, q, service, ...range }],
    queryFn: () => {
      const params = errorBounds(range)
      params.set('status', status)
      params.set('sort', sort)
      params.set('limit', String(errorGroupLimit))
      if (q.trim()) params.set('q', q.trim())
      if (service.trim()) params.set('service', service.trim())
      return getJson<ErrorGroupPage>(`/api/errors?${params}`)
    },
    placeholderData: keepPreviousData,
  })

/** One group with its latest event (or span); fails with {@link NotFoundError} for a group never stored. */
export const errorGroupQuery = (fingerprint: string, range: TimeRange = {}) =>
  queryOptions({
    queryKey: ['errors', fingerprint, { ...range }],
    queryFn: async () => parseJson<ErrorGroupDetail>(await getText(`/api/errors/${encodeURIComponent(fingerprint)}?${errorBounds(range)}`)),
    structuralSharing: false,
  })

/** Resolves, ignores (for good or until `ignoredUntil`) or reopens a group; Editors only. */
export async function setErrorGroupStatus(
  fingerprint: string,
  status: ErrorGroupStatus,
  ignoredUntil?: string,
): Promise<Pick<ErrorGroup, 'fingerprint' | 'status' | 'regressed' | 'resolvedAt' | 'ignoredUntil' | 'regressedAt' | 'statusChangedAt' | 'statusChangedBy'>> {
  const response = await send('PUT', `/api/errors/${encodeURIComponent(fingerprint)}/status`, { status, ignoredUntil: ignoredUntil ?? null })
  return (await response.json()) as Awaited<ReturnType<typeof setErrorGroupStatus>>
}

export const isErrorFingerprint = (value: string) => /^[0-9a-f]{16}$/.test(value)

/** The TQL filter for a group's occurrences (events, or spans on the Traces page). */
export const errorGroupFilter = (fingerprint: string) => `@ErrorGroup = '${fingerprint}'`

/** Metrics with a data point in the range, by name then type (`GET /api/metrics`). */
export const metricsQuery = (range: TimeRange = {}) =>
  queryOptions({
    queryKey: ['metrics', 'list', range],
    queryFn: () => getJson<MetricList>(`/api/metrics?${rangeParams(range)}`),
  })

/** A metric's attribute names, for its filter and group by (`GET /api/metrics/attributes`). */
export const metricAttributesQuery = (name: string, range: TimeRange = {}) =>
  queryOptions({
    queryKey: ['metrics', 'attributes', name, range],
    queryFn: () => {
      const params = rangeParams(range)
      params.set('name', name)
      return getJson<MetricAttributes>(`/api/metrics/attributes?${params}`)
    },
  })

/** One service's profile type (sample type and unit) in the range; `service` is `null` for samples without one. */
export type ProfileTypeInfo = {
  service: string | null
  type: string
  unit: string
  /** Profiles that started in the range. */
  profiles: number
  /** Their samples' values summed. */
  total: number
  /** When the newest of them started. */
  lastSeen: string
}

/** `GET /api/profiles/types`: the types, and whether more matched than the limit. */
export type ProfileTypeList = { types: ProfileTypeInfo[]; truncated: boolean }

/** A flame graph node: `name` indexes `names`; `parent` is the parent's index (`-1` for the root). */
export type FlameNode = { name: number; parent: number; total: number; self: number }

/** A function's value where it is the leaf (`self`) and on any stack, counted once per stack (`total`). */
export type FunctionValue = { name: number; self: number; total: number }

/**
 * `GET /api/profiles/flamegraph`: the merged call tree, its nodes in pre-order (children by name) from the root
 * (`total`), and the functions with the most self value. `truncated`: small subtrees or stacks were left out. A
 * left-out subtree's value stays in its parent's `total` but not its `self` (it is the total less the self and the
 * kept children's totals); stacks past the stack limit count in the root's `self`.
 */
export type FlameGraph = { names: string[]; nodes: FlameNode[]; total: number; truncated: boolean; functions: FunctionValue[] }

/** `GET /api/profiles/series`: values summed per `step` (seconds) by when each profile started. */
export type ProfileSeries = { step: number; points: { time: string; value: number }[] }

/** What a flame graph or series reads: `type` is `sample type:unit`, e.g. `cpu:nanoseconds`. */
export type ProfileFilter = { type: string; service?: string; traceId?: string; spanId?: string; range: TimeRange }

const profileParams = ({ type, service, traceId, spanId, range }: ProfileFilter) => {
  const params = rangeParams(range)
  params.set('type', type)
  if (service !== undefined) params.set('service', service)
  if (traceId !== undefined) params.set('traceId', traceId)
  if (spanId !== undefined) params.set('spanId', spanId)
  return params
}

/** Services and profile types with a profile in the range (`GET /api/profiles/types`). */
export const profileTypesQuery = (range: TimeRange = {}) =>
  queryOptions({
    queryKey: ['profiles', 'types', range],
    queryFn: () => getJson<ProfileTypeList>(`/api/profiles/types?${rangeParams(range)}`),
  })

/** The flame graph of the profiles overlapping the range (`GET /api/profiles/flamegraph`). */
export const flameGraphQuery = (filter: ProfileFilter) =>
  queryOptions({
    queryKey: ['profiles', 'flamegraph', filter],
    queryFn: () => getJson<FlameGraph>(`/api/profiles/flamegraph?${profileParams(filter)}`),
  })

/** The values over time of the profiles started in the range (`GET /api/profiles/series`). */
export const profileSeriesQuery = (filter: ProfileFilter) =>
  queryOptions({
    queryKey: ['profiles', 'series', filter],
    queryFn: () => getJson<ProfileSeries>(`/api/profiles/series?${profileParams(filter)}`),
  })

/**
 * A tenant as the super-admins' console shows it. `status` is on the node that answered (`error` says why it failed,
 * `nextAttemptAt` when it is tried again); `errors` counts what it logged since it last started there. `overview` is null
 * while it isn't running.
 */
export type Tenant = {
  slug: string
  name: string
  url: string
  state: 'provisioning' | 'adopting' | 'active' | 'disabled' | 'deleting'
  status: 'stopped' | 'starting' | 'running' | 'failed'
  error: string | null
  nextAttemptAt: string | null
  storageProvider: string
  metadataProvider: string
  createdAt: string
  stateChangedAt: string
  errors: number
  lastErrorAt: string | null
  overview: { users: number; events: number; storageBytes: number; eventsPerMinute: number; lastEventAt: string | null } | null
}

/** `limit`: the most tenants there can be; null without one. */
export type TenantList = { tenants: Tenant[]; limit: number | null }

const isChanging = ({ state, status }: Tenant) => status === 'starting' || state === 'provisioning' || state === 'adopting' || state === 'deleting'

export const tenantsQuery = queryOptions({
  queryKey: ['tenants'],
  queryFn: () => getJson<TenantList>('/api/tenants'),
  refetchInterval: (query) => (query.state.data?.tenants.some(isChanging) ? 3_000 : 30_000),
})

const tenantPath = (slug: string) => `/api/tenants/${encodeURIComponent(slug)}`

/** Creates a tenant with its first Admin; answers once it runs. */
export async function createTenant(request: { slug: string; name: string; admin: Credentials }): Promise<Tenant> {
  return (await (await send('POST', '/api/tenants', request)).json()) as Tenant
}

export async function renameTenant(slug: string, name: string): Promise<void> {
  await send('PUT', tenantPath(slug), { name })
}

export async function changeTenant(slug: string, action: 'disable' | 'enable'): Promise<void> {
  await send('POST', `${tenantPath(slug)}/${action}`)
}

export async function addTenantAdmin(slug: string, admin: Credentials): Promise<void> {
  await send('POST', `${tenantPath(slug)}/admins`, admin)
}

/** Deletes a disabled tenant with all of its data. */
export async function deleteTenant(slug: string): Promise<void> {
  await send('DELETE', `${tenantPath(slug)}?confirm=${encodeURIComponent(slug)}`)
}

/** After the right password of one with two-factor sign-in: send `challenge` back with their code, within `expiresInSeconds`. */
/** `recoveryCodeOnly`: their app was left behind by a moved registry; only a recovery code signs them in. */
export type ConsoleChallenge = { challenge: string; expiresInSeconds: number; recoveryCodeOnly?: boolean }

/** Signs a super-admin in to the console with their password; with two-factor sign-in, asks for the code next. */
export const consoleLogin = (credentials: Credentials) => postAuth<ConsoleUser | ConsoleChallenge>('/api/console/session', credentials)

/**
 * The code (of the authenticator app, or a recovery code) after the password. Fails with `AuthError` 401 for a wrong one, or
 * 400 with `errors.challenge` once the challenge ran out: then the password again.
 */
export const consoleTwoFactorLogin = (request: { challenge: string; code: string }) =>
  postAuth<ConsoleUser>('/api/console/session/two-factor', request)

export async function consoleLogout(): Promise<void> {
  await send('DELETE', '/api/console/session')
}

/** A new key for an authenticator app: `qrCode` is an SVG image of `uri`; `key` is typed in instead. Saved by {@link enableTwoFactor}. */
export type TwoFactorSetup = { setupToken: string; key: string; uri: string; qrCode: string }

export async function startTwoFactorSetup(): Promise<TwoFactorSetup> {
  return getJson<TwoFactorSetup>('/api/console/two-factor/setup')
}

/** Recovery codes, shown once: each signs in once in place of a code. */
export type RecoveryCodes = { recoveryCodes: string[] }

/** Turns two-factor sign-in on, or replaces the app (then `currentCode`, of the old one or a recovery code, is needed). */
export async function enableTwoFactor(request: { setupToken: string; code: string; currentCode?: string }): Promise<RecoveryCodes> {
  return (await (await send('PUT', '/api/console/two-factor', request)).json()) as RecoveryCodes
}

export async function newRecoveryCodes(code: string): Promise<RecoveryCodes> {
  return (await (await send('POST', '/api/console/two-factor/recovery-codes', { code })).json()) as RecoveryCodes
}

export async function disableTwoFactor(code: string): Promise<void> {
  await send('POST', '/api/console/two-factor/disable', { code })
}

/** Another super-admin's: they sign in with the password alone again. */
export async function resetSuperAdminTwoFactor(id: number): Promise<void> {
  await send('DELETE', `/api/console/super-admins/${id}/two-factor`)
}

/**
 * `external`: made by single sign-on, which signs them in; they have no password. `twoFactor`: signs in with a code of an
 * authenticator app too. `mustSetUpTwoFactor`: theirs was left behind by a moved registry, and they set it up again with a
 * recovery code (or are reset).
 */
export type SuperAdmin = {
  id: number
  userName: string
  createdAt: string
  external?: boolean
  twoFactor?: boolean
  mustSetUpTwoFactor?: boolean
}

export const superAdminsQuery = queryOptions({
  queryKey: ['console', 'super-admins'],
  queryFn: () => getJson<SuperAdmin[]>('/api/console/super-admins'),
})

export async function createSuperAdmin(credentials: Credentials): Promise<SuperAdmin> {
  return (await (await send('POST', '/api/console/super-admins', credentials)).json()) as SuperAdmin
}

/** Ends their sessions and access tokens. */
export async function setSuperAdminPassword(id: number, password: string): Promise<void> {
  await send('PUT', `/api/console/super-admins/${id}/password`, { password })
}

export async function removeSuperAdmin(id: number): Promise<void> {
  await send('DELETE', `/api/console/super-admins/${id}`)
}

/** The signed-in super-admin's own access tokens (`tts_…`). */
export const consoleTokensQuery = queryOptions({
  queryKey: ['console', 'tokens'],
  queryFn: () => getJson<AccessToken[]>('/api/console/tokens'),
})

export async function createConsoleToken(request: { name: string; expiresInDays: number }): Promise<CreatedAccessToken> {
  return (await (await send('POST', '/api/console/tokens', request)).json()) as CreatedAccessToken
}

export async function revokeConsoleToken(id: number): Promise<void> {
  await send('DELETE', `/api/console/tokens/${id}`)
}

/** What super-admins did, newest first. */
export const consoleAuditQuery = infiniteQueryOptions({
  queryKey: ['console', 'audit'],
  initialPageParam: null as number | null,
  queryFn: ({ pageParam }) =>
    getJson<AuditPage>(`/api/console/audit?limit=${auditPageSize}${pageParam === null ? '' : `&before=${pageParam}`}`),
  getNextPageParam: (last) => last.next ?? undefined,
})
