import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import { InvalidFilterError, shouldRetry, type LogEvent } from '@/lib/api'

function event(overrides: Partial<LogEvent>): LogEvent {
  return {
    id: crypto.randomUUID(),
    timestamp: '2026-12-03T10:00:00Z',
    ingestedAt: '2026-12-03T10:00:00Z',
    level: 'Information',
    messageTemplate: '',
    message: '',
    templateHash: 0,
    exception: null,
    service: null,
    environment: null,
    traceId: null,
    spanId: null,
    attributes: {},
    resource: {},
    apiKeyId: null,
    ...overrides,
  }
}

function stubApi(routes: Record<string, () => Response>) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    const match = Object.keys(routes).find((path) => url.startsWith(path))
    return match ? routes[match]() : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

describe('Events page', () => {
  it('lists the newest events from /api/events', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events': () =>
        Response.json({
          events: [
            event({ level: 'Error', message: 'Payment failed for order 7', timestamp: '2026-12-03T10:00:02Z' }),
            event({ level: 'Information', message: 'User 42 logged in', timestamp: '2026-12-03T10:00:01Z' }),
          ],
        }),
    })

    renderApp('/events')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Payment failed for order 7')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Error')).toBeInTheDocument()
    expect(within(rows[2]).getByText('User 42 logged in')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=100', expect.anything())
  })

  it('explains how to send events when there are none', async () => {
    stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp('/events')

    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
  })

  it('reports a failed load', async () => {
    stubApi({ '/api/version': version, '/api/events': () => new Response(null, { status: 500 }) })

    renderApp('/events')

    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t load events')
  })

  it('keeps the spacing inside messages', async () => {
    stubApi({
      '/api/version': version,
      '/api/events': () => Response.json({ events: [event({ message: 'GET   /orders    200' })] }),
    })

    renderApp('/events')

    const cell = await screen.findByText('GET   /orders    200', { normalizer: (text) => text })
    expect(cell).toHaveClass('whitespace-pre')
  })
})

describe('Events filter', () => {
  it('applies a typed filter through /api/events and the URL', async () => {
    const fetchMock = stubApi({
      '/api/version': version,
      '/api/events?limit=100&filter=': () =>
        Response.json({ events: [event({ level: 'Error', message: 'Payment failed' })] }),
      '/api/events': () => Response.json({ events: [event({ message: 'Everything' })] }),
    })
    const user = userEvent.setup()

    renderApp('/events')
    await screen.findByText('Everything')
    await user.type(screen.getByRole('textbox', { name: 'Filter' }), "@Level = 'Error'{Enter}")

    expect(await screen.findByText('Payment failed')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/events?limit=100&filter=%40Level+%3D+%27Error%27',
      expect.anything(),
    )
    expect(screen.getByText('Newest 100 events matching the filter.')).toBeInTheDocument()
  })

  it('loads the filter from the URL and says when nothing matches', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp('/events?filter=Elapsed%20%3E%20500')

    expect(await screen.findByText('No events match this filter.')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Filter' })).toHaveValue('Elapsed > 500')
    expect(fetchMock).toHaveBeenCalledWith('/api/events?limit=100&filter=Elapsed+%3E+500', expect.anything())
  })

  it.each(['true', '123', 'null', '1e3', '%22x%22'])('keeps a typed ?filter=%s as filter text', async (filter) => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })

    renderApp(`/events?filter=${filter}`)

    expect(await screen.findByText('No events match this filter.')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith(`/api/events?limit=100&filter=${filter}`, expect.anything())
  })

  it('shows a parse error inline, pointing at the problem', async () => {
    stubApi({
      '/api/version': version,
      '/api/events': () =>
        Response.json(
          {
            title: 'Invalid filter',
            status: 400,
            errors: { filter: ['Expected a comparison for Elapsed, such as Elapsed = \'value\'.'] },
            position: 21,
            length: 7,
          },
          { status: 400 },
        ),
    })

    renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error' and Elapsed")}`)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Expected a comparison for Elapsed')
    expect(alert).toHaveTextContent('(at character 22)')
    expect(within(alert).getByTestId('filter-error-span')).toHaveTextContent('Elapsed')
    const input = screen.getByRole('textbox', { name: 'Filter' })
    expect(input).toHaveAttribute('aria-invalid', 'true')
    expect(input).toHaveAccessibleDescription(/Expected a comparison for Elapsed/)
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('does not retry a rejected filter, but retries other failures', () => {
    expect(shouldRetry(0, new InvalidFilterError('bad', 0, 1))).toBe(false)
    expect(shouldRetry(0, new Error('500'))).toBe(true)
    expect(shouldRetry(3, new Error('500'))).toBe(false)
  })

  it('clears the filter when the box is emptied', async () => {
    const fetchMock = stubApi({ '/api/version': version, '/api/events': () => Response.json({ events: [] }) })
    const user = userEvent.setup()

    renderApp('/events?filter=a%20%3D%201')
    await screen.findByText('No events match this filter.')
    await user.clear(screen.getByRole('textbox', { name: 'Filter' }))
    await user.click(screen.getByRole('button', { name: 'Apply' }))

    await waitFor(() => expect(fetchMock).toHaveBeenLastCalledWith('/api/events?limit=100', expect.anything()))
    expect(await screen.findByText(/No events yet/)).toBeInTheDocument()
  })
})
