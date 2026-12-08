import { render, screen, waitFor, within } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { RateChangePanel } from '@/components/rate-change-panel'
import { createQueryClient } from '@/lib/query-client'
import { renderApp, signedIn } from '@/test/render-app'
import type { LogEvent } from '@/lib/api'
import type { RateChangeResult } from '@/lib/rate-change'
import { toLocalInput } from '@/lib/time-range'

type FakePlot = {
  select: { left: number; width: number }
  posToVal: (px: number) => number
  valToPos: (value: number) => number
  over: { clientWidth: number; clientHeight: number }
  setSelect: (select: { left: number; width: number }, fire: boolean) => void
}
type Options = { hooks: { setSelect: ((u: FakePlot) => void)[] } }

// uPlot draws on a canvas jsdom doesn't have: record what the chart is given and where its selection box is.
const plots = vi.hoisted(() => [] as { options: Options; selects: { left: number; width: number }[] }[])
vi.mock('uplot', () => ({
  default: Object.assign(
    class {
      select = { left: 0, width: 0 }
      // An hour wide: a real element, since the histogram listens on it for bar clicks.
      over = Object.defineProperties(document.createElement('div'), { clientWidth: { value: 3600 }, clientHeight: { value: 100 } })
      private readonly record: { options: Options; selects: { left: number; width: number }[] }
      constructor(options: Options) {
        this.record = { options, selects: [] }
        plots.push(this.record)
      }
      // One pixel per second from 10:00.
      valToPos(value: number) {
        return value - Date.parse('2026-12-03T10:00:00Z') / 1000
      }
      setSelect(select: { left: number; width: number }) {
        this.select = select
        this.record.selects.push({ left: select.left, width: select.width })
      }
      setSize() {}
      destroy() {}
    },
    { paths: { bars: () => () => null } },
  ),
}))

vi.mock('@microsoft/signalr', () => ({
  LogLevel: { None: 6 },
  JsonHubProtocol: class {},
  HubConnectionBuilder: class {},
}))

afterEach(() => {
  plots.length = 0
  vi.unstubAllGlobals()
})

const range = 'from=2026-12-03T10%3A00%3A00.000Z&to=2026-12-03T11%3A00%3A00.000Z'

const event: LogEvent = {
  id: '0193a5c2-7d1e-7c3a-8f00-123456789abc',
  timestamp: '2026-12-03T10:12:00Z',
  ingestedAt: '2026-12-03T10:12:00Z',
  level: 'Error',
  messageTemplate: 'Upstream failed',
  message: 'Upstream failed',
  templateHash: 1,
  exception: null,
  service: 'web',
  environment: null,
  traceId: null,
  spanId: null,
  attributes: {},
  resource: {},
  apiKeyId: null,
}

const result: RateChangeResult = {
  from: '2026-12-03T10:10:00Z',
  to: '2026-12-03T10:15:00Z',
  baselineFrom: '2026-12-03T10:05:00Z',
  baselineTo: '2026-12-03T10:10:00Z',
  events: 20,
  baselineEvents: 10,
  properties: 5,
  changes: [
    {
      property: { name: '@Level', builtIn: 'Level', path: null, resource: null },
      value: 'Error',
      label: null,
      events: 12,
      baselineEvents: 0,
      share: 0.6,
      baselineShare: 0,
      change: 0.6,
      ratio: null,
      zScore: 3.2,
      significant: true,
    },
    {
      property: { name: 'Customer.Tier', builtIn: null, path: ['Customer', 'Tier'], resource: null },
      value: "it's gold",
      label: null,
      events: 12,
      baselineEvents: 2,
      share: 0.6,
      baselineShare: 0.2,
      change: 0.4,
      ratio: 3,
      zScore: 2.1,
      significant: true,
    },
    {
      property: { name: 'Notes', builtIn: null, path: ['Notes'], resource: null },
      value: 'two\nlines',
      label: null,
      events: 8,
      baselineEvents: 8,
      share: 0.4,
      baselineShare: 0.8,
      change: -0.4,
      ratio: 0.5,
      zScore: -1.2,
      significant: false,
    },
  ],
  truncated: true,
}

// The week before: past the server's Query:MaxRange, as a server keeping 7 days refuses it.
const tooWide = { title: 'Time range too large', detail: 'Queries can cover at most 7 days. Pick a shorter time range.', code: 'range_too_large' }

function stubApi({ refuseWeek = false, busy = false, unchanged = false, unlisted = false } = {}) {
  const analyses: URLSearchParams[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn<typeof fetch>(async (input) => {
      const url = String(input)
      if (url === '/api/auth/state') return signedIn()
      if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
      if (url === '/api/signals') return Response.json([])
      if (url === '/api/query')
        return Response.json({
          columns: [
            { name: 'time(30s)', type: 'time', kind: 'group' },
            { name: '@Level', type: 'string', kind: 'group' },
            { name: 'count(*)', type: 'number', kind: 'aggregate' },
          ],
          rows: [['2026-12-03T10:12:00Z', 'Error', 20]],
          truncated: false,
        })
      if (url.startsWith('/api/events/rate-change?')) {
        const params = new URL(url, 'http://x').searchParams
        analyses.push(params)
        if (refuseWeek && params.get('baselineFrom')?.startsWith('2026-11-26')) return Response.json(tooWide, { status: 400 })
        if (busy) return Response.json({ title: 'Rate change analysis busy', detail: 'Other rate change analyses are running. Try again in a moment.', code: 'busy' }, { status: 503 })
        return Response.json(unchanged || unlisted ? { ...result, changes: [], truncated: unlisted } : result)
      }
      if (url.startsWith('/api/events')) return Response.json({ events: [event], next: null })
      return new Response(null, { status: 404 })
    }),
  )
  return analyses
}

// Drags from 10:10 to 10:15, or from `left` seconds past 10:00 for `width` seconds (one pixel per second).
function drag(left = 600, width = 300) {
  const u: FakePlot = {
    select: { left, width },
    posToVal: (px) => Date.parse('2026-12-03T10:00:00Z') / 1000 + px,
    valToPos: (value) => value - Date.parse('2026-12-03T10:00:00Z') / 1000,
    over: { clientWidth: 3600, clientHeight: 100 },
    setSelect: () => {},
  }
  plots[0].options.hooks.setSelect[0](u)
}

// The chart loads after a dynamic import and the histogram query: allow for a busy machine.
const chartLoaded = () => waitFor(() => expect(plots).toHaveLength(1), { timeout: 5000 })

describe('Rate change', () => {
  it('compares a dragged spike with the period before and adds a clicked value to the filter', async () => {
    const analyses = stubApi()
    const { router } = renderApp(`/events?${range}&filter=${encodeURIComponent("@Service = 'web' or @Service = 'api'")}`)
    await chartLoaded()

    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    expect(screen.getByRole('button', { name: 'Compare' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByText(/Drag across a spike/)).toBeInTheDocument()
    drag()

    const table = await screen.findByRole('table', { name: 'Property values whose share changed most' })
    expect(Object.fromEntries(analyses[0])).toEqual({
      from: '2026-12-03T10:10:00.000Z',
      to: '2026-12-03T10:15:00.000Z',
      baselineFrom: '2026-12-03T10:05:00.000Z',
      baselineTo: '2026-12-03T10:10:00.000Z',
      filter: "@Service = 'web' or @Service = 'api'",
    })
    // The URL's range is unchanged (no zoom), and the spike stays marked.
    expect(router.state.location.search).toMatchObject({ from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T11:00:00.000Z' })
    expect(plots[0].selects.at(-1)).toEqual({ left: 600, width: 300 })

    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((r) => r.textContent)).toEqual([
      '@LevelError60% (12)0% (0)+60 pp new',
      "Customer.Tierit's gold60% (12)20% (2)+40 pp ×3.0",
      'Notestwo\nlines40% (8)80% (8)−40 pp ×0.5may be chance',
    ])
    expect(screen.getByText('Showing the 3 largest changes.')).toBeInTheDocument()
    expect(screen.getByText(/marked “may be chance” can’t be told from chance: they rest on too few events/)).toBeInTheDocument()
    expect(screen.getByText('may be chance')).toHaveAttribute('title', 'Can’t be told from chance: too few events, one of many values that come and go, or not borne out outside the overlap (z = -1.2)')
    // A value the query box can't hold isn't a button.
    expect(within(rows[2]).queryByRole('button')).not.toBeInTheDocument()

    // The filter's top-level or is kept together.
    await userEvent.click(screen.getByRole('button', { name: "Add Customer.Tier = 'it''s gold' to the query" }))
    await waitFor(() =>
      expect(router.state.location.search.filter).toBe("(@Service = 'web' or @Service = 'api') and Customer.Tier = 'it''s gold'"),
    )
  })

  it('compares the whole range from the keyboard against another baseline, and closes', async () => {
    const analyses = stubApi()
    renderApp(`/events?${range}`)
    await chartLoaded()

    screen.getByRole('button', { name: 'Compare' }).focus()
    await userEvent.keyboard('{Enter}')
    screen.getByRole('button', { name: 'Compare the whole range' }).focus()
    await userEvent.keyboard('{Enter}')

    await screen.findByRole('table', { name: 'Property values whose share changed most' })
    expect([analyses[0].get('from'), analyses[0].get('to'), analyses[0].get('baselineFrom'), analyses[0].get('baselineTo')]).toEqual([
      '2026-12-03T10:00:00.000Z',
      '2026-12-03T11:00:00.000Z',
      '2026-12-03T09:00:00.000Z',
      '2026-12-03T10:00:00.000Z',
    ])
    expect(analyses[0].has('filter')).toBe(false)
    // The whole range can't be its own baseline.
    expect(screen.getByRole('option', { name: 'The whole range shown' })).toBeDisabled()

    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Baseline' }), 'The same time a week earlier')
    await waitFor(() => expect(analyses).toHaveLength(2))
    expect([analyses[1].get('baselineFrom'), analyses[1].get('baselineTo')]).toEqual(['2026-11-26T10:00:00.000Z', '2026-11-26T11:00:00.000Z'])

    await userEvent.click(screen.getByRole('button', { name: 'Close the comparison' }))
    expect(screen.queryByRole('table', { name: 'Property values whose share changed most' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Compare' })).toHaveAttribute('aria-pressed', 'false')
  })

  it('narrows the spike from the keyboard', async () => {
    const analyses = stubApi()
    const user = userEvent.setup()
    renderApp(`/events?${range}`)
    await chartLoaded()

    await user.click(screen.getByRole('button', { name: 'Compare' }))
    await user.click(screen.getByRole('button', { name: 'Compare the whole range' }))
    await screen.findByRole('table', { name: 'Property values whose share changed most' })
    const from = screen.getByLabelText('Spike from')
    const to = screen.getByLabelText('to')
    expect(from).toHaveValue(toLocalInput('2026-12-03T10:00:00Z', { seconds: true }))
    expect(to).toHaveValue(toLocalInput('2026-12-03T11:00:00Z', { seconds: true }))

    // An end before the start is refused.
    await user.clear(to)
    await user.type(to, toLocalInput('2026-12-03T09:00:00Z', { seconds: true }))
    await user.click(screen.getByRole('button', { name: 'Compare this window' }))
    expect(screen.getByRole('alert')).toHaveTextContent('Give a spike start before its end.')
    expect(analyses).toHaveLength(1)

    await user.clear(from)
    await user.type(from, toLocalInput('2026-12-03T10:10:00Z', { seconds: true }))
    await user.clear(to)
    await user.type(to, toLocalInput('2026-12-03T10:15:00Z', { seconds: true }))
    await user.keyboard('{Enter}')

    await waitFor(() => expect(analyses).toHaveLength(2))
    expect([analyses[1].get('from'), analyses[1].get('to'), analyses[1].get('baselineFrom'), analyses[1].get('baselineTo')]).toEqual([
      '2026-12-03T10:10:00.000Z',
      '2026-12-03T10:15:00.000Z',
      '2026-12-03T10:05:00.000Z',
      '2026-12-03T10:10:00.000Z',
    ])
    // The new spike is marked on the chart, and now the whole range can be its baseline.
    await waitFor(() => expect(plots[0].selects.at(-1)).toEqual({ left: 600, width: 300 }))
    expect(screen.getByRole('option', { name: 'The whole range shown' })).toBeEnabled()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('shows a short spike to the second and keeps the bound not edited exactly', async () => {
    const analyses = stubApi()
    const user = userEvent.setup()
    renderApp(`/events?${range}`)
    await chartLoaded()

    // 10:10:05 to 10:10:20: both in the same minute.
    await user.click(screen.getByRole('button', { name: 'Compare' }))
    drag(605, 15)
    await screen.findByRole('table', { name: 'Property values whose share changed most' })
    expect([analyses[0].get('from'), analyses[0].get('to')]).toEqual(['2026-12-03T10:10:05.000Z', '2026-12-03T10:10:20.000Z'])
    const from = screen.getByLabelText('Spike from')
    const to = screen.getByLabelText('to')
    expect(from).toHaveValue(toLocalInput('2026-12-03T10:10:05Z', { seconds: true }))
    expect(to).toHaveValue(toLocalInput('2026-12-03T10:10:20Z', { seconds: true }))
    expect(from).toHaveAttribute('step', '1')

    // Submitted as shown, it is the same window, not an empty one.
    await user.click(screen.getByRole('button', { name: 'Compare this window' }))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()

    // Only the end edited: the start stays 10:10:05.
    await user.clear(to)
    await user.type(to, toLocalInput('2026-12-03T10:10:40Z', { seconds: true }))
    await user.click(screen.getByRole('button', { name: 'Compare this window' }))
    await waitFor(() => expect(analyses).toHaveLength(2))
    expect([analyses[1].get('from'), analyses[1].get('to')]).toEqual(['2026-12-03T10:10:05.000Z', '2026-12-03T10:10:40.000Z'])
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('keeps a bound with milliseconds exactly when the other is edited', async () => {
    const analyses = stubApi()
    const user = userEvent.setup()
    renderApp(`/events?from=2026-12-03T10%3A00%3A00.250Z&to=2026-12-03T11%3A00%3A00.000Z`)
    await chartLoaded()

    await user.click(screen.getByRole('button', { name: 'Compare' }))
    await user.click(screen.getByRole('button', { name: 'Compare the whole range' }))
    await screen.findByRole('table', { name: 'Property values whose share changed most' })
    expect(analyses[0].get('from')).toBe('2026-12-03T10:00:00.250Z')

    const to = screen.getByLabelText('to')
    await user.clear(to)
    await user.type(to, toLocalInput('2026-12-03T10:30:00Z', { seconds: true }))
    await user.keyboard('{Enter}')
    await waitFor(() => expect(analyses).toHaveLength(2))
    expect([analyses[1].get('from'), analyses[1].get('to')]).toEqual(['2026-12-03T10:00:00.250Z', '2026-12-03T10:30:00.000Z'])
  })

  it('shows why the server refused a baseline', async () => {
    stubApi({ refuseWeek: true })
    const user = userEvent.setup()
    renderApp(`/events?${range}`)
    await chartLoaded()

    await user.click(screen.getByRole('button', { name: 'Compare' }))
    drag()
    await screen.findByRole('table', { name: 'Property values whose share changed most' })

    await user.selectOptions(screen.getByRole('combobox', { name: 'Baseline' }), 'The same time a week earlier')

    expect(await screen.findByRole('alert')).toHaveTextContent('Queries can cover at most 7 days. Pick a shorter time range.')
    expect(screen.queryByRole('table', { name: 'Property values whose share changed most' })).not.toBeInTheDocument()
  })

  it('says when the server is busy with other analyses', async () => {
    stubApi({ busy: true })
    renderApp(`/events?${range}`)
    await chartLoaded()

    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    drag()

    expect(await screen.findByRole('alert')).toHaveTextContent('Other rate change analyses are running. Try again in a moment.')
  })

  it('says how many properties were compared when no value changed enough', async () => {
    stubApi({ unchanged: true })
    renderApp(`/events?${range}`)
    await chartLoaded()

    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    drag()

    expect(await screen.findByText('No value of the 5 properties compared changed its share by half a point or more.')).toBeInTheDocument()
    expect(screen.queryByRole('table', { name: 'Property values whose share changed most' })).not.toBeInTheDocument()
  })

  it('says when only values it can’t list changed enough', async () => {
    stubApi({ unlisted: true })
    renderApp(`/events?${range}`)
    await chartLoaded()

    await userEvent.click(screen.getByRole('button', { name: 'Compare' }))
    drag()

    expect(await screen.findByText('Only values that can’t be listed (objects or arrays) changed their share by half a point or more.')).toBeInTheDocument()
    expect(screen.queryByText(/No value of the/)).not.toBeInTheDocument()
  })

  it('drops the comparison when the time range changes', async () => {
    const analyses = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp(`/events?${range}`)
    await chartLoaded()

    await user.click(screen.getByRole('button', { name: 'Compare' }))
    drag()
    await screen.findByRole('table', { name: 'Property values whose share changed most' })

    await user.click(screen.getByRole('button', { name: /^Time range:/ }))
    await user.click(screen.getByRole('button', { name: 'Last hour' }))

    await waitFor(() => expect(router.state.location.search).toMatchObject({ range: '1h' }))
    expect(screen.queryByRole('region', { name: 'What changed' })).not.toBeInTheDocument()
    // Still comparing: the next drag picks a spike in the new range.
    expect(screen.getByRole('button', { name: 'Compare' })).toHaveAttribute('aria-pressed', 'true')
    expect(analyses).toHaveLength(1)
  })

  it('compares again on Refresh, with a request it can cancel', async () => {
    const analyses = stubApi()
    const user = userEvent.setup()
    renderApp(`/events?${range}`)
    await chartLoaded()

    await user.click(screen.getByRole('button', { name: 'Compare' }))
    drag()
    await screen.findByRole('table', { name: 'Property values whose share changed most' })
    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    await waitFor(() => expect(analyses).toHaveLength(2))
    const calls = vi.mocked(fetch).mock.calls.filter(([input]) => String(input).startsWith('/api/events/rate-change?'))
    expect(calls.every(([, init]) => init?.signal instanceof AbortSignal)).toBe(true)
  })

  it('zooms as before when not comparing', async () => {
    const analyses = stubApi()
    const { router } = renderApp(`/events?${range}`)
    await chartLoaded()

    drag()

    await waitFor(() => expect(router.state.location.search).toMatchObject({ from: '2026-12-03T10:10:00.000Z', to: '2026-12-03T10:15:00.000Z' }))
    expect(analyses).toHaveLength(0)
  })

  it('takes a spike that is the whole range shown, written another way, as the whole range: not its own baseline', async () => {
    const analyses = stubApi()
    // The same instants as the range shown, written with other digits and an offset.
    render(
      <QueryClientProvider client={createQueryClient({ onUnauthorized: () => {}, retry: false })}>
        <RateChangePanel
          filter=""
          spike={{ from: '2026-12-03T10:00:00.00050Z', to: '2026-12-03T12:00:00.000+01:00' }}
          shown={{ from: '2026-12-03T10:00:00.0005Z', to: '2026-12-03T11:00:00.000Z' }}
          baseline="range"
          onSpikeChange={() => {}}
          onBaselineChange={() => {}}
          onFilter={() => {}}
          onClose={() => {}}
        />
      </QueryClientProvider>,
    )

    expect(screen.getByRole('option', { name: 'The whole range shown' })).toBeDisabled()
    // Against the period as long before it instead.
    await waitFor(() => expect(analyses).toHaveLength(1))
    expect(analyses[0].get('baselineTo')).toBe('2026-12-03T10:00:00.0005Z')
  })
})
