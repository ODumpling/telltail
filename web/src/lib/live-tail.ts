import { useEffect, useRef, useState } from 'react'
import type { HubConnection, ISubscription } from '@microsoft/signalr'
import { noSignals, type LogEvent, type SelectedSignals } from '@/lib/api'

/**
 * One push from the server: newly stored events matching the filter, and how many stored events it skipped since the
 * last push because we fell behind (counted before filtering, so not all of them would have matched).
 */
export type LiveBatch = { events: LogEvent[]; dropped: number }

export type LiveStatus = 'off' | 'connecting' | 'live' | 'reconnecting' | 'error'

/** Most rows the Events list keeps in live mode; older ones fall off the bottom. */
export const liveRowCap = 1000

/**
 * The `/hubs/tail` connection. Sends the CSRF header on its HTTP requests (negotiate, long polling). The client
 * library loads on first use.
 */
export async function createTailConnection(): Promise<HubConnection> {
  const { HubConnectionBuilder, LogLevel } = await import('@microsoft/signalr')
  return new HubConnectionBuilder()
    .withUrl('/hubs/tail', { headers: { 'X-TellTail-Csrf': '1' } })
    .withAutomaticReconnect()
    .configureLogging(LogLevel.None)
    .build()
}

/**
 * Streams newly stored events matching the TQL `filter` (all when empty) and the selected `signals` (combined by the
 * server, as for searches) while `enabled`; a new filter or signal selection starts a new stream. `onSubscribed` runs
 * once the server is sending (again, after a reconnect), so the caller can reload history without a gap; `onBatch`
 * gets every push after that.
 */
export function useLiveTail(
  enabled: boolean,
  filter: string,
  signals: SelectedSignals,
  handlers: { onSubscribed: () => void; onBatch: (batch: LiveBatch) => void },
): LiveStatus {
  const signalIds = signals.ids.join(',')
  const [status, setStatus] = useState<Exclude<LiveStatus, 'off'>>('connecting')
  const handlersRef = useRef(handlers)
  useEffect(() => {
    handlersRef.current = handlers
  })

  useEffect(() => {
    if (!enabled) return
    let disposed = false
    let subscription: ISubscription<LiveBatch> | undefined
    let connection: HubConnection | undefined
    const update = (next: Exclude<LiveStatus, 'off'>) => {
      if (!disposed) setStatus(next)
    }

    const subscribe = (connection: HubConnection) => {
      subscription?.dispose()
      let subscribed = false
      const ids = signalIds ? signalIds.split(',').map(Number) : null
      subscription = connection.stream<LiveBatch>('Tail', filter || null, ids).subscribe({
        next: (batch) => {
          if (disposed) return
          if (subscribed) return handlersRef.current.onBatch(batch)
          // The first (empty) push says the server is sending.
          subscribed = true
          update('live')
          handlersRef.current.onSubscribed()
        },
        // A dropped connection ends the stream too; reconnecting (if it does) resubscribes.
        error: () => update(connection.state === 'Reconnecting' ? 'reconnecting' : 'error'),
        complete: () => update('error'),
      })
    }

    update('connecting')
    const start = async () => {
      const created = await createTailConnection()
      if (disposed) return
      connection = created
      created.onreconnecting(() => update('reconnecting'))
      created.onreconnected(() => subscribe(created))
      created.onclose(() => update('error'))
      await created.start()
      if (!disposed) subscribe(created)
    }
    start().catch(() => update('error'))

    return () => {
      disposed = true
      subscription?.dispose()
      void connection?.stop()
    }
  }, [enabled, filter, signalIds, signals.key])

  return enabled ? status : 'off'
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
 * or signals change.
 */
export function useLiveEvents(
  enabled: boolean,
  filter: string,
  paused: boolean,
  onSubscribed: () => void,
  signals: SelectedSignals = noSignals,
) {
  const [rows, setRows] = useState<LogEvent[]>([])
  const [waiting, setWaiting] = useState(0)
  const [dropped, setDropped] = useState(0)
  const pending = useRef<LogEvent[]>([])
  const arrived = useRef(0)
  const droppedTotal = useRef(0)

  const status = useLiveTail(enabled, filter, signals, {
    // History is reloaded from here on, so earlier streamed rows would only duplicate it.
    onSubscribed: () => {
      pending.current = []
      arrived.current = 0
      setRows([])
      setWaiting(0)
      onSubscribed()
    },
    onBatch: (batch) => {
      pending.current.push(...batch.events)
      if (pending.current.length > liveRowCap) pending.current = pending.current.slice(-liveRowCap)
      arrived.current += batch.events.length
      droppedTotal.current += batch.dropped
    },
  })

  useEffect(() => {
    if (!enabled) return
    const timer = setInterval(() => {
      setDropped(droppedTotal.current)
      if (paused) {
        setWaiting(arrived.current)
        return
      }
      if (pending.current.length === 0) return
      // Arrival order; the newest goes on top.
      const incoming = pending.current.reverse()
      pending.current = []
      arrived.current = 0
      setWaiting(0)
      setRows((current) => mergeNewestFirst(incoming, current))
    }, liveFlushMs)
    return () => clearInterval(timer)
  }, [enabled, paused])

  useEffect(
    () => () => {
      pending.current = []
      arrived.current = 0
      droppedTotal.current = 0
      setRows([])
      setWaiting(0)
      setDropped(0)
    },
    [enabled, filter, signals.key],
  )

  return { status, rows, waiting, dropped }
}
