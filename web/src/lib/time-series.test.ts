import { describe, expect, it } from 'vitest'
import type { AggregateQueryResult } from '@/lib/api'
import { bucketWidth, maxSeries, toTimeSeries } from '@/lib/time-series'

const minute = 60_000
const t0 = Date.parse('2026-12-03T10:00:00Z')
const iso = (ms: number) => new Date(ms).toISOString()

describe('toTimeSeries', () => {
  it('reads bucket widths from time() column names', () => {
    expect(bucketWidth('time(30s)')).toBe(30_000)
    expect(bucketWidth('time(5m)')).toBe(5 * minute)
    expect(bucketWidth('time(2h)')).toBe(2 * 60 * minute)
    expect(bucketWidth('time(1d)')).toBe(24 * 60 * minute)
    expect(bucketWidth('count(*)')).toBeUndefined()
  })

  it('fills every bucket of the requested range; counts default to 0, other aggregates leave gaps', () => {
    const result: AggregateQueryResult = {
      columns: [
        { name: 'time(5m)', type: 'time', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
        { name: 'avg(Elapsed)', type: 'number', kind: 'aggregate' },
      ],
      rows: [[iso(t0 + 5 * minute), 3, 12.5]],
      truncated: false,
      from: iso(t0 + 2 * minute),
      to: iso(t0 + 15 * minute),
    }

    expect(toTimeSeries(result)).toEqual({
      times: [t0, t0 + 5 * minute, t0 + 10 * minute],
      hidden: 0,
      series: [
        { label: 'count(*)', values: [0, 3, 0] },
        { label: 'avg(Elapsed)', values: [null, 12.5, null] },
      ],
    })
  })

  it('names series by group and aggregate, and keeps only the largest', () => {
    const services = Array.from({ length: maxSeries + 2 }, (_, i) => `s${i}`)
    const result: AggregateQueryResult = {
      columns: [
        { name: '@Service', type: 'string', kind: 'group' },
        { name: 'time(1m)', type: 'time', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: services.map((s, i) => [s, iso(t0), i]),
      truncated: false,
    }

    const series = toTimeSeries(result)!

    expect(series.times).toEqual([t0])
    expect(series.hidden).toBe(2)
    expect(series.series.map((s) => s.label)).toEqual(services.slice(2))
  })

  it('labels multiple aggregates per group', () => {
    const result: AggregateQueryResult = {
      columns: [
        { name: 'time(1m)', type: 'time', kind: 'group' },
        { name: 'Status', type: 'json', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
        { name: 'max(Elapsed)', type: 'number', kind: 'aggregate' },
      ],
      rows: [[iso(t0), 200, 1, 5]],
      truncated: false,
    }

    expect(toTimeSeries(result)!.series.map((s) => s.label)).toEqual(['200 · count(*)', '200 · max(Elapsed)'])
  })

  it('is null without a time column or rows', () => {
    const columns = [{ name: 'count(*)', type: 'number', kind: 'aggregate' }] as const
    expect(toTimeSeries({ columns: [...columns], rows: [[1]], truncated: false })).toBeNull()
    expect(
      toTimeSeries({ columns: [{ name: 'time(1m)', type: 'time', kind: 'group' }, ...columns], rows: [], truncated: false }),
    ).toBeNull()
  })
})
