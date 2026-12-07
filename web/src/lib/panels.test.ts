import { describe, expect, it } from 'vitest'
import type { AggregateQueryResult } from '@/lib/api'
import { compactOptions, cssColor, gaugeScale, niceCeiling, seriesColor, thresholdFor, toCategories, toHeatmap, toMapData } from './panels'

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
        { label: 'api', value: 7 },
        { label: '(none)', value: 4 },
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
    const map = toHeatmap(latency)!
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
    expect(toHeatmap(levels)!.buckets.map((b) => b.label)).toEqual(['Error', 'Warning', '(none)'])
  })

  it('needs time and exactly one other key', () => {
    expect(toHeatmap(byService())).toBeNull()
    expect(toHeatmap({ ...latency, truncated: true })).toBeNull()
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

  it('plots latitude and longitude keys as points, leaving out ones off the globe', () => {
    const data = toMapData({
      columns: [
        { name: 'client_geo.latitude', type: 'json', kind: 'group' },
        { name: 'client_geo.longitude', type: 'json', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [
        [51.5, -0.1, 4],
        [95, 10, 1],
        [null, null, 3],
      ],
      truncated: false,
    })
    expect(data).toEqual({ kind: 'points', points: [{ lat: 51.5, lon: -0.1, value: 4 }], aggregate: 'count(*)', max: 4 })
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

  it('drops unset options, and all of them to none', () => {
    expect(compactOptions({ donut: null, colors: [], thresholds: [], unit: '' })).toBeNull()
    expect(compactOptions({ donut: false, limit: 3, colors: ['red'] })).toEqual({ donut: false, limit: 3, colors: ['red'] })
  })
})
