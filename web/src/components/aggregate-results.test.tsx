import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import { isAggregateQuery, type AggregateResult } from '@/lib/api'
import { nearestLine } from '@/components/drilldown'

// uPlot draws on a canvas jsdom doesn't have; record what the chart is given instead.
const plots = vi.hoisted(() => [] as { options: { series: { label?: string }[] }; data: unknown[][] }[])
vi.mock('uplot', () => ({
  default: class {
    constructor(options: (typeof plots)[number]['options'], data: unknown[][]) {
      plots.push({ options, data })
    }
    setSize() {}
    destroy() {}
  },
}))

afterEach(() => {
  plots.length = 0
})

function stubApi(query: (body: { query: string; from?: string; to?: string }) => Response) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/query') return query(JSON.parse(String(init?.body)))
    if (url.startsWith('/api/events')) return Response.json({ events: [] })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const byService: AggregateResult = {
  columns: [
    { name: 'time(1h)', type: 'time', kind: 'group' },
    { name: '@Service', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['2026-12-03T10:00:00+00:00', 'api', 2],
    ['2026-12-03T10:00:00+00:00', 'web', 1],
    ['2026-12-03T12:00:00+00:00', 'api', 1],
    ['2026-12-03T12:00:00+00:00', null, 1],
  ],
  truncated: false,
}

describe('Aggregate queries', () => {
  it('runs a select through POST /api/query and charts one series per group', async () => {
    const fetchMock = stubApi(() => Response.json(byService))

    renderApp(`/events?filter=${encodeURIComponent('select count(*) group by time(1h), @Service')}`)

    expect(await screen.findByRole('img', { name: /chart/ })).toBeInTheDocument()
    await vi.waitFor(() => expect(plots).toHaveLength(1))
    expect(screen.getByText(/Aggregate query results/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Chart', pressed: true })).toBeInTheDocument()
    const call = fetchMock.mock.calls.find(([url]) => url === '/api/query')!
    expect(call[1]?.method).toBe('POST')
    expect(call[1]?.headers).toMatchObject({ 'X-TellTail-Csrf': '1' })
    expect(JSON.parse(String(call[1]?.body))).toEqual({ query: 'select count(*) group by time(1h), @Service', limit: 10_000 })
    expect(fetchMock.mock.calls.some(([url]) => String(url).startsWith('/api/events'))).toBe(false)
    expect(screen.queryByText(/From rollup/)).not.toBeInTheDocument()

    const plot = plots.at(-1)!
    expect(plot.options.series.slice(1).map((s) => s.label)).toEqual(['api', 'web', '(none)'])
    // Hourly buckets from the first to the last, the empty 11:00 bucket counted as 0.
    const hour = 3600
    const start = Date.parse('2026-12-03T10:00:00Z') / 1000
    expect(plot.data).toEqual([
      [start, start + hour, start + 2 * hour],
      [2, 0, 1],
      [1, 0, 0],
      [0, 0, 1],
    ])
  })

  it('switches to a table of every row', async () => {
    stubApi(() => Response.json(byService))
    const user = userEvent.setup()

    renderApp(`/events?filter=${encodeURIComponent('select count(*) group by time(1h), @Service')}`)
    await user.click(await screen.findByRole('button', { name: 'Table' }))

    const table = screen.getByRole('table', { name: 'Query result' })
    const rows = within(table).getAllByRole('row')
    expect(rows.map((r) => within(r).getAllByRole(rows.indexOf(r) === 0 ? 'columnheader' : 'cell').map((c) => c.textContent))).toEqual([
      ['time(1h)', '@Service', 'count(*)'],
      [expect.stringMatching(/^2026-12-0\d \d\d:00:00$/), 'api', '2'],
      [expect.any(String), 'web', '1'],
      [expect.any(String), 'api', '1'],
      [expect.any(String), '(none)', '1'],
    ])
  })

  it('says when a rollup answered part of the range, and over when', async () => {
    stubApi(() => Response.json({ ...byService, rollup: { id: 3, name: 'Requests', from: null, to: '2026-12-03T12:00:00Z' } }))

    renderApp(`/events?filter=${encodeURIComponent('select count(*) group by time(1h), @Service')}`)

    const hint = await screen.findByText('From rollup Requests')
    const description = `Read from rollup Requests from the start to ${new Date('2026-12-03T12:00:00Z').toLocaleString()}, and from the events for the rest of the range. Its buckets still count events retention has deleted since.`
    expect(hint.parentElement).toHaveAttribute('title', description)
    expect(hint.parentElement).toHaveTextContent(description)
  })

  it('shows results without a time bucket as a table only, with JSON values', async () => {
    stubApi(() =>
      Response.json({
        columns: [
          { name: 'Status', type: 'json', kind: 'group' },
          { name: 'avg(Elapsed)', type: 'number', kind: 'aggregate' },
        ],
        rows: [
          [200, 150.12345],
          [{ code: 'x' }, null],
        ],
        truncated: true,
      } satisfies AggregateResult),
    )

    renderApp(`/events?filter=${encodeURIComponent('select avg(Elapsed) group by Status')}`)

    const table = await screen.findByRole('table', { name: 'Query result' })
    expect(screen.queryByRole('button', { name: 'Chart' })).not.toBeInTheDocument()
    expect(within(table).getByText('200')).toBeInTheDocument()
    expect(within(table).getByText('150.123')).toBeInTheDocument()
    expect(within(table).getByText('{"code":"x"}')).toBeInTheDocument()
    expect(screen.getByText(/more matched/)).toBeInTheDocument()
  })

  it('shows group keys beyond 2^53 with every digit and aggregates as numbers', async () => {
    const result = `{"columns":[{"name":"UserId","type":"json","kind":"group"},{"name":"sum(n)","type":"number","kind":"aggregate"}],
      "rows":[[9007199254740993,10000000000000000],[9007199254740992,1]],"truncated":false}`
    stubApi(() => new Response(result, { headers: { 'Content-Type': 'application/json' } }))

    renderApp(`/events?filter=${encodeURIComponent('select sum(n) group by UserId')}`)

    const table = await screen.findByRole('table', { name: 'Query result' })
    expect(within(table).getByText('9007199254740993')).toBeInTheDocument()
    expect(within(table).getByText('9007199254740992')).toBeInTheDocument()
    expect(within(table).getByText((10_000_000_000_000_000).toLocaleString())).toBeInTheDocument()
  })

  it('sends the time range and highlights an invalid query', async () => {
    const fetchMock = stubApi(() =>
      Response.json(
        { title: 'Invalid query', errors: { query: ['time() takes a bucket width such as 30s, 5m, 1h or 1d.'] }, position: 30, length: 1 },
        { status: 400 },
      ),
    )

    renderApp(`/events?range=1h&filter=${encodeURIComponent('select count(*) group by time(5)')}`)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('bucket width')
    expect(screen.getByTestId('filter-error-span')).toHaveTextContent('5')
    const body = JSON.parse(String(fetchMock.mock.calls.find(([url]) => url === '/api/query')![1]?.body))
    expect(Date.parse(body.to) - Date.parse(body.from)).toBe(3_600_000)
  })

  it.each([
    ['select count(*)', true],
    ['  SELECT avg(x) group by @Level', true],
    ['select @Level', true],
    ['select = 1', false],
    ["select like 'ok'", false],
    ["select CI_CONTAINS 'ok'", false],
    ["select matches 'ok'", false],
    ["select IN ['ok']", false],
    ["select not in ['ok']", false],
    ['select inner(x)', true],
    ['select likes(x)', true],
    ['select.x = 1', false],
    ['selected = 1', false],
    ["'select count(*)'", false],
    ['select', false],
    // Piped queries: a | outside strings and quoted names.
    ["@Level = 'Error' | stats count(*)", true],
    ['| stats count(*)', true],
    ["a = 'x|y'", false],
    ['`a|b` = 1 or "c|d" = e', false],
    ["a = 'it''s' | limit 5", true],
    ["a = 'it''s | x'", false],
    ["a = 'unterminated | stats count(*)", false],
    ['a # b | x', true],
    // A joined query's | are its own; the join's is the query's.
    ['(| stats count(*))', false],
    ['| join (| stats count(*) as n)', true],
    ["a = ')' | x", true],
  ])('isAggregateQuery(%j) is %s', (text, expected) => {
    expect(isAggregateQuery(text)).toBe(expected)
  })

  it('opens a row’s group as an event filter, exact integers kept, over the bounds the result ran over', async () => {
    const actor = userEvent.setup()
    const result = `{"columns":[{"name":"UserId","type":"json","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}],
      "rows":[[9007199254740993,3],[null,1]],"truncated":false,
      "drilldown":{"where":"@Level = 'Error'","keys":["UserId",null],"bucket":null}}`
    stubApi(() => new Response(result, { headers: { 'Content-Type': 'application/json' } }))

    const { router } = renderApp(`/events?range=24h&filter=${encodeURIComponent("select count(*) where @Level = 'Error' group by UserId")}`)

    const table = await screen.findByRole('table', { name: 'Query result' })
    expect(within(table).getByRole('link', { name: '(none): View events' })).toBeInTheDocument()
    await actor.click(within(table).getByRole('link', { name: '9007199254740993: View events' }))
    await vi.waitFor(() => expect(router.state.location.search).toMatchObject({ filter: "@Level = 'Error' and UserId = 9007199254740993" }))
    // The last 24 hours as they were when the result ran, not read again.
    const { range, from, to } = router.state.location.search as { range?: string; from: string; to: string }
    expect(range).toBeUndefined()
    expect(Date.parse(to) - Date.parse(from)).toBe(24 * 60 * 60_000)
  })

  // Bucket i drawn at 100i px across, a value v at 100 - v px up; the pointer at `left`, `top`; series 0 is time.
  const plot = (top: number, lines: (number | null)[][], shown = lines.map(() => true), left = 0) => ({
    cursor: { left, top } as never,
    series: [{}, ...shown.map((show) => ({ show }))] as never,
    data: [[0, 1], ...lines] as never,
    valToPos: (value: number, scale: string) => (scale === 'x' ? value * 100 : 100 - value),
  })

  it('picks the shown line whose point is within 24px of the pointer, even the only one, and none past it', () => {
    expect(nearestLine(plot(95, [[4, 4]]), 0)).toBe(0)
    expect(nearestLine(plot(50, [[4, 4]]), 0)).toBeNull()
    expect(nearestLine(plot(95, [[4, 4]], [false]), 0)).toBeNull()
    expect(nearestLine(plot(95, [[4, null]]), 1)).toBeNull()
    expect(nearestLine(plot(90, [[4, 4], [10, 10]]), 0)).toBe(1)
  })

  it('measures across as well as up: a pointer level with a point but 80px beside it picks none', () => {
    expect(nearestLine(plot(96, [[4, 4]], [true], 80), 0)).toBeNull()
    expect(nearestLine(plot(96, [[4, 4]], [true], 20), 0)).toBe(0)
    // 15px across and 15px up: 21px away.
    expect(nearestLine(plot(81, [[4, 4]], [true], 115), 1)).toBe(0)
    expect(nearestLine(plot(76, [[4, 4]], [true], 120), 1)).toBeNull()
  })

  it('picks only lines with a row there, not a count filled in as 0', () => {
    expect(nearestLine(plot(100, [[0, 4], [3, 3]]), 0, (line) => line !== 0)).toBe(1)
    expect(nearestLine(plot(100, [[0, 4]]), 0, () => false)).toBeNull()
  })
})
