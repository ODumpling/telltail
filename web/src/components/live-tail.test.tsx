import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { LogEvent } from '@/lib/api'
import { liveRowCap, mergeNewestFirst, type LiveBatch } from '@/lib/live-tail'

/** The fake `/hubs/tail` connection the page builds; `push` sends a batch to the open stream, `streams` logs the stream calls. */
const hub = vi.hoisted(() => {
  type Observer = { next: (batch: unknown) => void; error: (e: unknown) => void; complete: () => void }
  const state = {
    observer: undefined as Observer | undefined,
    streams: [] as unknown[][],
    started: 0,
    stopped: 0,
    push: (batch: unknown) => state.observer?.next(batch),
    reconnecting: () => {},
    reconnected: () => {},
  }
  const connection = {
    state: 'Connected',
    start: async () => void state.started++,
    stop: async () => void state.stopped++,
    stream: (...args: unknown[]) => ({
      subscribe: (observer: Observer) => {
        state.streams.push(args)
        state.observer = observer
        return {
          dispose: () => {
            if (state.observer === observer) state.observer = undefined
          },
        }
      },
    }),
    onreconnecting: (callback: () => void) => void (state.reconnecting = callback),
    onreconnected: (callback: () => void) => void (state.reconnected = callback),
    onclose: () => {},
  }
  return { state, connection }
})

vi.mock('@microsoft/signalr', () => ({
  LogLevel: { None: 6 },
  JsonHubProtocol: class {},
  HubConnectionBuilder: class {
    withUrl() {
      return this
    }
    withHubProtocol() {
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

function stubEvents(events: (filter: string) => LogEvent[] | Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url.startsWith('/api/version')) return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/signals')
      return Response.json(
        [1, 4].map((id) => ({ id, title: `Signal ${id}`, filter: `n = ${id}`, createdAt: '2026-12-03T10:00:00Z', updatedAt: '2026-12-03T10:00:00Z' })),
      )
    if (url.startsWith('/api/events')) {
      const result = events(new URL(url, 'http://localhost').searchParams.get('filter') ?? '')
      return result instanceof Response ? result : Response.json({ events: result })
    }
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
  hub.connection.state = 'Connected'
  hub.state.observer = undefined
  hub.state.streams = []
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
    expect(hub.state.streams).toEqual([['Tail', null, null]])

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

  it('keeps the paused view in place across a reconnect and catches up on resume', async () => {
    let stored = [event('old')]
    const fetchMock = stubEvents(() => stored)
    const searches = () => fetchMock.mock.calls.filter(([url]) => String(url).startsWith('/api/events')).length
    renderApp('/events')
    await screen.findByText('old')
    const user = await goLive()
    await push({ events: [event('streamed')], dropped: 0 })
    await waitFor(() => expect(messages()).toEqual(['streamed', 'old']))
    await user.click(screen.getByRole('button', { name: 'Pause' }))

    act(() => hub.state.reconnecting())
    expect(await screen.findByText('Connection lost, reconnecting…')).toBeInTheDocument()
    stored = [event('stored while down'), event('streamed'), event('old')]
    act(() => hub.state.reconnected())
    await waitFor(() => expect(hub.state.streams).toHaveLength(2))
    const before = searches()
    await push({ events: [], dropped: 0 })
    await push({ events: [event('after reconnect')], dropped: 0 })

    expect(await screen.findByText('Paused. New events load when you resume.')).toBeInTheDocument()
    expect(messages()).toEqual(['streamed', 'old'])
    expect(searches()).toBe(before)

    await user.click(screen.getByRole('button', { name: 'Resume' }))
    await waitFor(() => expect(messages()).toEqual(['stored while down', 'streamed', 'old']))
    expect(searches()).toBe(before + 1)
    await screen.findByText(/new events appear at the top/)
  })

  it.each(['ack first', 'click first'])('catches up when Resume is clicked as the new stream starts (%s)', async (order) => {
    let stored = [event('old')]
    stubEvents(() => stored)
    renderApp('/events')
    await screen.findByText('old')
    const user = await goLive()
    await user.click(screen.getByRole('button', { name: 'Pause' }))
    act(() => hub.state.reconnecting())
    act(() => hub.state.reconnected())
    await waitFor(() => expect(hub.state.streams).toHaveLength(2))
    stored = [event('stored while down'), event('old')]

    // The subscription and the click land before a re-render, in either order.
    act(() => {
      if (order === 'ack first') hub.state.push({ events: [], dropped: 0 })
      screen.getByRole('button', { name: 'Resume' }).click()
      if (order === 'click first') hub.state.push({ events: [], dropped: 0 })
    })

    await waitFor(() => expect(messages()).toEqual(['stored while down', 'old']))
  })

  it('waits for the reconnect before streaming a new filter', async () => {
    stubEvents((filter) => [event(`old ${filter}`)])
    const { router } = renderApp('/events?filter=boom')
    await screen.findByText('old boom')
    await goLive()

    hub.connection.state = 'Reconnecting'
    act(() => hub.state.reconnecting())
    await act(() => router.navigate({ to: '/events', search: { filter: 'bang' } }))
    await screen.findByText('old bang')
    expect(screen.getByText('Connection lost, reconnecting…')).toBeInTheDocument()
    expect(hub.state.streams).toHaveLength(1)

    hub.connection.state = 'Connected'
    act(() => hub.state.reconnected())
    await waitFor(() => expect(hub.state.streams).toEqual([['Tail', 'boom', null], ['Tail', 'bang', null]]))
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

  it('streams with the filter and starts a new stream when the filter changes', async () => {
    stubEvents((filter) => [event(`old ${filter}`)])
    const { router } = renderApp('/events?filter=boom')
    await screen.findByText('old boom')
    await goLive()

    expect(hub.state.streams).toEqual([['Tail', 'boom', null]])
    expect(await screen.findByText(/new matching events appear at the top/)).toBeInTheDocument()
    await push({ events: [event('boom 1')], dropped: 0 })
    await waitFor(() => expect(messages()).toEqual(['boom 1', 'old boom']))

    await act(() => router.navigate({ to: '/events', search: { filter: '@Level = "Error"' } }))
    // A new stream on the open connection.
    await waitFor(() => expect(hub.state.streams).toHaveLength(2))
    expect(hub.state.started).toBe(1)
    expect(hub.state.stopped).toBe(0)
    expect(hub.state.streams[1]).toEqual(['Tail', '@Level = "Error"', null])
    await push({ events: [], dropped: 0 })
    await push({ events: [event('error 1')], dropped: 3 })

    // Rows streamed for the old filter are gone; skipped events are counted before filtering.
    await waitFor(() => expect(messages()).toEqual(['error 1', 'old @Level = "Error"']))
    expect(screen.getByText(/Up to 3 matching events were skipped/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Live' })).toHaveAttribute('aria-pressed', 'true')
  })

  it('streams with the selected signals and restarts when the selection changes', async () => {
    stubEvents(() => [event('old')])
    const user = userEvent.setup()
    renderApp('/events?filter=boom&signals=4,99')
    await screen.findByText('old')
    await goLive()

    // Unknown ids are left out; the server ANDs the rest with the filter, as for the history.
    expect(hub.state.streams).toEqual([['Tail', 'boom', [4]]])
    await user.click(screen.getByRole('checkbox', { name: 'Signal 1' }))
    await waitFor(() => expect(hub.state.streams).toHaveLength(2))
    expect(hub.state.streams[1]).toEqual(['Tail', 'boom', [1, 4]])
  })

  it('says why the server ended the stream when it said', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events?filter=boom&signals=4')
    await screen.findByText('old')
    await goLive()

    const reason = 'The selected signals and the filter are too large to run together: 10,412 terms, at most 10,000.'
    act(() => hub.state.observer?.error(new Error(`An error occurred on the server while streaming results. HubException: ${reason}`)))
    expect(await screen.findByText(`Live updates stopped: ${reason}`)).toBeInTheDocument()
    expect(screen.queryByText(/An error occurred on the server/)).not.toBeInTheDocument()
  })

  it('asks to check the server when a stream ends without a reason', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events?filter=boom')
    await screen.findByText('old')
    await goLive()

    act(() => hub.state.observer?.error(new Error('Server timeout elapsed without receiving a message from the server.')))
    expect(await screen.findByText(/^Live updates stopped\. Check that the server is running/)).toBeInTheDocument()
  })

  it('is unavailable with a time range that ends before now', async () => {
    stubEvents(() => [event('old')])
    renderApp('/events?from=2026-12-01T00:00:00.000Z&to=2026-12-02T00:00:00.000Z')

    expect(await screen.findByRole('button', { name: 'Live' })).toBeDisabled()
    expect(hub.state.started).toBe(0)
  })

  it('turns off without a stream when the filter becomes invalid', async () => {
    stubEvents((filter) =>
      filter === '@Level ='
        ? Response.json(
            { errors: { filter: ['Query ends too early.'] }, position: 9, length: 0 },
            { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
          )
        : [event(`old ${filter}`)],
    )
    const { router } = renderApp('/events?filter=boom')
    await screen.findByText('old boom')
    await goLive()

    await act(() => router.navigate({ to: '/events', search: { filter: '@Level =' } }))

    expect(await screen.findByText(/Query ends too early/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Live' })).toBeDisabled()
    expect(screen.queryByText(/Live updates stopped/)).not.toBeInTheDocument()
    // The server is never asked to stream the invalid filter.
    expect(hub.state.streams).toEqual([['Tail', 'boom', null]])
    await waitFor(() => expect(hub.state.stopped).toBe(1))
  })

  it('checks the filter again when switching back to an earlier one', async () => {
    // Searches for 'slow' never answer; the next 'boom' search waits for `release`.
    let release = () => {}
    let held = false
    stubEvents((filter) => [event(`old ${filter}`)])
    const answer = globalThis.fetch
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input, init) => {
        const url = String(input)
        if (url.includes('filter=slow')) return new Promise<Response>(() => {})
        if (held && url.includes('filter=boom')) await new Promise<void>((resolve) => (release = resolve))
        return answer(input, init)
      }),
    )
    const { router } = renderApp('/events?filter=boom')
    await screen.findByText('old boom')
    await goLive()

    held = true
    await act(() => router.navigate({ to: '/events', search: { filter: 'slow' } }))
    await act(() => router.navigate({ to: '/events', search: { filter: 'boom' } }))
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
    expect(hub.state.streams).toHaveLength(1)

    act(() => release())
    await waitFor(() => expect(hub.state.streams).toEqual([['Tail', 'boom', null], ['Tail', 'boom', null]]))
  })

  it('holds one stream while the search fails for another reason', async () => {
    const fetchMock = stubEvents((filter) => (filter === 'down' ? new Response(null, { status: 503 }) : [event(`old ${filter}`)]))
    const searches = () => fetchMock.mock.calls.filter(([url]) => String(url).includes('filter=down')).length
    const { router } = renderApp('/events?filter=boom')
    await screen.findByText('old boom')
    await goLive()

    await act(() => router.navigate({ to: '/events', search: { filter: 'down' } }))
    await waitFor(() => expect(hub.state.streams).toHaveLength(2))
    expect(hub.state.streams[1]).toEqual(['Tail', 'down', null])
    // Subscribed: the history reload fails again, which must not restart the stream.
    for (let i = 0; i < 3; i++) await push({ events: [], dropped: 0 })
    await waitFor(() => expect(searches()).toBe(2))

    expect(hub.state.streams).toHaveLength(2)
    expect(await screen.findByText(/new matching events appear at the top/)).toBeInTheDocument()
  })

  it('is unavailable while the filter is invalid', async () => {
    stubEvents(() =>
      Response.json(
        { errors: { filter: ['Query ends too early.'] }, position: 9, length: 0 },
        { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
      ),
    )
    renderApp('/events?filter=@Level%20%3D')

    expect(await screen.findByText(/Query ends too early/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Live' })).toBeDisabled()
    expect(hub.state.started).toBe(0)
  })
})

describe('mergeNewestFirst', () => {
  it('puts new rows on top, drops duplicates and caps the total', () => {
    const [a, b, c, d] = ['a', 'b', 'c', 'd'].map(event)
    expect(mergeNewestFirst([d, c], [c, b, a], 3)).toEqual([d, c, b])
  })
})
