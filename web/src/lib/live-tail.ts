import { useCallback, useEffect, useRef, useState } from 'react'
import type { HubConnection, HubMessage, ILogger, ISubscription, JsonHubProtocol } from '@microsoft/signalr'
import { noSignals, type LogEvent, type SelectedSignals } from '@/lib/api'
import { keepsExactIntegers, parseJson } from '@/lib/json'

/**
 * One push from the server: newly stored events matching the filter, and how many stored events it skipped since the
 * last push because we fell behind (counted before filtering, so not all of them would have matched).
 */
export type LiveBatch = { events: LogEvent[]; dropped: number }

export type LiveStatus = 'off' | 'connecting' | 'live' | 'reconnecting' | 'error'

/**
 * Why the server refused or ended a stream, when it said (a hub error's message, such as signals too large to run
 * together); the client's own wording around it is dropped.
 */
export function streamErrorReason(error: unknown): string | undefined {
  const message = error instanceof Error ? error.message : undefined
  return message?.match(/HubException: ([\s\S]+)$/)?.[1]
}

/** Most rows the Events list keeps in live mode; older ones fall off the bottom. */
export const liveRowCap = 1000

// Ends each JSON hub protocol message.
const recordSeparator = '\x1e'

// An integer value of 16 digits or more (2^53 has 16), as the server writes JSON: no spaces, not in a string (but a
// string may hold this text too, which only costs a needless re-read).
const longInteger = /[:,[]-?\d{16,}[,}\]]/

// MessageType.StreamItem (the library loads on first use, so its enum isn't imported here).
const streamItem = 2

/**
 * SignalR's JSON hub protocol, except that an integer beyond 2^53 in a streamed event's attributes keeps its exact
 * digits, as {@link parseJson} keeps them for the REST API: plain `JSON.parse` rounds them. Everything else (and every
 * check, such as throwing on a malformed message) is the base protocol's; a message is read again only when it has a
 * long integer and the browser can keep one.
 */
export function exactJsonHubProtocol(Base: typeof JsonHubProtocol): JsonHubProtocol {
  return new (class extends Base {
    override parseMessages(input: string, logger: ILogger): HubMessage[] {
      const checked = super.parseMessages(input, logger)
      if (!keepsExactIntegers || !longInteger.test(input)) return checked
      // The base protocol skips records by type alone, so the records of the types it kept are its messages, in order.
      const kept = new Set(checked.map((message) => message.type))
      const exact = input
        .split(recordSeparator)
        .slice(0, -1)
        .map((record) => parseJson<HubMessage>(record))
        .filter((message) => kept.has(message.type))
      checked.forEach((message, i) => {
        const events = message.type === streamItem && (message.item as Partial<LiveBatch> | null)?.events
        const exactEvents = (exact[i] as { item?: Partial<LiveBatch> }).item?.events
        if (!Array.isArray(events) || !Array.isArray(exactEvents)) return
        events.forEach((event, j) => {
          if (event && exactEvents[j]) event.attributes = exactEvents[j].attributes
        })
      })
      return checked
    }
  })()
}

/**
 * The `/hubs/tail` connection. Sends the CSRF header on its HTTP requests (negotiate, long polling). The client
 * library loads on first use.
 */
export async function createTailConnection(): Promise<HubConnection> {
  const { HubConnectionBuilder, JsonHubProtocol, LogLevel } = await import('@microsoft/signalr')
  return new HubConnectionBuilder()
    .withUrl('/hubs/tail', { headers: { 'X-TellTail-Csrf': '1' } })
    .withHubProtocol(exactJsonHubProtocol(JsonHubProtocol))
    .withAutomaticReconnect()
    .configureLogging(LogLevel.None)
    .build()
}

/**
 * Streams newly stored events matching the TQL `filter` (all when empty) and the selected `signals` (combined by the
 * server, as for searches) while `enabled`. The connection stays open while `enabled`; a new filter or signal
 * selection starts a new stream on it. The stream waits while `ready` is false (the caller is still checking the
 * filter). `onSubscribed` runs once the server is sending (again, after a reconnect or a new filter), so the caller
 * can reload history without a gap; `onBatch` gets every push after that. `reason`: why the server refused or ended the
 * stream, when the status is `error` and it said.
 */
export function useLiveTail(
  enabled: boolean,
  filter: string,
  signals: SelectedSignals,
  handlers: { onSubscribed: () => void; onBatch: (batch: LiveBatch) => void },
  ready = true,
): { status: LiveStatus; reason?: string } {
  const signalIds = signals.ids.join(',')
  const [status, setStatus] = useState<Exclude<LiveStatus, 'off'>>('connecting')
  const [reason, setReason] = useState<string>()
  const [connection, setConnection] = useState<HubConnection>()
  // Bumped on reconnect: the old stream ended with the old transport.
  const [round, setRound] = useState(0)
  const handlersRef = useRef(handlers)
  useEffect(() => {
    handlersRef.current = handlers
  })

  useEffect(() => {
    if (!enabled) return
    let disposed = false
    let created: HubConnection | undefined
    const update = (next: Exclude<LiveStatus, 'off'>) => {
      if (!disposed) setStatus(next)
    }

    update('connecting')
    const start = async () => {
      created = await createTailConnection()
      if (disposed) return
      const started = created
      started.onreconnecting(() => update('reconnecting'))
      started.onreconnected(() => {
        if (!disposed) setRound((r) => r + 1)
      })
      started.onclose(() => update('error'))
      await started.start()
      if (!disposed) setConnection(started)
    }
    start().catch(() => update('error'))

    return () => {
      disposed = true
      setConnection(undefined)
      void created?.stop()
    }
  }, [enabled])

  useEffect(() => {
    // While reconnecting (or closed), keep that status; reconnecting bumps `round`, which runs this again.
    if (connection?.state !== 'Connected') return
    let disposed = false
    const update = (next: Exclude<LiveStatus, 'off'>, why?: string) => {
      if (disposed) return
      setStatus(next)
      setReason(why)
    }

    update('connecting')
    if (!ready) return
    let subscribed = false
    const ids = signalIds ? signalIds.split(',').map(Number) : null
    const subscription: ISubscription<LiveBatch> = connection.stream<LiveBatch>('Tail', filter || null, ids).subscribe({
      next: (batch) => {
        if (disposed) return
        if (subscribed) return handlersRef.current.onBatch(batch)
        // The first (empty) push says the server is sending.
        subscribed = true
        update('live')
        handlersRef.current.onSubscribed()
      },
      // A dropped connection ends the stream too; reconnecting (if it does) resubscribes. Otherwise the server
      // refused or ended the stream.
      error: (error) => (connection.state === 'Reconnecting' ? update('reconnecting') : update('error', streamErrorReason(error))),
      complete: () => update('error'),
    })

    return () => {
      disposed = true
      subscription.dispose()
    }
  }, [connection, round, ready, filter, signalIds, signals.key])

  return enabled ? { status, reason: status === 'error' ? reason : undefined } : { status: 'off' }
}

/** Newest first: `top` above `rest`, without duplicates, at most `cap` rows. */
export function mergeNewestFirst(top: LogEvent[], rest: LogEvent[], cap = liveRowCap): LogEvent[] {
  const merged: LogEvent[] = []
  const seen = new Set<string>()
  for (const row of [top, rest].flat()) {
    if (merged.length >= cap) break
    if (seen.has(row.id)) continue
    seen.add(row.id)
    merged.push(row)
  }
  return merged
}

/** How often streamed events are added to the list, so high rates don't re-render on every push. */
export const liveFlushMs = 250

/**
 * Live tail state for the Events list: `rows` (newest first, capped) grows every {@link liveFlushMs} while not
 * `paused`; while paused, arrivals wait (the newest {@link liveRowCap}) and `waiting` counts them. `dropped` counts
 * events the server skipped because we fell behind. Everything resets when live mode is turned off or the filter
 * or signals change. A (re)subscription while paused leaves the view as it is: `behind` is set (events stored while
 * the stream was down aren't counted) and `onSubscribed` runs on `resume()` instead.
 */
export function useLiveEvents(
  enabled: boolean,
  filter: string,
  paused: boolean,
  onSubscribed: () => void,
  signals: SelectedSignals = noSignals,
  ready = true,
) {
  const [rows, setRows] = useState<LogEvent[]>([])
  const [waiting, setWaiting] = useState(0)
  const [dropped, setDropped] = useState(0)
  const [behind, setBehind] = useState(false)
  // Read by callbacks and the timer, which may run before `behind` re-renders.
  const behindRef = useRef(false)
  const markBehind = (value: boolean) => {
    behindRef.current = value
    setBehind(value)
  }
  const pending = useRef<LogEvent[]>([])
  const arrived = useRef(0)
  const droppedTotal = useRef(0)
  const latest = useRef({ paused, onSubscribed })
  useEffect(() => {
    latest.current = { paused, onSubscribed }
  })

  // History is reloaded from here on, so earlier streamed rows would only duplicate it.
  const reload = useCallback(() => {
    pending.current = []
    arrived.current = 0
    behindRef.current = false
    setRows([])
    setWaiting(0)
    setBehind(false)
    latest.current.onSubscribed()
  }, [])

  const { status, reason } = useLiveTail(
    enabled,
    filter,
    signals,
    {
      onSubscribed: () => (latest.current.paused ? markBehind(true) : reload()),
      onBatch: (batch) => {
        pending.current.push(...batch.events)
        if (pending.current.length > liveRowCap) pending.current = pending.current.slice(-liveRowCap)
        arrived.current += batch.events.length
        droppedTotal.current += batch.dropped
      },
    },
    ready,
  )

  useEffect(() => {
    if (!enabled) return
    const timer = setInterval(() => {
      setDropped(droppedTotal.current)
      if (paused) {
        setWaiting(arrived.current)
        return
      }
      // Resumed after a (re)subscription while paused (in case resume() ran before it was known).
      if (behindRef.current) return reload()
      if (pending.current.length === 0) return
      // Arrival order; the newest goes on top.
      const incoming = pending.current.reverse()
      pending.current = []
      arrived.current = 0
      setWaiting(0)
      setRows((current) => mergeNewestFirst(incoming, current))
    }, liveFlushMs)
    return () => clearInterval(timer)
  }, [enabled, paused, reload])

  useEffect(
    () => () => {
      pending.current = []
      arrived.current = 0
      droppedTotal.current = 0
      setRows([])
      setWaiting(0)
      setDropped(0)
      markBehind(false)
    },
    [enabled, filter, signals.key],
  )

  // Call when unpausing: catches up after a (re)subscription while paused.
  const resume = () => {
    if (behindRef.current) reload()
  }

  return { status, reason, rows, waiting, dropped, behind, resume }
}
