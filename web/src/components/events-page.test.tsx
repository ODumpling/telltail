import { screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { renderApp } from '@/test/render-app'
import type { LogEvent } from '@/lib/api'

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
})
