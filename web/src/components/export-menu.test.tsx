import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import { settleWithoutWindow } from '@/test/without-window'
import { ExportMenu } from '@/components/export-menu'
import type { AggregateResult, Dashboard, LogEvent } from '@/lib/api'

// uPlot draws on a canvas jsdom doesn't have.
vi.mock('uplot', () => ({
  default: class {
    setSize() {}
    destroy() {}
  },
}))

// jsdom has no object URLs or downloads: record what would be saved.
const saved: { name: string; blob: Blob }[] = []
beforeEach(() => {
  const blobs = new Map<string, Blob>()
  URL.createObjectURL = (blob: Blob) => {
    const url = `blob:test/${blobs.size}`
    blobs.set(url, blob as Blob)
    return url
  }
  URL.revokeObjectURL = () => {}
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    saved.push({ name: this.download, blob: blobs.get(this.href)! })
  })
})
afterEach(() => {
  saved.length = 0
  vi.restoreAllMocks()
})

const event: LogEvent = {
  id: '0193a5c2-7d1e-7c3a-8f00-123456789abc',
  timestamp: '2026-12-03T10:00:00Z',
  ingestedAt: '2026-12-03T10:00:00Z',
  level: 'Error',
  messageTemplate: 'boom',
  message: 'boom',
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

const byService: AggregateResult = {
  columns: [
    { name: 'Service', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['api', 7],
    ['=cmd', 3],
  ],
  truncated: false,
}

type Handler = (url: string) => Response

function stubApi(routes: Record<string, Handler>) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    if (url === '/api/signals' || url.startsWith('/api/query-history')) return Response.json([])
    const match = Object.keys(routes)
      .sort((a, b) => b.length - a.length)
      .find((path) => url.startsWith(path))
    return match ? routes[match](url) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

async function choose(button: string, item: string) {
  const user = userEvent.setup()
  await user.click(await screen.findByRole('button', { name: button }))
  await user.click(await screen.findByRole('menuitem', { name: item }))
}

describe('Export', () => {
  it('downloads the event list’s filter and bounds from the server', async () => {
    const fetchMock = stubApi({
      '/api/events/export': () =>
        new Response('timestamp,level\r\n', {
          headers: { 'Content-Type': 'text/csv', 'Content-Disposition': 'attachment; filename="telltail-events-20261203T100000Z.csv"' },
        }),
      '/api/events': () => Response.json({ events: [event], next: null }),
    })

    renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error'")}&from=2026-12-03T00:00:00.000Z&to=2026-12-04T00:00:00.000Z`)
    await screen.findByText('boom')
    await choose('Export', 'CSV')

    await waitFor(() => expect(saved).toHaveLength(1))
    expect(saved[0].name).toBe('telltail-events-20261203T100000Z.csv')
    expect(await saved[0].blob.text()).toBe('timestamp,level\r\n')
    const url = new URL(String(fetchMock.mock.calls.find(([u]) => String(u).startsWith('/api/events/export'))![0]), 'http://x')
    expect(Object.fromEntries(url.searchParams)).toEqual({
      format: 'csv',
      filter: "@Level = 'Error'",
      from: '2026-12-03T00:00:00.000Z',
      to: '2026-12-04T00:00:00.000Z',
    })
  })

  it('says why an event export failed', async () => {
    stubApi({
      '/api/events/export': () =>
        Response.json({ code: 'query_timeout', detail: 'The query ran longer than 30 seconds and was stopped.' }, { status: 503 }),
      '/api/events': () => Response.json({ events: [event], next: null }),
    })

    renderApp('/events')
    await screen.findByText('boom')
    await choose('Export', 'CLEF (newline-delimited JSON)')

    expect(await screen.findByRole('alert')).toHaveTextContent('The query ran longer than 30 seconds and was stopped.')
    expect(saved).toHaveLength(0)
    expect(screen.getByRole('button', { name: 'Export' })).toBeEnabled()
  })

  it('says why the server refused or cut short an event export', async () => {
    let cut = false
    stubApi({
      '/api/events/export': () =>
        cut
          ? new Response(new ReadableStream({ start: (c) => c.error(new TypeError('network error')) }), { headers: { 'Content-Type': 'text/csv' } })
          : Response.json({ errors: { signals: ['Unknown signal.'] } }, { status: 400 }),
      '/api/events': () => Response.json({ events: [event], next: null }),
    })

    renderApp('/events')
    await screen.findByText('boom')
    await choose('Export', 'CSV')
    expect(await screen.findByRole('alert')).toHaveTextContent('Unknown signal.')

    cut = true
    await choose('Export', 'JSON')
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/The download was cut short/))
    expect(saved).toHaveLength(0)
  })

  it('sends the user to sign in when the session ended', async () => {
    stubApi({
      '/api/events/export': () => new Response(null, { status: 401 }),
      '/api/events': () => Response.json({ events: [event], next: null }),
    })

    const { router } = renderApp('/events')
    await screen.findByText('boom')
    vi.stubGlobal('fetch', vi.fn<typeof fetch>(async (input) => {
      const url = String(input)
      if (url === '/api/auth/state') return Response.json({ enabled: true, setupRequired: false, user: null })
      if (url.startsWith('/api/events/export')) return new Response(null, { status: 401 })
      return new Response(null, { status: 404 })
    }))
    await choose('Export', 'CSV')

    await waitFor(() => expect(router.state.location.pathname).toBe('/login'))
  })

  it('has nothing to export without events', async () => {
    stubApi({ '/api/events': () => Response.json({ events: [], next: null }) })

    renderApp('/events')

    await screen.findByText(/No events yet/)
    expect(screen.getByRole('button', { name: 'Export' })).toBeDisabled()
  })

  it('saves an aggregate result as shown', async () => {
    stubApi({ '/api/query': () => Response.json(byService) })

    renderApp(`/events?filter=${encodeURIComponent('select count(*) group by Service')}`)
    await screen.findByRole('table', { name: 'Query result' })
    await choose('Export', 'CSV')

    expect(saved).toHaveLength(1)
    expect(saved[0].name).toMatch(/^telltail-query-\d{8}T\d{6}Z\.csv$/)
    expect(await saved[0].blob.text()).toBe('Service,count(*)\r\napi,7\r\n"\'=cmd",3\r\n')
  })

  it('saves a dashboard panel’s result as JSON', async () => {
    const dashboard: Dashboard = {
      id: 7,
      title: 'Health',
      timeRange: null,
      refreshInterval: null,
      panels: [{ title: 'By service', query: 'select count(*) group by Service', visualization: 'table', width: 6, height: 2 }],
      createdAt: '2026-12-03T10:00:00Z',
      updatedAt: '2026-12-03T10:00:00Z',
      version: 0,
    }
    stubApi({ '/api/dashboards/7': () => Response.json(dashboard), '/api/query': () => Response.json(byService) })

    renderApp('/dashboards/7')
    await screen.findByRole('table', { name: 'By service' })
    await choose('Download By service', 'JSON')

    expect(saved).toHaveLength(1)
    expect(saved[0].name).toMatch(/^by-service-\d{8}T\d{6}Z\.json$/)
    expect(JSON.parse(await saved[0].blob.text())).toEqual({ from: null, to: null, ...byService })
  })
})

describe('ExportMenu', () => {
  it.each(['finishes', 'fails'])('an export that %s after the menu unmounts doesn’t reach it (#306)', async (outcome) => {
    let finish!: () => void
    let fail!: (error: Error) => void
    const exporting = new Promise<void>((resolve, reject) => {
      finish = resolve
      fail = reject
    })
    const user = userEvent.setup()
    const { unmount } = render(<ExportMenu options={[{ format: 'csv', label: 'CSV' }]} onExport={() => exporting} />)

    await user.click(screen.getByRole('button', { name: 'Export' }))
    await user.click(await screen.findByRole('menuitem', { name: 'CSV' }))
    expect(screen.getByRole('button', { name: 'Exporting…' })).toBeDisabled()
    unmount()

    expect(await settleWithoutWindow(() => (outcome === 'finishes' ? finish() : fail(new Error('gone'))))).toEqual([])
  })
})
