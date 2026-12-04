import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { EventContext, LogEvent } from '@/lib/api'

const id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'

const event = (n: number, overrides: Partial<LogEvent> = {}): LogEvent => ({
  id: `0193a5c2-7d1e-7c3a-8f00-${String(n).padStart(12, '0')}`,
  timestamp: new Date(Date.UTC(2026, 11, 3, 10, 0, n)).toISOString(),
  ingestedAt: '2026-12-03T10:00:00Z',
  level: 'Information',
  messageTemplate: `m${n}`,
  message: `m${n}`,
  templateHash: 1,
  exception: null,
  service: 'checkout',
  environment: null,
  traceId: null,
  spanId: null,
  attributes: {},
  resource: { 'host.name': 'h1' },
  apiKeyId: null,
  ...overrides,
})

const target: LogEvent = { ...event(50), id, level: 'Error', message: 'Payment failed' }
const page = (events: LogEvent[], next: string | null = null) => ({ events, next })
/** The window the sides stay within: a day either side of the event. */
const bounds = { from: '2026-12-02T10:00:50.000Z', to: '2026-12-04T10:00:50.000Z' }
const since = `No older events since ${new Date(bounds.from).toLocaleString()}.`
const upTo = `No newer events up to ${new Date(bounds.to).toLocaleString()}.`

type Handler = (url: URL) => Response | Promise<Response>

/** A server with `target` and the context answers `context` gives for each request (by its query string). */
function stubApi(context: Handler) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = new URL(String(input), 'http://localhost')
    if (url.pathname === '/api/auth/state') return signedIn()
    if (url.pathname === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.pathname === `/api/events/${id}/context`) return context(url)
    if (url.pathname === `/api/events/${id}`) return Response.json(target)
    if (url.pathname.startsWith('/api/pins')) return new Response(null, { status: 404 })
    if (url.pathname === '/api/events') return Response.json(page([target]))
    if (url.pathname === '/api/signals') return Response.json([])
    if (url.pathname === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const contextCalls = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls
    .map(([input]) => new URL(String(input), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/context'))

/** Message cells of the context table, top to bottom. */
const messages = () =>
  within(screen.getByRole('table', { name: 'Surrounding events' }))
    .getAllByRole('row')
    .filter((row) => row.querySelector('time'))
    .map((row) => row.querySelector('button')?.textContent)

afterEach(() => vi.unstubAllGlobals())

describe('Surrounding events', () => {
  it('opens from the event panel, without the search filter', async () => {
    const fetchMock = stubApi(() => Response.json({ event: target, ...bounds, older: page([]), newer: page([]) } satisfies EventContext))
    const { router } = renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error'")}&event=${id}`)
    const panel = await screen.findByRole('complementary', { name: 'Event details' })

    await userEvent.click(await within(panel).findByRole('link', { name: 'Show context' }))

    await waitFor(() => expect(router.state.location.pathname).toBe(`/events/${id}/context`))
    expect(await screen.findByRole('heading', { name: 'Surrounding events' })).toBeInTheDocument()
    const [request] = contextCalls(fetchMock)
    expect(request.searchParams.get('filter')).toBeNull()
    expect(request.searchParams.has('same')).toBe(false)
  })

  it('shows newer events above the highlighted event and older below, and loads more both ways', async () => {
    const fetchMock = stubApi((url) => {
      const direction = url.searchParams.get('direction')
      if (direction === 'older') return Response.json({ event: target, ...bounds, older: page([event(47)]), newer: null })
      if (direction === 'newer') return Response.json({ event: target, ...bounds, older: null, newer: page([event(53), event(54)]) })
      // Nearest first on both sides.
      return Response.json({
        event: target,
        ...bounds,
        older: page([event(49), event(48)], 'older-cursor'),
        newer: page([event(51), event(52)], 'newer-cursor'),
      } satisfies EventContext)
    })
    renderApp(`/events/${id}/context`)

    await screen.findByText('Payment failed')
    expect(messages()).toEqual(['m52', 'm51', 'Payment failed', 'm49', 'm48'])
    const current = screen.getByText('Payment failed').closest('[role="row"]')
    expect(current).toHaveAttribute('aria-current', 'true')
    expect(within(current as HTMLElement).getByText('This event')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Load older events' }))
    await screen.findByText(since)
    await userEvent.click(screen.getByRole('button', { name: 'Load newer events' }))
    await screen.findByText(upTo)

    expect(messages()).toEqual(['m54', 'm53', 'm52', 'm51', 'Payment failed', 'm49', 'm48', 'm47'])
    const [, older, newer] = contextCalls(fetchMock)
    expect([older.searchParams.get('direction'), older.searchParams.get('after')]).toEqual(['older', 'older-cursor'])
    expect([newer.searchParams.get('direction'), newer.searchParams.get('after')]).toEqual(['newer', 'newer-cursor'])
  })

  it('narrows to the same service or resource, and offers only what the event has', async () => {
    const fetchMock = stubApi(() => Response.json({ event: target, ...bounds, older: page([event(49)]), newer: page([]) } satisfies EventContext))
    const { router } = renderApp(`/events/${id}/context`)
    await screen.findByText('Payment failed')

    expect(screen.getByRole('button', { name: 'Same trace' })).toBeDisabled()
    await userEvent.click(screen.getByRole('button', { name: 'Same resource' }))
    await userEvent.click(screen.getByRole('button', { name: 'Same service' }))

    await waitFor(() => expect(router.state.location.search).toEqual({ same: 'service,resource' }))
    expect(screen.getByRole('button', { name: 'Same service' })).toHaveAttribute('aria-pressed', 'true')
    await waitFor(() => expect(contextCalls(fetchMock).at(-1)?.searchParams.get('same')).toBe('service,resource'))
  })

  it('retries a side that failed to load, and refreshes from scratch', async () => {
    let olderFails = true
    let newest = 51
    const fetchMock = stubApi((url) => {
      if (url.searchParams.get('direction') === 'older')
        return olderFails ? new Response(null, { status: 500 }) : Response.json({ event: target, ...bounds, older: page([event(48)]), newer: null })
      return Response.json({ event: target, ...bounds, older: page([event(49)], 'older-cursor'), newer: page([event(newest)]) })
    })
    renderApp(`/events/${id}/context`)
    await screen.findByText('Payment failed')

    await userEvent.click(screen.getByRole('button', { name: 'Load older events' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load more events.')
    olderFails = false
    await userEvent.click(screen.getByRole('button', { name: 'Load older events: try again' }))
    await screen.findByText(since)
    expect(messages()).toEqual(['m51', 'Payment failed', 'm49', 'm48'])

    // An event stored since shows after a refresh, which starts over from the event.
    newest = 52
    await userEvent.click(screen.getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(messages()).toEqual(['m52', 'Payment failed', 'm49']))
    expect(contextCalls(fetchMock).at(-1)?.searchParams.has('direction')).toBe(false)
  })

  it('loads one side at a time', async () => {
    let release = () => {}
    const fetchMock = stubApi(async (url) => {
      if (url.searchParams.get('direction') === 'older') {
        await new Promise<void>((resolve) => (release = resolve))
        return Response.json({ event: target, ...bounds, older: page([event(48)]), newer: null })
      }
      return Response.json({ event: target, ...bounds, older: page([event(49)], 'older-cursor'), newer: page([event(51)], 'newer-cursor') })
    })
    renderApp(`/events/${id}/context`)
    await screen.findByText('Payment failed')

    await userEvent.click(screen.getByRole('button', { name: 'Load older events' }))

    // Starting the other side now would cancel this load.
    // aria-disabled rather than disabled, so the pressed button keeps keyboard focus.
    const loading = await screen.findByRole('button', { name: 'Loading…' })
    expect(loading).toHaveAttribute('aria-disabled', 'true')
    expect(loading).toHaveFocus()
    const newer = screen.getByRole('button', { name: 'Load newer events' })
    expect(newer).toHaveAttribute('aria-disabled', 'true')
    // A click (without moving focus) does nothing while the other side loads.
    newer.click()
    release()
    await screen.findByText('m48')
    expect(screen.getByRole('button', { name: 'Load newer events' })).toHaveAttribute('aria-disabled', 'false')
    // Ignored while busy: only the older side was asked for.
    expect(contextCalls(fetchMock).map((u) => u.searchParams.get('direction'))).toEqual([null, 'older'])
    // That side ended, so its note takes the focus the button had.
    expect(screen.getByText(since)).toHaveFocus()
  })

  it('opens an event in the panel and puts focus back on its row when closed', async () => {
    stubApi(() => Response.json({ event: target, ...bounds, older: page([event(49)]), newer: page([]) } satisfies EventContext))
    renderApp(`/events/${id}/context`)
    const row = await screen.findByRole('button', { name: 'm49' })

    await userEvent.click(row)
    const panel = await screen.findByRole('complementary', { name: 'Event details' })
    await userEvent.click(within(panel).getByRole('button', { name: 'Close event details' }))

    await waitFor(() => expect(row).toHaveFocus())
  })

  it('names an event with no message, and refocuses the event when the closed one was narrowed away', async () => {
    const empty = event(49, { message: '', service: 'other' })
    stubApi((url) =>
      Response.json({
        event: target,
        ...bounds,
        older: page(url.searchParams.get('same') ? [] : [empty]),
        newer: page([]),
      } satisfies EventContext),
    )
    renderApp(`/events/${id}/context`)
    const row = await screen.findByRole('button', { name: '(no message)' })

    await userEvent.click(row)
    const panel = await screen.findByRole('complementary', { name: 'Event details' })
    await userEvent.click(screen.getByRole('button', { name: 'Same service' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: '(no message)' })).not.toBeInTheDocument())
    await userEvent.click(within(panel).getByRole('button', { name: 'Close event details' }))

    await waitFor(() => expect(screen.getByRole('button', { name: /Payment failed/ })).toHaveFocus())
  })

  it("says why a narrowing the event can't have failed", async () => {
    stubApi(() => Response.json({ errors: { same: ['This event has no trace id.'] } }, { status: 400 }))
    renderApp(`/events/${id}/context?same=trace`)

    expect(await screen.findByRole('alert')).toHaveTextContent('This event has no trace id.')
    // Still pressed and enabled, so it can be turned off.
    expect(screen.getByRole('button', { name: 'Same trace' })).toBeEnabled()
  })
})
