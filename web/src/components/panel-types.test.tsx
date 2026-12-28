import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import { setEditorText } from '@/test/editor'
import type { AggregateResult, Dashboard, DashboardPanel, Role } from '@/lib/api'

// uPlot draws on a canvas jsdom doesn't have.
vi.mock('uplot', () => ({
  default: class {
    setSize() {}
    destroy() {}
  },
}))

type Handler = (init: RequestInit | undefined) => Response

const byService: AggregateResult = {
  columns: [
    { name: '@Service', type: 'string', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['api', 7],
    ['web', 2],
    ['db', 1],
  ],
  truncated: false,
}

// Recent 5-minute buckets: a heatmap runs from its first bucket to the dashboard's range end (now), so fixed dates would
// grow past its cell limit as time goes on.
const bucket = (back: number) => new Date((Math.floor(Date.now() / 300_000) - back) * 300_000).toISOString()

const latency: AggregateResult = {
  columns: [
    { name: 'time(5m)', type: 'time', kind: 'group' },
    { name: 'Elapsed - (Elapsed % 100)', type: 'number', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    [bucket(2), 0, 10],
    [bucket(2), 200, 4],
    [bucket(1), 100, 2],
  ],
  truncated: false,
}

const byCountry: AggregateResult = {
  columns: [
    { name: 'client_geo.country_code', type: 'json', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['GB', 120],
    ['US', 80],
    ['ZZ', 3],
  ],
  truncated: false,
}

const byPoint: AggregateResult = {
  columns: [
    { name: 'client_geo.latitude', type: 'json', kind: 'group' },
    { name: 'client_geo.longitude', type: 'json', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ],
  rows: [
    [51.5, -0.1, 9],
    [40.7, -74, 3],
  ],
  truncated: false,
}

const one = (name: string, value: number): AggregateResult => ({ columns: [{ name, type: 'number', kind: 'aggregate' }], rows: [[value]], truncated: false })

const results: Record<string, AggregateResult> = {
  'select count(*) group by @Service': byService,
  'select count(*) group by time(5m), Elapsed - Elapsed % 100': latency,
  'select count(*) group by client_geo.country_code': byCountry,
  'select count(*) group by client_geo.latitude, client_geo.longitude': byPoint,
  'select avg(Elapsed)': one('avg(Elapsed)', 1500),
  'select count(*)': one('count(*)', 42),
  'select count(*) group by time(5m), @Service': { ...latency, columns: [latency.columns[0], { name: '@Service', type: 'string', kind: 'group' }, latency.columns[2]] },
  // The bucket twice (fields t, t as tt): no second axis to place rows by.
  '| stats count(*) as n by time(5m) as t | fields t, t as tt, n': {
    columns: [
      { name: 't', of: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'tt', of: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'n', of: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [['2026-12-03T10:00:00+00:00', '2026-12-03T10:00:00+00:00', 3]],
    truncated: false,
  },
  // Two hosts' rows in one bucket and service: fields left Host out.
  '| stats count(*) by time(5m), @Service, Host | fields time(5m), @Service, count(*)': {
    ...latency,
    columns: [latency.columns[0], { name: '@Service', type: 'string', kind: 'group' }, latency.columns[2]],
    rows: [
      ['2026-12-03T10:00:00+00:00', 'api', 3],
      ['2026-12-03T10:00:00+00:00', 'api', 4],
    ],
  },
  'select count(*) group by @Service order by @Service': {
    ...byService,
    rows: [
      ['a', 5],
      ['b', 0],
      ['c', 3],
    ],
  },
  'select last(@Message)': { columns: [{ name: 'last(@Message)', type: 'string', kind: 'aggregate' }], rows: [['done']], truncated: false },
  // 101 buckets, each at its own time 50 minutes apart: with the empty buckets beside each, over 20,000 cells.
  'select count(*) group by time(5m), Elapsed - Elapsed % 1': {
    ...latency,
    rows: Array.from({ length: 101 }, (_, b) => [new Date(Date.parse('2026-12-03T00:00:00Z') + b * 3_000_000).toISOString(), b, 1]),
  },
}

const panel = (title: string, query: string, visualization: DashboardPanel['visualization'], options?: DashboardPanel['options']): DashboardPanel => ({
  title,
  query,
  visualization,
  width: 6,
  height: 2,
  ...(options !== undefined && { options }),
})

const board = (panels: DashboardPanel[]): Dashboard => ({
  id: 7,
  title: 'Types',
  timeRange: '1h',
  refreshInterval: null,
  panels,
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
  version: 3,
})

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    if (url === '/api/query') {
      const { query } = JSON.parse(String(init?.body)) as { query: string }
      return results[query] ? Response.json(results[query]) : Response.json({ errors: { query: ['Unknown'] } }, { status: 400 })
    }
    if (url.startsWith('/api/events')) return Response.json({ events: [], next: null })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const sentBody = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([u, init]) => String(u) === url && init?.method === method)?.[1]?.body)) as unknown

const show = (panels: DashboardPanel[]) => {
  stubApi('Viewer', { 'GET /api/dashboards/7': () => Response.json(board(panels)) })
  return renderApp('/dashboards/7')
}

describe('Panel types', () => {
  it('draws a pie (a donut) of the largest groups, with a legend naming each slice’s value and share', async () => {
    show([panel('Share', 'select count(*) group by @Service', 'pie', { donut: true, limit: 2, colors: ['purple'] })])

    // Loading the dashboard and its pie can take past the default second when the suite runs under load.
    const region = await screen.findByRole('region', { name: 'Share' }, { timeout: 5000 })
    const pie = await within(region).findByRole('img', { name: /^Pie: Share: / }, { timeout: 5000 })
    expect(pie).toHaveAccessibleName('Pie: Share: api 7 (70%), web 2 (20%), Other 1 (10%)')
    // One slice each, with its own tooltip; the chosen colour first, Other in gray.
    const slices = pie.querySelectorAll('path')
    expect([...slices].map((s) => s.querySelector('title')?.textContent)).toEqual(['api: 7 (70%)', 'web: 2 (20%)', 'Other: 1 (10%)'])
    expect(slices[0]).toHaveAttribute('fill', 'var(--series-7)')
    expect(slices[2]).toHaveAttribute('fill', 'var(--muted-foreground)')
    // The donut's hole shows the total.
    expect(within(pie).getByText('10')).toBeInTheDocument()
    const legend = within(region).getByRole('list', { name: 'Legend' })
    expect(within(legend).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['api7 · 70%', 'web2 · 20%', 'Other1 · 10%'])
  })

  it('colours each slice and its legend entry alike, even past a zero group', async () => {
    show([panel('Ordered', 'select count(*) group by @Service order by @Service', 'pie', { colors: ['blue', 'orange', 'teal'] })])

    const region = await screen.findByRole('region', { name: 'Ordered' })
    const pie = await within(region).findByRole('img', { name: /^Pie: Ordered/ })
    const fills = Object.fromEntries([...pie.querySelectorAll('path')].map((p) => [p.getAttribute('data-slice'), p.getAttribute('fill')]))
    expect(fills).toEqual({ a: 'var(--series-1)', c: 'var(--series-3)' })
    const legend = within(region).getByRole('list', { name: 'Legend' })
    expect(within(legend).getAllByRole('listitem').map((li) => li.getAttribute('data-color'))).toEqual(['var(--series-1)', null, 'var(--series-3)'])
  })

  it('draws bars with their values, coloured by threshold, horizontal or vertical', async () => {
    show([
      panel('Across', 'select count(*) group by @Service', 'bar', { thresholds: [{ value: 5, color: 'red' }] }),
      panel('Up', 'select count(*) group by @Service', 'bar', { orientation: 'vertical' }),
    ])

    const across = await within(await screen.findByRole('region', { name: 'Across' })).findByRole('img', { name: /^Bar: Across/ })
    expect(across).toHaveAccessibleName('Bar: Across: api 7, web 2, db 1')
    const bars = [...across.querySelectorAll<HTMLElement>('.absolute')]
    expect(bars.map((b) => parseFloat(b.style.width))).toEqual([100, expect.closeTo((2 / 7) * 100, 3), expect.closeTo((1 / 7) * 100, 3)])
    expect(bars.map((b) => b.style.background)).toEqual(['var(--series-8)', 'var(--series-1)', 'var(--series-1)'])

    const up = await within(screen.getByRole('region', { name: 'Up' })).findByRole('img', { name: /^Bar: Up/ })
    expect([...up.querySelectorAll<HTMLElement>('.absolute')].map((b) => parseFloat(b.style.height))).toEqual([
      100,
      expect.closeTo((2 / 7) * 100, 3),
      expect.closeTo((1 / 7) * 100, 3),
    ])
    expect(within(up).getByText('api')).toBeInTheDocument()
  })

  it('draws a heatmap of time × bucket, with a tooltip on every cell', async () => {
    show([panel('Latency', 'select count(*) group by time(5m), Elapsed - Elapsed % 100', 'heatmap')])

    const map = await within(await screen.findByRole('region', { name: 'Latency' })).findByRole('img', { name: /^Heatmap: Latency/ })
    expect(map).toHaveAccessibleName(
      'Heatmap: Latency: count(*) by Elapsed - (Elapsed % 100) over time, 3 buckets from 0 to 200, highest 10',
    )
    const cells = [...map.querySelectorAll('rect')]
    expect(cells).toHaveLength(3)
    // The largest bucket is the top row; the darkest cell is the highest count.
    const darkest = cells.find((c) => c.getAttribute('fill-opacity') === '1')!
    expect(darkest.querySelector('title')?.textContent).toMatch(/Elapsed - \(Elapsed % 100\) 0: 10$/)
    expect(darkest).toHaveAttribute('y', '2')
  })

  it('draws a gauge between its minimum and maximum, saying which threshold the value reached', async () => {
    show([
      panel('Slow', 'select avg(Elapsed)', 'gauge', {
        max: 2000,
        unit: 'ms',
        thresholds: [
          { value: 500, color: 'yellow' },
          { value: 1000, color: 'red' },
        ],
      }),
    ])

    const meter = await within(await screen.findByRole('region', { name: 'Slow' })).findByRole('meter', { name: 'Gauge: Slow' })
    expect(meter).toHaveAttribute('aria-valuemin', '0')
    expect(meter).toHaveAttribute('aria-valuemax', '2000')
    expect(meter).toHaveAttribute('aria-valuenow', '1500')
    expect(meter).toHaveAttribute('aria-valuetext', '1,500 ms (at or above 1,000 ms)')
    expect(within(meter).getByText('1,500 ms')).toBeInTheDocument()
    expect(within(meter).getByText(/≥ 1,000 ms/)).toBeInTheDocument()
    // The value's arc is in the threshold's colour.
    expect(meter.querySelector('path[stroke="var(--series-8)"][stroke-width="10"]')).not.toBeNull()
  })

  it('marks a single value with its threshold and unit', async () => {
    show([panel('Total', 'select count(*)', 'value', { unit: 'events', thresholds: [{ value: 10, color: '#00aa00' }, { value: 100, color: 'red' }] })])

    const region = await screen.findByRole('region', { name: 'Total' })
    expect(await within(region).findByText('42 events')).toBeInTheDocument()
    expect(within(region).getByText('≥ 10 events')).toBeInTheDocument()
    expect(region.querySelector('[data-threshold]')).toHaveAttribute('data-threshold', '#00aa00')
  })

  it('shades countries on a bundled world map, and lists the largest as text', async () => {
    show([panel('Visitors', 'select count(*) group by client_geo.country_code', 'map', { colors: ['green'] })])

    const region = await screen.findByRole('region', { name: 'Visitors' })
    const map = await within(region).findByRole('img', { name: /^Map: Visitors/ }, { timeout: 5000 })
    expect(map).toHaveAccessibleName('Map: Visitors: count(*) by country, 2 places; most: United Kingdom 120, United States of America 80')
    const uk = map.querySelector('path[data-country="GB"]')!
    expect(uk).toHaveAttribute('fill', 'var(--series-6)')
    expect(uk).toHaveAttribute('fill-opacity', '1')
    expect(uk.querySelector('title')).toHaveTextContent('United Kingdom: 120')
    expect(map.querySelector('path[data-country="FR"]')).toHaveAttribute('fill', 'var(--muted)')
    const places = within(region).getByRole('list', { name: 'Largest places' })
    expect(within(places).getAllByRole('listitem').map((p) => p.textContent)).toEqual(['United Kingdom 120', '· United States of America 80', '· 3 not on the map'])
  })

  it('plots latitude and longitude as circles sized by value', async () => {
    show([panel('Where', 'select count(*) group by client_geo.latitude, client_geo.longitude', 'map')])

    const map = await within(await screen.findByRole('region', { name: 'Where' })).findByRole('img', { name: /^Map: Where/ }, { timeout: 5000 })
    const circles = [...map.querySelectorAll('circle')]
    expect(circles.map((c) => c.querySelector('title')?.textContent)).toEqual(['51.50, -0.10: 9', '40.70, -74.00: 3'])
    expect(circles[0]).toHaveAttribute('cx', String(-0.1 + 180))
  })

  it('shows a table, saying why, when the result doesn’t fit the panel type', async () => {
    show([
      panel('Pie over time', 'select count(*) group by time(5m), @Service', 'pie'),
      panel('Flat heatmap', 'select count(*) group by @Service', 'heatmap'),
      panel('No places', 'select count(*) group by time(5m), Elapsed - Elapsed % 100', 'map'),
    ])

    const pie = await screen.findByRole('region', { name: 'Pie over time' })
    expect(await within(pie).findByText('A pie groups by a category, not time(…); showing a table.')).toBeInTheDocument()
    expect(within(pie).getByRole('table')).toBeInTheDocument()
    const heat = screen.getByRole('region', { name: 'Flat heatmap' })
    expect(await within(heat).findByText(/Group by time\(…\) and one other key for a heatmap/)).toBeInTheDocument()
    const map = screen.getByRole('region', { name: 'No places' })
    expect(await within(map).findByText(/Group by a country code/)).toBeInTheDocument()
  })

  it('says two rows share a cell when a piped query’s fields leave a key out', async () => {
    const query = '| stats count(*) by time(5m), @Service, Host | fields time(5m), @Service, count(*)'
    show([panel('Chart', query, 'chart'), panel('Heat', query, 'heatmap')])

    for (const name of ['Chart', 'Heat']) {
      const region = await screen.findByRole('region', { name })
      expect(await within(region).findByText(/Two rows share a time bucket and keys/)).toBeInTheDocument()
    }
  })

  it('says why a result with two time columns isn’t charted', async () => {
    const query = '| stats count(*) as n by time(5m) as t | fields t, t as tt, n'
    show([panel('Twice', query, 'chart'), panel('Twice heat', query, 'heatmap')])

    for (const name of ['Twice', 'Twice heat']) {
      const region = await screen.findByRole('region', { name })
      expect(await within(region).findByText('More than one time(…) column to place rows by; showing a table.')).toBeInTheDocument()
    }
  })

  it('says why a heatmap with too many cells, or a gauge without a number, isn’t drawn', async () => {
    show([
      panel('Dense', 'select count(*) group by time(5m), Elapsed - Elapsed % 1', 'heatmap'),
      panel('Last', 'select last(@Message)', 'gauge'),
    ])

    const dense = await screen.findByRole('region', { name: 'Dense' })
    expect(await within(dense).findByText(/Too many time buckets × values for a heatmap \(over 20,000 cells\)/)).toBeInTheDocument()
    const last = screen.getByRole('region', { name: 'Last' })
    expect(await within(last).findByText('A gauge needs a number aggregate (select avg(Elapsed)); showing the value.')).toBeInTheDocument()
    expect(within(last).getByText('done')).toBeInTheDocument()
  })

  it('lets the keyboard reach each panel’s result and open it with Enter', async () => {
    const actor = userEvent.setup()
    const { router } = show([panel('Share', 'select count(*) group by @Service', 'pie')])

    const region = await screen.findByRole('region', { name: 'Share' })
    await within(region).findByRole('img', { name: /^Pie: Share/ })
    const result = within(region).getByRole('group', { name: 'Share (pie)' })
    expect(result).toHaveAttribute('tabindex', '0')
    // Described by the result's summary and how to open it.
    expect(result).toHaveAccessibleDescription('Pie: Share: api 7 (70%), web 2 (20%), db 1 (10%) Press Enter to open in Events.')
    result.focus()
    expect(result).toHaveFocus()
    await actor.keyboard('{Enter}')
    await waitFor(() => expect(router.state.location.pathname).toBe('/events'))
    expect(router.state.location.search).toMatchObject({ filter: 'select count(*) group by @Service' })
  })
})

describe('Panel options editor', () => {
  it('saves a gauge’s range, unit, colour and thresholds, and only the options its type reads are shown', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Latency', 'select count(*)', 'chart')])
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': (init) => Response.json({ ...initial, ...(JSON.parse(String(init?.body)) as object) }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Types' })
    const first = within(form).getByRole('group', { name: 'Panel 1' })

    // A chart reads series colours only.
    const options = () => within(first).getByRole('group', { name: 'Options' })
    expect(within(options()).getByText('Series colours')).toBeInTheDocument()
    expect(within(options()).queryByText('Thresholds')).not.toBeInTheDocument()

    setEditorText('select avg(Elapsed)', 'Panel 1 query')
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'gauge')
    expect(within(first).getByText('One number: select avg(Elapsed).')).toBeInTheDocument()
    await actor.type(within(options()).getByLabelText('Maximum'), '2000')
    await actor.type(within(options()).getByLabelText('Unit'), 'ms')
    await actor.selectOptions(within(options()).getByRole('combobox', { name: 'Panel 1 colour' }), 'teal')
    await actor.click(within(options()).getByRole('button', { name: 'Add threshold' }))
    await actor.click(within(options()).getByRole('button', { name: 'Add threshold' }))
    const second = within(options()).getByRole('textbox', { name: 'Panel 1 threshold 2 value' })
    await actor.clear(second)
    await actor.type(second, '1000')
    await actor.selectOptions(within(options()).getByRole('combobox', { name: 'Panel 1 threshold 2 colour' }), 'custom')
    expect(within(options()).getByLabelText('Panel 1 threshold 2 colour (custom)')).toHaveValue('#257de0')

    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    await screen.findByRole('heading', { name: 'Types' })
    expect(sentBody(fetchMock, 'PUT', '/api/dashboards/7')).toMatchObject({
      panels: [
        {
          title: 'Latency',
          query: 'select avg(Elapsed)',
          visualization: 'gauge',
          options: {
            max: 2000,
            unit: 'ms',
            colors: ['teal'],
            thresholds: [
              { value: 0, color: 'green' },
              { value: 1000, color: '#257de0' },
            ],
          },
        },
      ],
    })
  })

  it('edits a pie’s categories, donut and series colours, and keeps options when the type changes and back', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Share', 'select count(*) group by @Service', 'pie', { colors: ['red'] })])
    const fetchMock = stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': (init) => Response.json({ ...initial, ...(JSON.parse(String(init?.body)) as object) }),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const first = within(screen.getByRole('form', { name: 'Edit Types' })).getByRole('group', { name: 'Panel 1' })
    const options = () => within(first).getByRole('group', { name: 'Options' })

    await actor.click(within(options()).getByLabelText('Donut'))
    await actor.type(within(options()).getByLabelText('Categories'), '4')
    await actor.click(within(options()).getByRole('button', { name: 'Add colour' }))
    expect(within(options()).getByRole('combobox', { name: 'Panel 1 series 2 colour' })).toHaveValue('orange')
    await actor.click(within(options()).getByRole('button', { name: 'Remove series 1 colour' }))

    // A table reads no options; back to a pie, they are all still there.
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'table')
    expect(within(first).queryByRole('group', { name: 'Options' })).not.toBeInTheDocument()
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'pie')
    expect(within(options()).getByLabelText('Donut')).toBeChecked()

    await actor.click(screen.getByRole('button', { name: 'Save' }))
    await screen.findByRole('heading', { name: 'Types' })
    expect(sentBody(fetchMock, 'PUT', '/api/dashboards/7')).toMatchObject({
      panels: [{ visualization: 'pie', options: { donut: true, limit: 4, colors: ['orange'] } }],
    })
  })

  it('shows the server’s errors for a panel’s options', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Slow', 'select avg(Elapsed)', 'gauge', { thresholds: [{ value: 5, color: 'red' }, { value: 1, color: 'green' }] })])
    stubApi('Editor', {
      'GET /api/dashboards/7': () => Response.json(initial),
      'PUT /api/dashboards/7': () =>
        Response.json(
          { title: 'Invalid dashboard', errors: { 'panels[0].options.thresholds[1].value': ['Enter thresholds from lowest to highest, each larger than the one before.'] } },
          { status: 400 },
        ),
    })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    await actor.click(screen.getByRole('button', { name: 'Save' }))

    const options = within(screen.getByRole('group', { name: 'Panel 1' })).getByRole('group', { name: 'Options' })
    // Under its row, naming it, and describing (and marking) the field.
    const message = 'Threshold 2: Enter thresholds from lowest to highest, each larger than the one before.'
    expect(await within(options).findByText(message)).toBeInTheDocument()
    const value = within(options).getByRole('textbox', { name: 'Panel 1 threshold 2 value' })
    expect(value).toHaveAccessibleDescription(message)
    expect(value).toHaveAttribute('aria-invalid', 'true')
    expect(within(options).getByRole('textbox', { name: 'Panel 1 threshold 1 value' })).not.toHaveAttribute('aria-invalid')
    expect(screen.getByText('Fix the highlighted fields, then save.')).toBeInTheDocument()
  })

  it('won’t save a threshold left empty or half typed', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Slow', 'select avg(Elapsed)', 'gauge', { thresholds: [{ value: 5, color: 'red' }] })])
    const fetchMock = stubApi('Editor', { 'GET /api/dashboards/7': () => Response.json(initial) })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const options = within(screen.getByRole('group', { name: 'Panel 1' })).getByRole('group', { name: 'Options' })
    const value = within(options).getByRole('textbox', { name: 'Panel 1 threshold 1 value' })

    // Cleared, it stays empty (not 0) and isn't saved.
    await actor.clear(value)
    expect(value).toHaveValue('')
    expect(value).toHaveAttribute('aria-invalid', 'true')
    await actor.click(screen.getByRole('button', { name: 'Save' }))
    expect(await within(options).findByText('Threshold 1: Enter a number.')).toBeInTheDocument()
    // Half typed, the same.
    await actor.type(value, '1e')
    await actor.click(screen.getByRole('button', { name: 'Save' }))
    expect(within(options).getByText('Threshold 1: Enter a number.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  })

  it('won’t save a number of categories that isn’t a whole number from 1 to 50', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Services', 'select count(*) group by @Service', 'pie')])
    const fetchMock = stubApi('Editor', { 'GET /api/dashboards/7': () => Response.json(initial) })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const options = within(screen.getByRole('group', { name: 'Panel 1' })).getByRole('group', { name: 'Options' })
    const categories = within(options).getByLabelText('Categories')

    for (const typed of ['2.5', '1e20']) {
      await actor.clear(categories)
      await actor.type(categories, typed)
      await actor.click(screen.getByRole('button', { name: 'Save' }))
      expect(await within(options).findByText('Enter a whole number from 1 to 50.')).toBeInTheDocument()
      expect(categories).toHaveAttribute('aria-invalid', 'true')
    }
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
  })

  it('offers Default for a single colour only, so the series colours never shift', async () => {
    const actor = userEvent.setup()
    const initial = board([panel('Bars', 'select count(*) group by @Service', 'bar', { colors: ['red', 'green'] })])
    stubApi('Editor', { 'GET /api/dashboards/7': () => Response.json(initial) })

    renderApp('/dashboards/7')
    await actor.click(await screen.findByRole('button', { name: 'Edit' }))
    const first = within(screen.getByRole('form', { name: 'Edit Types' })).getByRole('group', { name: 'Panel 1' })
    const options = () => within(first).getByRole('group', { name: 'Options' })
    const colour = () => within(options()).getByRole('combobox', { name: 'Panel 1 colour' })
    // Two colours (kept from a chart's series): no Default, which would make the bars green.
    expect(colour()).toHaveValue('red')
    expect(within(colour()).queryByRole('option', { name: 'Default' })).not.toBeInTheDocument()

    // As a chart, remove the second; back to bars, Default clears the one colour.
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'chart')
    await actor.click(within(options()).getByRole('button', { name: 'Remove series 2 colour' }))
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'bar')
    await actor.selectOptions(colour(), 'Default')
    expect(colour()).toHaveValue('')
    await actor.selectOptions(within(first).getByLabelText('Show as'), 'chart')
    expect(within(options()).getByText('The default palette, in order.')).toBeInTheDocument()
  })
})
