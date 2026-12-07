import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { LogEvent } from '@/lib/api'
import type { RateChangeResult } from '@/lib/rate-change'

type FakePlot = {
  select: { left: number; width: number }
  posToVal: (px: number) => number
  setSelect: (select: { left: number; width: number }, fire: boolean) => void
}
type Options = { hooks: { setSelect: ((u: FakePlot) => void)[] } }

// uPlot draws on a canvas jsdom doesn't have: record what the chart is given and where its selection box is.
const plots = vi.hoisted(() => [] as { options: Options; selects: { left: number; width: number }[] }[])
vi.mock('uplot', () => ({
  default: Object.assign(
    class {
      select = { left: 0, width: 0 }
      over = { clientHeight: 100 }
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
    },
  ],
  truncated: true,
}

function stubApi() {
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
        analyses.push(new URL(url, 'http://x').searchParams)
        return Response.json(result)
      }
      if (url.startsWith('/api/events')) return Response.json({ events: [event], next: null })
      return new Response(null, { status: 404 })
    }),
  )
  return analyses
}

// Drags from 10:10 to 10:15 (one pixel per second).
function drag() {
  const u: FakePlot = {
    select: { left: 600, width: 300 },
    posToVal: (px) => Date.parse('2026-12-03T10:00:00Z') / 1000 + px,
    setSelect: () => {},
  }
  plots[0].options.hooks.setSelect[0](u)
}

describe('Rate change', () => {
  it('compares a dragged spike with the period before and adds a clicked value to the filter', async () => {
    const analyses = stubApi()
    const { router } = renderApp(`/events?${range}&filter=${encodeURIComponent("@Service = 'web' or @Service = 'api'")}`)
    await waitFor(() => expect(plots).toHaveLength(1))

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
      'Notestwo\nlines40% (8)80% (8)−40 pp ×0.5',
    ])
    expect(screen.getByText('Showing the 3 largest changes.')).toBeInTheDocument()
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
    await waitFor(() => expect(plots).toHaveLength(1))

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

  it('zooms as before when not comparing', async () => {
    const analyses = stubApi()
    const { router } = renderApp(`/events?${range}`)
    await waitFor(() => expect(plots).toHaveLength(1))

    drag()

    await waitFor(() => expect(router.state.location.search).toMatchObject({ from: '2026-12-03T10:10:00.000Z', to: '2026-12-03T10:15:00.000Z' }))
    expect(analyses).toHaveLength(0)
  })
})
