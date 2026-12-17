import { describe, expect, it } from 'vitest'
import type { AggregateQueryResult } from '@/lib/api'
import { keepsExactIntegers, parseJson } from '@/lib/json'
import {
  checkNumbers,
  compactOptions,
  cssColor,
  gaugeScale,
  isAdditive,
  mapRowIndex,
  mapRows,
  maxHeatmapCells,
  niceCeiling,
  seriesColor,
  thresholdFor,
  toCategories,
  toHeatmap,
  toMapData,
  type Heatmap,
} from './panels'

const byService = (aggregate = 'count(*)', ordered = false): AggregateQueryResult => ({
  columns: [
    { name: '@Service', type: 'string', kind: 'group' },
    { name: aggregate, type: 'number', kind: 'aggregate' },
  ],
  rows: [
    ['web', 3],
    ['api', 7],
    ['db', 1],
    ['queue', 2],
    [null, 4],
  ],
  truncated: false,
  ordered,
})

describe('toCategories', () => {
  it('keeps the largest groups and adds up the rest of a count as Other', () => {
    expect(toCategories(byService(), 2)).toEqual({
      items: [
        { label: 'api', value: 7, group: ['api', undefined] },
        { label: '(none)', value: 4, group: [null, undefined] },
        { label: 'Other', value: 6, other: true },
      ],
      aggregate: 'count(*)',
      hidden: 0,
    })
  })

  it('leaves out the rest of an average (adding them up means nothing) and keeps the query’s order', () => {
    const data = toCategories(byService('avg(Elapsed)', true), 3)!
    expect(data.items.map((c) => c.label)).toEqual(['web', 'api', 'db'])
    expect(data.hidden).toBe(2)
  })

  it('leaves out the rest of a distinct count: a value in two groups is one value, not two', () => {
    const result: AggregateQueryResult = {
      columns: [
        { name: '@Service', type: 'string', kind: 'group' },
        { name: 'count(distinct UserId)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        ['a', 5],
        ['b', 4],
        ['c', 3],
      ],
      truncated: false,
    }
    expect(toCategories(result, 1)).toEqual({ items: [{ label: 'a', value: 5, group: ['a', undefined] }], aggregate: 'count(distinct UserId)', hidden: 2 })
  })

  it('adds up counts and sums only', () => {
    expect(['count(*)', 'count(UserId)', 'sum(Elapsed)', 'count(`distinct` + 1)'].map(isAdditive)).toEqual([true, true, true, true])
    expect(['count(distinct UserId)', 'avg(Elapsed)', 'max(Elapsed)', 'percentile(Elapsed, 95)'].map(isAdditive)).toEqual([false, false, false, false])
  })

  it('adds up a count named with as, by what it holds (Sol r3)', () => {
    const named = byService('n')
    named.columns[1] = { ...named.columns[1], of: 'count(*)' }
    expect(toCategories(named, 2)).toMatchObject({ items: [{ label: 'api' }, { label: '(none)' }, { label: 'Other', value: 6 }], aggregate: 'n', hidden: 0 })
    expect(toCategories(byService('n'), 2)).toMatchObject({ hidden: 3 })
  })

  it('needs a number aggregate and no time key', () => {
    expect(toCategories({ ...byService(), columns: [{ name: '@Service', type: 'string', kind: 'group' }, { name: 'last(@Message)', type: 'string', kind: 'aggregate' }] }, 5)).toBeNull()
    expect(toCategories({ columns: [{ name: 'time(5m)', type: 'time', kind: 'group' }, { name: 'count(*)', type: 'number', kind: 'aggregate' }], rows: [], truncated: false }, 5)).toBeNull()
  })

  it('names an ungrouped category after its aggregate', () => {
    expect(toCategories({ columns: [{ name: 'count(*)', type: 'number', kind: 'aggregate' }], rows: [[5]], truncated: false }, 5)!.items).toEqual([{ label: 'count(*)', value: 5 }])
  })
})

describe('toHeatmap', () => {
  const latency: AggregateQueryResult = {
    columns: [
      { name: 'time(5m)', type: 'time', kind: 'group' },
      { name: 'Elapsed - (Elapsed % 100)', type: 'number', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      ['2026-12-03T10:00:00+00:00', 200, 4],
      ['2026-12-03T10:00:00+00:00', 0, 10],
      ['2026-12-03T10:10:00+00:00', 100, 2],
    ],
    truncated: false,
  }

  it('lays buckets out ascending over gap-filled time, empty count cells being 0', () => {
    const map = toHeatmap(latency) as Heatmap
    expect(map.buckets.map((b) => b.label)).toEqual(['0', '100', '200'])
    expect(map.times).toHaveLength(3)
    expect(map.cells).toEqual([
      [10, 0, 0],
      [0, 0, 2],
      [4, 0, 0],
    ])
    expect(map.max).toBe(10)
    expect(map.bucket).toBe('Elapsed - (Elapsed % 100)')
  })

  it('fills empty cells of a count named with as with 0 too', () => {
    const named = { ...latency, columns: latency.columns.map((c, i) => (i === 2 ? { ...c, name: 'n', of: 'count(*)' } : c)) }
    expect((toHeatmap(named) as Heatmap).cells[0]).toEqual([10, 0, 0])
  })

  it('is null when rows share a cell, as a piped query that leaves a key out gives them', () => {
    const t = '2026-12-03T10:00:00+00:00'
    expect(toHeatmap({ ...latency, rows: [[t, 0, 10], [t, 0, 3]] })).toBeNull()
    // One of them of no value (an avg of nothing) too.
    expect(toHeatmap({ ...latency, rows: [[t, 0, null], [t, 0, 3]] })).toBeNull()
    expect(toHeatmap({ ...latency, rows: [[t, 0, 3], [t, 0, null]] })).toBeNull()
  })

  it('is null for two time columns (fields t, t as tt): the second is no bucket of values', () => {
    const t = '2026-12-03T10:00:00+00:00'
    const columns = [latency.columns[0], { ...latency.columns[0], name: 'tt' }, latency.columns[2]]
    expect(toHeatmap({ columns, rows: [[t, t, 10]], truncated: false })).toBeNull()
  })

  it('sorts text buckets by name, with none last', () => {
    const levels: AggregateQueryResult = {
      columns: [
        { name: 'time(5m)', type: 'time', kind: 'group' },
        { name: '@Level', type: 'string', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        ['2026-12-03T10:00:00+00:00', null, 1],
        ['2026-12-03T10:00:00+00:00', 'Warning', 1],
        ['2026-12-03T10:00:00+00:00', 'Error', 1],
      ],
      truncated: false,
    }
    expect((toHeatmap(levels) as Heatmap).buckets.map((b) => b.label)).toEqual(['Error', 'Warning', '(none)'])
  })

  it('sorts integers kept as their digits by their value', () => {
    const t = '2026-12-03T10:00:00+00:00'
    const big = { ...latency, rows: parseJson<unknown[][]>(`[["${t}", 12345678901234567890, 1], ["${t}", 9007199254740993, 1], ["${t}", 5, 1]]`) }
    expect((toHeatmap(big) as Heatmap).buckets.map((b) => b.label)).toEqual(['5', '9007199254740993', '12345678901234567890'])
  })

  // Opus r5: their doubles are equal, so they kept the result's order (which differs between stores).
  it.skipIf(!keepsExactIntegers)('orders integers whose doubles are equal by their digits, in either order given', () => {
    const t = '2026-12-03T10:00:00+00:00'
    const rows = [`["${t}", 18446744073709551616, 1]`, `["${t}", 18446744073709551615, 1]`, `["${t}", 9007199254740993, 1]`, `["${t}", 9007199254740992, 1]`]
    const expected = ['9007199254740992', '9007199254740993', '18446744073709551615', '18446744073709551616']
    for (const order of [rows, [...rows].reverse()]) {
      const big = { ...latency, rows: parseJson<unknown[][]>(`[${order.join(', ')}]`) }
      expect((toHeatmap(big) as Heatmap).buckets.map((b) => b.label)).toEqual(expected)
    }
  })

  it('needs time and exactly one other key', () => {
    expect(toHeatmap(byService())).toBeNull()
    expect(toHeatmap({ ...latency, truncated: true })).toBeNull()
  })

  it('says when there are too many cells to draw', () => {
    // 101 buckets, each at its own time 50 minutes apart: with the empty buckets between, more cells than a heatmap draws.
    const start = Date.parse('2026-12-03T00:00:00Z')
    const rows = Array.from({ length: 101 }, (_, b) => [new Date(start + b * 3_000_000).toISOString(), b * 100, 1])
    expect(101 * 101 * 3).toBeGreaterThan(maxHeatmapCells)
    expect(toHeatmap({ ...latency, rows })).toBe('too-large')
  })
})

describe('toMapData', () => {
  it('adds up counts by country code, whatever its case', () => {
    const data = toMapData({
      columns: [
        { name: 'client_geo.country_code', type: 'json', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        ['GB', 5],
        ['gb', 1],
        ['US', 3],
        [null, 2],
      ],
      truncated: false,
    })
    expect(data).toEqual({ kind: 'countries', values: new Map([['GB', 6], ['US', 3]]), unmatched: 2, aggregate: 'count(*)', max: 6 })
  })

  it('plots latitude and longitude keys as points, counting ones it can’t place as not on the map', () => {
    const data = toMapData({
      columns: [
        { name: 'client_geo.latitude', type: 'json', kind: 'group' },
        { name: 'client_geo.longitude', type: 'json', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        [51.5, -0.1, 4],
        ['-33.9', '18.4', 2],
        [95, 10, 1],
        [null, null, 3],
        ['', ' ', 10],
        [true, false, 20],
        // Antarctica and the far north are off the drawn map.
        [-75, 0, 40],
        [88, 0, 80],
      ],
      truncated: false,
    })
    expect(data).toEqual({
      kind: 'points',
      points: [
        { lat: 51.5, lon: -0.1, value: 4 },
        { lat: -33.9, lon: 18.4, value: 2 },
      ],
      unmatched: 1 + 3 + 10 + 20 + 40 + 80,
      aggregate: 'count(*)',
      max: 4,
    })
  })

  it('gives a place the rows the map counts, not those it leaves off (no value, or a point not above 0)', () => {
    const byCountry: AggregateQueryResult = {
      columns: [
        { name: 'country', type: 'json', kind: 'group' },
        { name: 'avg(x)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        ['US', 120],
        ['us', null],
      ],
      truncated: false,
    }
    expect(mapRows(byCountry, { keys: ['US'] })).toEqual([['US', 120]])
    const byPoint: AggregateQueryResult = {
      columns: [
        { name: 'lat', type: 'json', kind: 'group' },
        { name: 'lon', type: 'json', kind: 'group' },
        { name: 'sum(x)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        [1, 2, 5],
        ['1', '2', 0],
      ],
      truncated: false,
    }
    expect(mapRows(byPoint, { lat: 1, lon: 2 })).toEqual([[1, 2, 5]])
  })

  // Opus r5: each place filtered every row, so a map of 10,000 points read 10^8 rows (7 s) to work out its links.
  it('reads a map result’s rows once for all its places, and finds each place’s as the filter did', () => {
    const n = 10_000
    // String coordinates, as JSON group keys come; a country column first, which a points map doesn't use.
    const rows = Array.from({ length: n }, (_, i) => [String((i % 180) - 90), String(i / 100), i + 1])
    let reads = 0
    const counting = new Proxy(rows, {
      get(target, key, receiver) {
        if (typeof key === 'string' && /^\d+$/.test(key)) reads++
        return Reflect.get(target, key, receiver)
      },
    })
    const result: AggregateQueryResult = {
      columns: [
        { name: 'lat', type: 'json', kind: 'group' },
        { name: 'lon', type: 'json', kind: 'group' },
        { name: 'sum(x)', type: 'number', kind: 'aggregate' },
      ],
      rows: counting,
      truncated: false,
    }
    const at = mapRowIndex(result)
    const found = rows.filter((row, i) => at({ lat: (i % 180) - 90, lon: i / 100 }).length === 1 && at({ lat: (i % 180) - 90, lon: i / 100 })[0] === row)
    expect(found).toHaveLength(n)
    // Each row once to index it, and once more for each lookup that returns it (twice per place here).
    expect(reads).toBe(3 * n)
    // -0 is 0, as the filter compared them; a place of several rows has them in the result's order.
    const twice: AggregateQueryResult = { ...result, rows: [[0, 1, 2], ['-0', '1', 3]] }
    expect(mapRowIndex(twice)({ lat: -0, lon: 1 })).toEqual([[0, 1, 2], ['-0', '1', 3]])
    const countries: AggregateQueryResult = {
      columns: [{ name: 'country', type: 'json', kind: 'group' }, result.columns[2]],
      rows: [['us', 1], ['FR', 2], ['US ', 3]],
      truncated: false,
    }
    expect(mapRowIndex(countries)({ keys: ['US', 'FR', 'US'] })).toEqual([['us', 1], ['FR', 2], ['US ', 3]])
  })

  it('needs a location key', () => {
    expect(toMapData({ ...byService(), columns: [...byService().columns.slice(0, 1), { name: '@Level', type: 'string', kind: 'group' }, byService().columns[1]] })).toBeNull()
  })
})

describe('colours and thresholds', () => {
  it('maps palette names to the theme and keeps #rrggbb', () => {
    expect(cssColor('red')).toBe('var(--series-8)')
    expect(cssColor('#AABBCC')).toBe('#aabbcc')
    expect(cssColor('chartreuse', 'x')).toBe('x')
    expect(seriesColor({ colors: ['green'] }, 0)).toBe('var(--series-6)')
    expect(seriesColor({ colors: ['green'] }, 1)).toBe('var(--series-2)')
  })

  it("doesn't repeat a chosen colour in the series after the chosen ones", () => {
    const colors = (chosen: string[]) => Array.from({ length: 8 }, (_, i) => seriesColor({ colors: chosen }, i))
    // Green is series 6's own colour: it takes blue, the one series 1 left free.
    expect(colors(['green'])).toEqual([6, 2, 3, 4, 5, 1, 7, 8].map((n) => `var(--series-${n})`))
    expect(colors(['red', 'blue'])).toEqual([8, 1, 3, 4, 5, 6, 7, 2].map((n) => `var(--series-${n})`))
    expect(colors(['teal', 'yellow', 'pink'])).toEqual([3, 4, 5, 1, 2, 6, 7, 8].map((n) => `var(--series-${n})`))
    expect(new Set(colors(['#123456', 'orange'])).size).toBe(8)
    expect(seriesColor({ colors: ['#123456', 'orange'] }, 1)).toBe('var(--series-2)')
  })

  it('picks the highest step at or below the value', () => {
    const steps = [
      { value: 0, color: 'green' },
      { value: 500, color: 'yellow' },
      { value: 1000, color: 'red' },
    ]
    expect(thresholdFor(-1, steps)).toBeUndefined()
    expect(thresholdFor(500, steps)?.color).toBe('yellow')
    expect(thresholdFor(5000, steps)?.color).toBe('red')
    expect(thresholdFor(5, null)).toBeUndefined()
  })

  it('scales a gauge to its settings, else a round number above the value and thresholds', () => {
    expect(gaugeScale(40, { min: 10, max: 90 })).toEqual({ min: 10, max: 90 })
    expect(gaugeScale(730, null)).toEqual({ min: 0, max: 1000 })
    expect(gaugeScale(10, { thresholds: [{ value: 1000, color: 'red' }] })).toEqual({ min: 0, max: 2000 })
    expect(gaugeScale(null, null)).toEqual({ min: 0, max: 1 })
    expect([niceCeiling(0.3), niceCeiling(3), niceCeiling(21), niceCeiling(4800)]).toEqual([0.5, 5, 25, 5000])
  })

  it('refuses half-typed numbers the visualization shows, and drops the ones it doesn’t', () => {
    const options = { min: Number.NaN, limit: Number.NaN, thresholds: [{ value: 1, color: 'red' }, { value: Number.NaN, color: 'green' }] }
    expect(checkNumbers('gauge', options).errors).toEqual({ min: 'Enter a number.', 'thresholds[1].value': 'Enter a number.' })
    const pie = checkNumbers('pie', options)
    expect(pie.errors).toEqual({ limit: 'Enter a number.' })
    expect(pie.options).toEqual({ min: null, limit: Number.NaN, thresholds: [{ value: 1, color: 'red' }] })
    expect(checkNumbers('gauge', { min: 0, max: null, thresholds: [{ value: 5, color: 'red' }] }).errors).toEqual({})
  })

  it('refuses a number of categories that is not a whole number from 1 to 50 where it is shown', () => {
    const error = { limit: 'Enter a whole number from 1 to 50.' }
    for (const limit of [2.5, 1e20, 0, -3, 51]) expect(checkNumbers('pie', { limit }).errors).toEqual(error)
    for (const limit of [1, 50]) expect(checkNumbers('bar', { limit }).errors).toEqual({})
    // Not shown on a gauge: dropped rather than refused where it can't be fixed.
    expect(checkNumbers('gauge', { limit: 2.5, min: 1 })).toEqual({ errors: {}, options: { limit: null, min: 1 } })
  })

  it('drops unset options, and all of them to none', () => {
    expect(compactOptions({ donut: null, colors: [], thresholds: [], unit: '' })).toBeNull()
    expect(compactOptions({ donut: true, limit: 3, colors: ['red'] })).toEqual({ donut: true, limit: 3, colors: ['red'] })
    // A full pie is the default: not set, as the server saves it.
    expect(compactOptions({ donut: false })).toBeNull()
  })
})
