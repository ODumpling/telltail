import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { LogEvent, Pin, Role } from '@/lib/api'

const id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'

const stored: LogEvent = {
  id,
  timestamp: '2026-12-03T10:00:00Z',
  ingestedAt: '2026-12-03T10:00:00Z',
  level: 'Error',
  messageTemplate: 'Payment failed',
  message: 'Payment failed',
  templateHash: 1,
  exception: null,
  service: 'checkout',
  environment: null,
  traceId: null,
  spanId: null,
  attributes: { order: 42 },
  resource: {},
  apiKeyId: null,
}

const pin: Pin = {
  eventId: id,
  timestamp: stored.timestamp,
  level: 'Error',
  message: 'Payment failed',
  service: 'checkout',
  note: 'INC-12 evidence',
  pinnedAt: '2026-12-03T11:00:00Z',
  pinnedBy: 'alice',
}

type Handler = (init?: RequestInit) => Response | Promise<Response>

/**
 * A server with `stored` (or no event when `event` is false) and the given pin; `routes` (`METHOD url`) override.
 * Pinning and unpinning change the pin, as the server would.
 */
function stubApi(role: Role, { pinned = null as Pin | null, event = true, routes = {} as Record<string, Handler> } = {}) {
  let current = pinned
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const handler = routes[`${method} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/pins' && method === 'GET') return Response.json(current ? [current] : [])
    if (url === '/api/pins' && method === 'POST') {
      const { note } = JSON.parse(String(init?.body)) as { note: string }
      current = { ...pin, note: note.trim() || null, pinnedBy: role.toLowerCase() }
      return Response.json(current, { status: 201 })
    }
    if (url === `/api/pins/${id}` && method === 'DELETE') {
      current = null
      return new Response(null, { status: 204 })
    }
    if (url === `/api/pins/${id}`) return current ? Response.json(current) : new Response(null, { status: 404 })
    if (url === `/api/events/${id}/computed`) return Response.json([])
    if (url === `/api/events/${id}`) return event || current ? Response.json(stored) : new Response(null, { status: 404 })
    if (url.startsWith('/api/events')) return Response.json({ events: event ? [stored] : [] })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const calls = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  fetchMock.mock.calls.filter(([u, init]) => String(u) === url && (init?.method ?? 'GET') === method)

const panel = () => screen.findByRole('complementary', { name: 'Event details' })

afterEach(() => vi.unstubAllGlobals())

describe('Pinning from the event panel', () => {
  it('Editors pin with a note and see who pinned it', async () => {
    const fetchMock = stubApi('Editor')
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    const details = within(await panel())
    await user.click(await details.findByRole('button', { name: 'Pin' }))
    await user.type(details.getByRole('textbox', { name: 'Note (optional)' }), 'INC-12 evidence')
    await user.click(details.getByRole('button', { name: 'Pin event' }))

    const notice = within(await details.findByRole('region', { name: 'Pinned' }))
    expect(notice.getByText(/Pinned by editor/)).toBeInTheDocument()
    expect(notice.getByText('INC-12 evidence')).toBeInTheDocument()
    const [[, init]] = calls(fetchMock, 'POST', '/api/pins')
    expect(JSON.parse(String(init?.body))).toEqual({ eventId: id, note: 'INC-12 evidence' })
    expect(init?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
  })

  it('shows why a pin failed', async () => {
    stubApi('Editor', {
      routes: { 'POST /api/pins': () => Response.json({ title: 'This event isn’t stored, so it can’t be pinned.' }, { status: 404 }) },
    })
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    const details = within(await panel())
    await user.click(await details.findByRole('button', { name: 'Pin' }))
    await user.click(details.getByRole('button', { name: 'Pin event' }))

    expect(await details.findByRole('alert')).toHaveTextContent('This event isn’t stored, so it can’t be pinned.')
  })

  it('shows the current pin when someone else pinned the event first', async () => {
    let pinnedElsewhere = false
    stubApi('Editor', {
      routes: {
        'POST /api/pins': () => {
          pinnedElsewhere = true
          return Response.json({ title: 'This event is already pinned.' }, { status: 409 })
        },
        [`GET /api/pins/${id}`]: () => (pinnedElsewhere ? Response.json(pin) : new Response(null, { status: 404 })),
      },
    })
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    const details = within(await panel())
    await user.click(await details.findByRole('button', { name: 'Pin' }))
    await user.click(details.getByRole('button', { name: 'Pin event' }))

    expect(await details.findByText(/Pinned by alice/)).toBeInTheDocument()
    expect(details.queryByRole('button', { name: 'Pin event' })).not.toBeInTheDocument()
  })

  it('Viewers see a pin but cannot pin or unpin', async () => {
    stubApi('Viewer', { pinned: pin })
    renderApp(`/events?event=${id}`)

    const details = within(await panel())
    expect(await details.findByText(/Pinned by alice/)).toBeInTheDocument()
    expect(details.queryByRole('button', { name: /Pin|Unpin/ })).not.toBeInTheDocument()
  })

  it('Viewers get no Pin button on an unpinned event', async () => {
    const fetchMock = stubApi('Viewer')
    renderApp(`/events?event=${id}`)

    const details = within(await panel())
    await details.findByText('checkout')
    await waitFor(() => expect(calls(fetchMock, 'GET', `/api/pins/${id}`)).not.toHaveLength(0))
    expect(details.queryByRole('button', { name: 'Pin' })).not.toBeInTheDocument()
  })

  it('copies the event’s permalink', async () => {
    stubApi('Viewer')
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Copy link' }))

    expect(await navigator.clipboard.readText()).toBe(`${window.location.origin}/events/${id}`)
  })
})

describe('Event permalink page', () => {
  it('opens a pinned event whose original retention removed, and unpins it after confirming', async () => {
    const fetchMock = stubApi('Editor', { pinned: pin, event: false })
    const user = userEvent.setup()
    renderApp(`/events/${id}`)

    expect(await screen.findByRole('heading', { name: 'Event' })).toBeInTheDocument()
    expect(await screen.findByText('checkout')).toBeInTheDocument()
    const notice = within(await screen.findByRole('region', { name: 'Pinned' }))
    expect(notice.getByText(/Pinned by alice/)).toBeInTheDocument()

    await user.click(notice.getByRole('button', { name: 'Unpin' }))
    expect(notice.getByText(/gone for good/)).toBeInTheDocument()
    await user.click(notice.getByRole('button', { name: 'Unpin event' }))

    await waitFor(() => expect(calls(fetchMock, 'DELETE', `/api/pins/${id}`)).toHaveLength(1))
    expect(await screen.findByText(/isn’t stored or pinned/)).toBeInTheDocument()
  })

  it('keeps keyboard focus on the unpin controls when confirming and cancelling', async () => {
    stubApi('Editor', { pinned: pin })
    const user = userEvent.setup()
    renderApp(`/events/${id}`)

    const notice = within(await screen.findByRole('region', { name: 'Pinned' }))
    await user.click(notice.getByRole('button', { name: 'Unpin' }))
    expect(notice.getByRole('button', { name: 'Unpin event' })).toHaveFocus()
    await user.click(notice.getByRole('button', { name: 'Cancel' }))
    expect(notice.getByRole('button', { name: 'Unpin' })).toHaveFocus()
  })

  it('links to the events around it and filters there', async () => {
    stubApi('Viewer')
    const user = userEvent.setup()
    const { router } = renderApp(`/events/${id}`)

    const nearby = await screen.findByRole('link', { name: /5 minutes either side/ })
    expect(nearby.getAttribute('href')).toContain(`event=${id}`)

    await user.click(screen.getByRole('button', { name: 'Include order = 42' }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({
      filter: 'order = 42',
      from: '2026-12-03T09:55:00.000Z',
      to: '2026-12-03T10:05:00.000Z',
    })
  })

  it.each([id.toUpperCase(), id.replaceAll('-', ''), `{${id}}`, ` ${id} `])('opens a link with the id written as %s', async (alias) => {
    stubApi('Viewer', { pinned: pin })
    renderApp(`/events/${encodeURIComponent(alias)}`)

    expect(await screen.findByText(/Pinned by alice/)).toBeInTheDocument()
    expect(screen.getByText('checkout')).toBeInTheDocument()
  })

  it('unpins from a link with a padded id and shows the event is gone', async () => {
    stubApi('Editor', { pinned: pin, event: false })
    const user = userEvent.setup()
    renderApp(`/events/${encodeURIComponent(` ${id.toUpperCase()} `)}`)

    const notice = within(await screen.findByRole('region', { name: 'Pinned' }))
    await user.click(notice.getByRole('button', { name: 'Unpin' }))
    await user.click(notice.getByRole('button', { name: 'Unpin event' }))

    expect(await screen.findByText(/isn’t stored or pinned/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Copy JSON' })).not.toBeInTheDocument()
  })

  it('says when the event is neither stored nor pinned', async () => {
    stubApi('Viewer', { event: false })
    renderApp(`/events/${id}`)

    expect(await screen.findByText(/isn’t stored or pinned/)).toBeInTheDocument()
  })
})

describe('Settings › Pinned events', () => {
  it('lists pins with who, when and the note, linking to each event; Editors unpin after confirming', async () => {
    const fetchMock = stubApi('Editor', { pinned: pin })
    const user = userEvent.setup()
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    renderApp('/settings/pinned-events')

    const link = await screen.findByRole('link', { name: 'Payment failed' })
    expect(link).toHaveAttribute('href', `/events/${id}`)
    const row = within(link.closest('tr')!)
    expect(row.getByText('INC-12 evidence')).toBeInTheDocument()
    expect(row.getByText('alice')).toBeInTheDocument()

    await user.click(row.getByRole('button', { name: 'Unpin Payment failed' }))

    expect(window.confirm).toHaveBeenCalledWith(expect.stringMatching(/gone for good/))
    await waitFor(() => expect(calls(fetchMock, 'DELETE', `/api/pins/${id}`)).toHaveLength(1))
    expect(await screen.findByText('No pinned events yet.')).toBeInTheDocument()
  })

  it('Viewers see the list without Unpin', async () => {
    stubApi('Viewer', { pinned: pin })
    renderApp('/settings/pinned-events')

    expect(await screen.findByRole('link', { name: 'Payment failed' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Unpin/ })).not.toBeInTheDocument()
  })
})
