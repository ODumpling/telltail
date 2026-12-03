import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { LogEvent } from '@/lib/api'
import { liveRowCap, mergeNewestFirst, type LiveBatch } from '@/lib/live-tail'

/** The fake `/hubs/tail` connection the page builds; `push` sends a batch to the open stream. */
const hub = vi.hoisted(() => {
  type Observer = { next: (batch: unknown) => void; error: (e: unknown) => void; complete: () => void }
  const state = {
    observer: undefined as Observer | undefined,
    started: 0,
    stopped: 0,
    push: (batch: unknown) => state.observer?.next(batch),
  }
  const connection = {
    state: 'Connected',
    start: async () => void state.started++,
    stop: async () => void state.stopped++,
    stream: () => ({
      subscribe: (observer: Observer) => {
        state.observer = observer
        return { dispose: () => (state.observer = undefined) }
      },
    }),
    onreconnecting: () => {},
    onreconnected: () => {},
    onclose: () => {},
  }
  return { state, connection }
})

vi.mock('@microsoft/signalr', () => ({
  LogLevel: { None: 6 },
  HubConnectionBuilder: class {
    withUrl() {
      return this
    }
    withAutomaticReconnect() {
      return this
    }
    configureLogging() {
      return this
    }
    build() {
      return hub.connection
    }
  },
}))

let counter = 0
function event(message: string): LogEvent {
  return {
    id: `00000000-0000-7000-8000-${String(++counter).padStart(12, '0')}`,
    timestamp: '2026-12-03T10:00:00Z',
    ingestedAt: '2026-12-03T10:00:00Z',
    level: 'Information',
    messageTemplate: message,
    message,
    templateHash: 0,
    exception: null,
    service: null,
    environment: null,
    traceId: null,
    spanId: null,
    attributes: {},
    resource: {},
    apiKeyId: null,
  }
}

function stubEvents(events: () => LogEvent[]) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url.startsWith('/api/version')) return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/events')) return Response.json({ events: events() })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const push = (batch: LiveBatch) => act(() => hub.state.push(batch))

/** Message cells, top to bottom. */
const messages = () =>
  screen
    .getAllByRole('row')
    .slice(1)
    .map((row) => within(row).getAllByRole('cell')[2].textContent)

async function goLive() {
  const user = userEvent.setup()
  await user.click(await screen.findByRole('button', { name: 'Live' }))
  await waitFor(() => expect(hub.state.observer).toBeDefined())
  await push({ events: [], dropped: 0 })
  return user
}

beforeEach(() => {
  hub.state.observer = undefined
  hub.state.started = 0
  hub.state.stopped = 0
})

describe('Events live mode', () => {
  it('streams new events in at the top and reloads history once subscribed', async () => {
    let stored = [event('old')]
    const fetchMock = stubEvents(() => stored)
    renderApp('/events')
    await screen.findByText('old')

    stored = [event('stored while connecting'), ...stored]
    await goLive()

    expect(await screen.findByText('stored while connecting')).toBeInTheDocument()
    expect(fetchMock.mock.calls.filter(([url]) => String(url).startsWith('/api/events'))).toHaveLength(2)
    expect(screen.getByRole('button', { name: 'Live' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByText(/new events appear at the top/)).toBeInTheDocument()

    await push({ events: [event('first'), event('second')], dropped: 0 })
    await waitFor(() => expect(messages()).toEqual(['second', 'first', 'stored while connecting', 'old']))
  })

  it('holds new events while paused and adds them on resume', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events')
    await screen.findByText('old')
    const user = await goLive()
    await screen.findByText(/new events appear at the top/)

    await user.click(screen.getByRole('button', { name: 'Pause' }))
    await push({ events: [event('while paused')], dropped: 0 })

    expect(await screen.findByText('Paused. 1 new event waiting.')).toBeInTheDocument()
    expect(messages()).toEqual(['old'])

    await user.click(screen.getByRole('button', { name: 'Resume' }))
    await waitFor(() => expect(messages()).toEqual(['while paused', 'old']))
  })

  it('keeps the rows in view in place when new ones arrive above them', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events')
    await screen.findByText('old')
    await goLive()
    await push({ events: [event('a'), event('b')], dropped: 0 })
    await waitFor(() => expect(messages()[0]).toBe('b'))

    const scroller = screen.getAllByRole('rowgroup')[1]
    scroller.scrollTop = 36
    await push({ events: [event('c'), event('d'), event('e')], dropped: 0 })
    await waitFor(() => expect(messages()[0]).toBe('e'))

    expect(scroller.scrollTop).toBe(36 + 3 * 36)
  })

  it('keeps at most the newest rows and reports skipped events', async () => {
    stubEvents(() => [])
    renderApp('/events')
    await screen.findByText(/No events yet/)
    await goLive()

    const many = Array.from({ length: liveRowCap + 200 }, (_, i) => event(`e${i}`))
    await push({ events: many, dropped: 1234 })

    await waitFor(() => expect(messages()[0]).toBe(`e${liveRowCap + 199}`))
    const list = screen.getAllByRole('rowgroup')[1].firstElementChild as HTMLElement
    expect(list.style.height).toBe(`${liveRowCap * 36}px`)
    expect(screen.getByText(/1,234 events were skipped/)).toBeInTheDocument()
  })

  it('stops streaming when turned off', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events')
    await screen.findByText('old')
    const user = await goLive()

    await user.click(screen.getByRole('button', { name: 'Live' }))

    await waitFor(() => expect(hub.state.stopped).toBe(1))
    expect(screen.getByRole('button', { name: 'Live' })).toHaveAttribute('aria-pressed', 'false')
    expect(screen.queryByRole('button', { name: 'Pause' })).not.toBeInTheDocument()
  })

  it('is unavailable with a filter, since it would show unfiltered events', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events?filter=boom')

    expect(await screen.findByRole('button', { name: 'Live' })).toBeDisabled()
    expect(hub.state.started).toBe(0)
  })
})

describe('mergeNewestFirst', () => {
  it('puts new rows on top, drops duplicates and caps the total', () => {
    const [a, b, c, d] = ['a', 'b', 'c', 'd'].map(event)
    expect(mergeNewestFirst([d, c], [c, b, a], 3)).toEqual([d, c, b])
  })
})
