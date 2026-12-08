import { fireEvent, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { AggregateResult, Drilldown, LogEvent } from '@/lib/api'

type Options = {
  series: { label?: string; value?: (u: unknown, v: number | null, si: number, idx: number | null) => string }[]
  hooks: { setSelect: ((u: unknown) => void)[] }
  scales: { x: { range: [number, number] } }
  cursor: { dataIdx: (u: unknown, seriesIdx: number, closestIdx: number, x: number) => number | null }
}

type Select = { left: number; top: number; width: number; height: number }

// uPlot draws on a canvas jsdom doesn't have; record what the chart is given instead, and the selection box it is
// told to show over a plot area 600 pixels wide (the x scale's range across it). Each with its overlay (the plot area
// that takes clicks, 600 by 120, at the page's top left in jsdom, so a click's clientX/clientY are pixels on the plot)
// and y scale (pixels from the top are 100 - v), to click.
type Plot = { options: Options; data: number[][]; over: HTMLElement; select: () => Select }
const plots = vi.hoisted(() => [] as Plot[])
vi.mock('uplot', () => ({
  default: Object.assign(
    class {
      over: HTMLElement
      select: Select = { left: 0, top: 0, width: 0, height: 0 }
      options: Options
      constructor(options: Options, data: number[][], element: HTMLElement) {
        this.options = options
        this.over = Object.defineProperties(element.appendChild(document.createElement('div')), {
          clientWidth: { value: 600 },
          clientHeight: { value: 120 },
        })
        plots.push({ options, data, over: this.over, select: () => this.select })
      }
      // The x scale's range across the plot's width; the y scale 100 down to -20 from top to bottom.
      posToVal(px: number, scale: 'x' | 'y') {
        const [start, end] = this.options.scales.x.range
        return scale === 'x' ? start + ((end - start) * px) / this.over.clientWidth : 100 - px
      }
      valToPos(value: number) {
        const [start, end] = this.options.scales.x.range
        return ((value - start) / (end - start)) * this.over.clientWidth
      }
      setSelect(select: Select) {
        this.select = select
      }
      setSize() {}
      destroy() {}
    },
    { paths: { bars: () => () => null } },
  ),
}))

// Live mode: a stream that never sends anything.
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
      return {
        state: 'Connected',
        start: async () => {},
        stop: async () => {},
        stream: () => ({ subscribe: () => ({ dispose: () => {} }) }),
        onreconnecting: () => {},
        onreconnected: () => {},
        onclose: () => {},
      }
    }
  },
}))

afterEach(() => {
  plots.length = 0
  vi.useRealTimers()
})

function event(level: string): LogEvent {
  return {
    id: crypto.randomUUID(),
    timestamp: '2026-12-03T10:00:00Z',
    ingestedAt: '2026-12-03T10:00:00Z',
    level,
    messageTemplate: '',
    message: `${level} happened`,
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

type QueryBody = { query: string; from?: string; to?: string; signals?: number[] }

function stubApi(query: (body: QueryBody) => Response) {
  const queries: QueryBody[] = []
  const searches: URLSearchParams[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input)
      if (url === '/api/auth/state') return signedIn()
      if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
      if (url === '/api/signals')
        return Response.json([{ id: 4, title: 'Errors', filter: "@Level = 'Error'", createdAt: '2026-12-03T10:00:00Z', updatedAt: '2026-12-03T10:00:00Z' }])
      if (url === '/api/query') {
        const body = JSON.parse(String(init?.body)) as QueryBody
        queries.push(body)
        return query(body)
      }
      if (url.startsWith('/api/events/rate-change')) {
        const params = new URL(url, 'http://x').searchParams
        return Response.json({
          from: params.get('from'),
          to: params.get('to'),
          baselineFrom: params.get('from'),
          baselineTo: params.get('to'),
          events: 0,
          baselineEvents: 0,
          properties: 0,
          changes: [],
          truncated: false,
        })
      }
      if (url.startsWith('/api/events')) {
        searches.push(new URL(url, 'http://x').searchParams)
        return Response.json({ events: [event('Error'), event('Information')] })
      }
      return new Response(null, { status: 404 })
    }),
  )
  return { queries, searches }
}

const counts = (rows: unknown[][], drilldown?: Partial<Drilldown>): AggregateResult => ({
  columns: [
    { name: 'time', type: 'time', kind: 'group' },
    { name: '@Level', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows,
  truncated: false,
  drilldown: { where: null, keys: [null, '@Level', null], bucket: null, ...drilldown },
})

describe('Event histogram', () => {
  it('counts the list’s filter over the exact bounds the list searched, stacked by level', async () => {
    // An hour ending on a bucket boundary: 120 bars of 30s.
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    // The server's bucket starts are aligned to the bucket width.
    const bucket = (from?: string) => new Date(Math.floor(Date.parse(from!) / 30_000) * 30_000).toISOString()
    const { queries, searches } = stubApi(({ from }) =>
      Response.json(
        counts([
          [bucket(from), 'Information', 3],
          [bucket(from), 'Error', 1],
          [bucket(from), 'Warning', 2],
        ]),
      ),
    )

    renderApp(`/events?range=1h&filter=${encodeURIComponent("@Level = 'Error' or 'x'")}`)

    expect(await screen.findByText(/6 events, 30s per bar/, undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(queries).toHaveLength(1)
    expect(queries[0].query).toBe("select count(*) where (@Level = 'Error' or 'x') group by time(30s), @Level")
    expect(queries[0].from).toBe(searches[0].get('from'))
    expect(queries[0].to).toBe(searches[0].get('to'))
    await waitFor(() => expect(plots).toHaveLength(1))
    // Top of the stack first; the legend shows each level's own count.
    const series = plots[0].options.series.slice(1)
    expect(series.map((s) => s.label)).toEqual(['Error', 'Warning', 'Information'])
    const first = plots[0].data[1].findIndex((v) => v > 0)
    expect(plots[0].data.slice(1).map((values) => values[first])).toEqual([6, 5, 3])
    expect(series.map((s) => s.value!(null, null, 0, first))).toEqual(['1', '2', '3'])
    expect(screen.getByRole('img', { name: /Information 3, Warning 2, Error 1/ })).toBeInTheDocument()
  })

  it('widens the bars rather than draw more than 120 across an hour that starts mid-bucket', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:15Z'))
    const { queries } = stubApi(() => Response.json(counts([])))

    renderApp('/events?range=1h')

    await waitFor(() => expect(queries).toHaveLength(1))
    expect(queries[0].query).toBe('select count(*) group by time(1m), @Level')
  })

  it('narrows by the selected signals, like the list', async () => {
    const { queries, searches } = stubApi(({ from }) => Response.json(counts([[from, 'Error', 1]])))

    renderApp('/events?range=1h&signals=4')

    await screen.findByRole('region', { name: 'Event histogram' })
    expect(searches[0].get('signals')).toBe('4')
    expect(queries.map((q) => q.signals)).toEqual([[4]])
  })

  it('zooms the URL’s time range to the dragged span', async () => {
    // The zoom is clamped to the current range (last hour), so pin "now" just after the dragged span.
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 1]])))
    const { router } = renderApp('/events?range=1h&filter=a')
    await waitFor(() => expect(plots).toHaveLength(1))

    const base = Date.parse('2026-12-03T10:00:00Z') / 1000
    plots[0].options.hooks.setSelect[0]({
      select: { left: 60, width: 120.4 },
      posToVal: (px: number) => base + px,
      setSelect: () => {},
    })

    await waitFor(() =>
      expect(router.state.location.search).toEqual({
        filter: 'a',
        from: '2026-12-03T10:01:00.000Z',
        to: '2026-12-03T10:03:01.000Z',
      }),
    )
  })

  it('narrows to a clicked bar’s bucket, and to the level of the part clicked', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    // Information (3) at the bottom of the first bar, Error (1) above it: Error from 3 to 4.
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3], [from, 'Error', 1]])))
    const { router } = renderApp(`/events?range=1h&filter=${encodeURIComponent('a or b')}`)
    expect(await screen.findByText(/Click a bar to see its events/)).toBeInTheDocument()
    await waitFor(() => expect(plots).toHaveLength(1))

    // Above the stack (y 10 is 90): the bucket only. 600 pixels for the hour: 6s a pixel, a bar of 30s every 5 pixels.
    fireEvent.click(plots[0].over, { clientX: 2, clientY: 10 })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ filter: 'a or b', from: '2026-12-03T09:30:00.000Z', to: '2026-12-03T09:30:30.000Z' }),
    )
  })

  it('adds the level of the part of a bar clicked to the filter', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3], [from, 'Error', 1]])))
    const { router } = renderApp(`/events?range=1h&filter=${encodeURIComponent('a or b')}`)
    await waitFor(() => expect(plots).toHaveLength(1))

    // At 3.5: Error's part.
    fireEvent.click(plots[0].over, { clientX: 2, clientY: 96.5 })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({
        filter: "(a or b) and @Level = 'Error'",
        from: '2026-12-03T09:30:00.000Z',
        to: '2026-12-03T09:30:30.000Z',
      }),
    )
  })

  it('while comparing, marks the dragged spike on the chart and clears it when comparing stops', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 1]])))
    renderApp('/events?range=1h')
    await waitFor(() => expect(plots).toHaveLength(1))
    // Before comparing (and before the plot has a spike) nothing is marked.
    expect(plots[0].select().width).toBe(0)

    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    const [start, end] = plots[0].options.scales.x.range
    plots[0].options.hooks.setSelect[0]({
      select: { left: 150, width: 300 },
      posToVal: (px: number) => start + ((end - start) * px) / 600,
      setSelect: () => {},
    })

    // The spike, as the chart's scale puts it: a quarter to three quarters across.
    await waitFor(() => expect(plots[0].select()).toEqual({ left: 150, top: 0, width: 300, height: 120 }))
    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    await waitFor(() => expect(plots[0].select().width).toBe(0))
  })

  it('while comparing, a click on a bar does nothing (the pointer picks spans)', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3]])))
    const { router } = renderApp('/events?range=1h')
    await waitFor(() => expect(plots).toHaveLength(1))
    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    expect(await screen.findByText(/Drag across a spike/)).toBeInTheDocument()

    fireEvent.click(plots[0].over, { clientX: 2, clientY: 99 })
    expect(router.state.location.search).toEqual({ range: '1h' })
  })

  it('opens the bar clicked past its middle, not the next one, whose start is nearer; a click between bars does nothing', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    // Two bars side by side: 09:30:00 (3 events) and 09:30:30 (5).
    const next = '2026-12-03T09:30:30.000Z'
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3], [next, 'Information', 5]])))
    const { router } = renderApp('/events?range=1h')
    await waitFor(() => expect(plots).toHaveLength(1))
    const [start] = plots[0].options.scales.x.range
    const { dataIdx } = plots[0].options.cursor

    // 3.5 pixels in, 21s into the first bucket (its bar covers 27s of its 30s): that bar, in the legend too.
    expect(dataIdx(null, 1, 1, start + 21)).toBe(0)
    fireEvent.click(plots[0].over, { clientX: 3.5, clientY: 10 })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ from: '2026-12-03T09:30:00.000Z', to: '2026-12-03T09:30:30.000Z' }),
    )
  })

  it('does nothing on a click in the gap between two bars, which the legend shows as no bar', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    const next = '2026-12-03T09:30:30.000Z'
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3], [next, 'Information', 5]])))
    const { router } = renderApp('/events?range=1h')
    await waitFor(() => expect(plots).toHaveLength(1))
    const [start] = plots[0].options.scales.x.range

    // 4.7 pixels in: 28.2s, past the first bar's 27s and before the second's start.
    expect(plots[0].options.cursor.dataIdx(null, 1, 1, start + 28.2)).toBeNull()
    fireEvent.click(plots[0].over, { clientX: 4.7, clientY: 10 })
    // The second bar still opens.
    fireEvent.click(plots[0].over, { clientX: 5.5, clientY: 10 })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ from: '2026-12-03T09:30:30.000Z', to: '2026-12-03T09:31:00.000Z' }),
    )
  })

  it('opens a bar with the filter as it ran when the filter reads now(), which would hold other events when read again', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    const ran = "@Timestamp > '2026-12-03T10:29:00.0000000Z'"
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 3]], { where: ran })))
    const filter = '@Timestamp > now() - 1m'
    const { router } = renderApp(`/events?range=1h&signals=4&filter=${encodeURIComponent(filter)}`)
    await waitFor(() => expect(plots).toHaveLength(1))

    fireEvent.click(plots[0].over, { clientX: 2, clientY: 10 })
    // The signal (no now()) still applies as it is.
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ filter: ran, signals: 4, from: '2026-12-03T09:30:00.000Z', to: '2026-12-03T09:30:30.000Z' }),
    )
  })

  it('opens a bar without the signals when the server wrote them into the filter (one reads now())', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    const ran = "@Level = 'Error' and @Timestamp > '2026-12-03T10:29:00.0000000Z' and (a or b)"
    stubApi(({ from }) => Response.json(counts([[from, 'Error', 3]], { where: ran, signalsInWhere: true })))
    const { router } = renderApp(`/events?range=1h&signals=4&filter=${encodeURIComponent('a or b')}`)
    await waitFor(() => expect(plots).toHaveLength(1))

    // In the Error part: the level is added to the filter as it ran.
    fireEvent.click(plots[0].over, { clientX: 2, clientY: 98 })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({
        filter: `${ran} and @Level = 'Error'`,
        signalsInFilter: true,
        from: '2026-12-03T09:30:00.000Z',
        to: '2026-12-03T09:30:30.000Z',
      }),
    )
  })

  it('offers no click on a bar when the result can’t say how it ran', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    stubApi(({ from }) => Response.json({ ...counts([[from, 'Information', 3]]), drilldown: undefined }))
    const { router } = renderApp('/events?range=1h')
    expect(await screen.findByText(/Drag across the chart to zoom in/)).toBeInTheDocument()
    await waitFor(() => expect(plots).toHaveLength(1))

    fireEvent.click(plots[0].over, { clientX: 2, clientY: 99 })
    expect(router.state.location.search).toEqual({ range: '1h' })
  })

  it('over all time, sizes the buckets to the days with data first (not stretched to now)', async () => {
    const { queries } = stubApi(({ query }) =>
      query.includes('time(1d)')
        ? Response.json({ columns: [], rows: [['2020-06-01T00:00:00Z', 4], ['2020-06-02T00:00:00Z', 2]], truncated: false })
        : Response.json(counts([['2020-06-01T12:00:00Z', 'Debug', 6]])),
    )

    renderApp('/events')

    expect(await screen.findByText(/6 events, 30m per bar/)).toBeInTheDocument()
    expect(queries.map((q) => [q.query, q.from, q.to])).toEqual([
      ['select count(*) group by time(1d)', undefined, undefined],
      ['select count(*) group by time(30m), @Level', undefined, undefined],
    ])
  })

  it('re-sizes the buckets once when data outside the expected range would draw more than 120 bars', async () => {
    // The day pass is cut short (so the end is now), and the count finds an event dated days ahead.
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T12:00:00Z'))
    const { queries } = stubApi(({ query }) =>
      query.includes('time(1d)')
        ? Response.json({ columns: [], rows: [['2026-12-03T00:00:00Z', 4]], truncated: true })
        : Response.json(counts([['2026-12-03T06:00:00Z', 'Debug', 3], ['2026-12-10T00:00:00Z', 'Debug', 1]])),
    )

    renderApp('/events')

    expect(await screen.findByText(/4 events, 2h per bar/)).toBeInTheDocument()
    expect(queries.map((q) => q.query)).toEqual([
      'select count(*) group by time(1d)',
      'select count(*) group by time(10m), @Level',
      'select count(*) group by time(2h), @Level',
    ])
  })

  it('sizes the bars to far-off data before drawing any (an event dated decades ahead)', async () => {
    // A minute's 1s bars, drawn out to 2076, would be over a billion of them.
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-12-03T10:30:00Z'))
    const { queries } = stubApi(({ query }) =>
      query.includes('time(1s)')
        ? Response.json(counts([['2026-12-03T10:00:30Z', 'Debug', 2], ['2076-01-01T00:00:00Z', 'Debug', 1]]))
        : Response.json(counts([['2026-01-01T00:00:00Z', 'Debug', 2], ['2076-01-01T00:00:00Z', 'Debug', 1]])),
    )

    renderApp('/events?from=2026-12-03T10%3A00%3A00.000Z&to=2026-12-03T10%3A01%3A00.000Z')

    expect(await screen.findByText(/3 events, 180d per bar/, {}, { timeout: 5000 })).toBeInTheDocument()
    expect(queries.map((q) => q.query)).toEqual(['select count(*) group by time(1s), @Level', 'select count(*) group by time(180d), @Level'])
  })

  it('says so instead of showing a partial count when the server cut the rows short', async () => {
    stubApi(({ from }) => Response.json({ ...counts([[from, 'Information', 2]]), truncated: true }))

    renderApp('/events?range=1h')

    expect(await screen.findByText(/needs more rows than the server’s row limit/)).toBeInTheDocument()
    expect(screen.queryByText(/2 events/)).not.toBeInTheDocument()
  })

  it('reports a failed histogram without hiding the list', async () => {
    stubApi(() =>
      Response.json(
        { title: 'Query timed out', detail: 'The query ran longer than 30 seconds and was stopped.', code: 'query_timeout' },
        { status: 503 },
      ),
    )

    renderApp('/events?range=1h')

    expect(await screen.findByText('The query ran longer than 30 seconds and was stopped.')).toBeInTheDocument()
    expect(screen.getByText('Error happened')).toBeInTheDocument()
  })

  it('hides in live mode, whose rows run past the bounds it counted', async () => {
    stubApi(({ from }) => Response.json(counts([[from, 'Information', 2]])))
    renderApp('/events?range=1h')
    expect(await screen.findByRole('region', { name: 'Event histogram' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Live' }))

    await waitFor(() => expect(screen.queryByRole('region', { name: 'Event histogram' })).not.toBeInTheDocument())
  })
})
