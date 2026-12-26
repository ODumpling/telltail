import { dropsGroups, hasOrderBy } from '@/lib/api'
import { describe, expect, it } from 'vitest'
import type { AggregateQueryResult } from '@/lib/api'
import { bucketWidth, isolatedPoints, maxSeries, toTimeSeries } from '@/lib/time-series'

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
        // The count's empty buckets are filled in as 0 (and marked, having no row).
        { label: 'count(*)', aggregate: 1, values: [0, 3, 0], filled: [true, false, true] },
        { label: 'avg(Elapsed)', aggregate: 2, values: [null, 12.5, null] },
      ],
    })
  })

  // #343: a later stats' time(1d) re-buckets the hours before it; its max isn't a count, so its empty days aren't 0.
  it('charts a later stats by its own buckets', () => {
    const day = 24 * 60 * minute
    const result: AggregateQueryResult = {
      columns: [
        { name: 'time(1d)', type: 'time', kind: 'group' },
        { name: 'peak', type: 'number', kind: 'aggregate', of: 'max(n)' },
        { name: 'hours', type: 'number', kind: 'aggregate', of: 'count(*)' },
      ],
      rows: [[iso(Date.parse('2026-12-04T00:00:00Z')), 5, 3]],
      truncated: false,
      from: '2026-12-03T00:00:00Z',
      to: '2026-12-05T00:00:00Z',
    }

    const midnight = Date.parse('2026-12-03T00:00:00Z')
    expect(toTimeSeries(result)).toEqual({
      times: [midnight, midnight + day],
      hidden: 0,
      series: [
        { label: 'peak', aggregate: 1, values: [null, 5] },
        { label: 'hours', aggregate: 2, values: [0, 3], filled: [true, false] },
      ],
    })
  })

  // Sol r3: a piped query's `count(*) as n by time(5m) as t` was neither filled nor read as 5-minute buckets.
  it('reads columns named with as by what they hold', () => {
    const result: AggregateQueryResult = {
      columns: [
        { name: 't', type: 'time', kind: 'group', of: 'time(5m)' },
        { name: 'n', type: 'number', kind: 'aggregate', of: 'count(*)' },
      ],
      rows: [[iso(t0 + 5 * minute), 3]],
      truncated: false,
      from: iso(t0 + 2 * minute),
      to: iso(t0 + 15 * minute),
    }

    expect(toTimeSeries(result)).toEqual({
      times: [t0, t0 + 5 * minute, t0 + 10 * minute],
      hidden: 0,
      series: [{ label: 'n', aggregate: 1, values: [0, 3, 0], filled: [true, false, true] }],
    })
  })

  it('leaves gaps for counts too when having or limit may have dropped buckets', () => {
    const result: AggregateQueryResult = {
      columns: [
        { name: 'time(5m)', type: 'time', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [[iso(t0 + 5 * minute), 30]],
      truncated: false,
      partial: true,
      from: iso(t0),
      to: iso(t0 + 15 * minute),
    }

    expect(toTimeSeries(result)!.series).toEqual([{ label: 'count(*)', aggregate: 1, values: [null, 30, null] }])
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

  it('keeps the first series to appear when the query orders the rows', () => {
    const services = Array.from({ length: maxSeries + 2 }, (_, i) => `s${i}`)
    const result: AggregateQueryResult = {
      columns: [
        { name: '@Service', type: 'string', kind: 'group' },
        { name: 'time(1m)', type: 'time', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: services.map((s, i) => [s, iso(t0), i]),
      truncated: false,
      ordered: true,
    }

    const series = toTimeSeries(result)!

    expect(series.hidden).toBe(2)
    expect(series.series.map((s) => s.label)).toEqual(services.slice(0, maxSeries))
  })

  it('plots only number aggregates', () => {
    const columns = [
      { name: 'time(1m)', type: 'time', kind: 'group' },
      { name: 'last(@Message)', type: 'string', kind: 'aggregate' },
      { name: 'last(Elapsed)', type: 'json', kind: 'aggregate' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ] as const

    expect(toTimeSeries({ columns: [...columns], rows: [[iso(t0), 'a', 5, 1]], truncated: false })!.series.map((s) => s.label)).toEqual(['count(*)'])
    expect(toTimeSeries({ columns: columns.slice(0, 3), rows: [[iso(t0), 'a', 5]], truncated: false })).toBeNull()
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

describe('hasOrderBy', () => {
  it.each([
    ['select count(*) group by a order by count(*)', true],
    ['select count(*) group by a ORDER  BY a desc', true],
    ["select count(*) where m = 'order by'", false],
    ['select count(*) group by `order by`', false],
    ['select count(*) where order = 1 and by = 2', false],
    ["select count(*) where Path = 'C:\\' group by @S order by sum(if @Level = 'Error' then 1 else 0)", true],
    ["select count(*) where m = 'it''s order by' group by a", false],
    ['| stats count(*) by a | sort count(*) desc', true],
    ['| stats count(*) by a | SORT a', true],
    ["| stats count(*) by a | where a = '| sort x'", false],
    ['| stats count(*) by sort | where sort = 1', false],
    ['@Level = 1 | stats count(*) group by order by', false],
    ['| stats count(*) as n by a | sort n desc | limit 3 | stats sum(n)', false],
    ['| stats count(*) as n by a | sort n | stats sum(n) as s by n | sort s desc', true],
    ['| stats count(*) as n by a | stats sum(n) as s by n | STATS count(*) | sort count(*)', true],
    ['| eval b = a | sort b', true],
    // A joined query's stages are its own.
    ['| join (| stats count(*) as n by a | sort n) on a', false],
    ['| stats count(*) as n by a | join (| stats count(*) as all by a | sort all) on a | sort n', true],
  ])('%s', (query, expected) => expect(hasOrderBy(query)).toBe(expected))
})

describe('dropsGroups', () => {
  it.each([
    ['select count(*) group by time(1h) limit 5', true],
    ['select count(*) group by time(5m) having count(*) > 10', true],
    ['select count(*) group by a HAVING not sum(b) > 1', true],
    ['select count(*) group by a having (count(*) > 1)', true],
    ['select count(*) group by a having -sum(b) < 0', true],
    ['select count(*) group by a having percentile (b, 95) > 1', true],
    ['select count(*) group by time(5m), @Service having 10 < count(*)', true],
    ['select count(*) group by a having 2 * count(*) > 10', true],
    ['select count(*) group by time(5m) having(count(*) > 1)', true],
    ['select count(*) group by time(5m) having-sum(b) < 0', true],
    ['select count(*) where having  = 1 group by time(5m)', false],
    ['select count(*) where having[0] = 1 group by time(5m)', false],
    ['select count(*) where having\n= 1 group by time(5m)', false],
    ['select count(*) group by a having null = count(*)', true],
    ['select count(*) group by a having if count(*) > 10 then 1 else 0 = 1', true],
    ['select count(*) group by having having count(*) > 1', true],
    ["select count(*) where having in [1] or having not in [2] or having like 'x' group by having", false],
    ['select count(*) group by having, b order by having desc', false],
    ['select count(*) where limit > 5 and having = 1 group by a', false],
    ["select count(*) where m = 'limit 5' group by `having count(`", false],
    ['select count(*) group by a', false],
    ["select count(*) where Path = 'C:\\' group by time(5m) having sum(if @Level = 'Error' then 1 else 0) > 0", true],
    ["select count(*) where m = 'it''s limit 5' group by time(5m)", false],
    ['| stats count(*) by time(5m) | limit 10', true],
    ['| stats count(*) by time(5m) | where count(*) > 1', true],
    ['@Level = 1 | where a = 1 | stats count(*) by time(5m)', false],
    ["| stats count(*) by time(5m), a | eval b = 'having x limit 5'", false],
    ['| stats count(*) as n by a, time(1h) | stats max(n) by time(1d)', false],
    ['| stats count(*) as n by a, time(1h) | where n > 1 | stats max(n) by time(1d)', true],
    ['| stats count(*) as n by a, time(1h) | sort n | limit 3 | stats max(n) by time(1d)', true],
    ['| join (| stats count(*) as n by a | limit 3) on a | stats count(*) by time(5m)', false],
    ['| join (| stats count(*) as n by a | where n > 1) on a | stats count(*) by time(5m)', false],
    ['| stats count(*) by time(5m), a | join (| stats count(*) as n by a) on a', false],
    ['| stats count(*) by time(5m), a | join inner (| stats count(*) as n by a) on a', true],
    ['| join inner (| stats count(*) as n by a) on a | stats count(*) by time(5m)', false],
  ])('%s', (query, expected) => expect(dropsGroups(query)).toBe(expected))
})

describe('toTimeSeries edge cases', () => {
  const columns = [
    { name: 'time(1m)', type: 'time', kind: 'group' },
    { name: 'Status', type: 'json', kind: 'group' },
    { name: 'count(*)', type: 'number', kind: 'aggregate' },
  ] as const

  it('keeps groups apart that print alike', () => {
    const series = toTimeSeries({ columns: [...columns], rows: [[iso(t0), 200, 1], [iso(t0), '200', 2]], truncated: false })!

    expect(series.series).toEqual([
      // Each with its own typed key, to open its events by.
      { label: '200', aggregate: 2, values: [1], group: [undefined, 200, undefined] },
      { label: '200', aggregate: 2, values: [2], group: [undefined, '200', undefined] },
    ])
  })

  it('is null for a truncated result, whose missing rows would read as empty buckets', () => {
    expect(toTimeSeries({ columns: [...columns], rows: [[iso(t0), 200, 1]], truncated: true })).toBeNull()
  })

  it('is null when rows share a bucket and keys, as a piped query that leaves a key out gives them', () => {
    // | stats count(*) by time(1m), @Service | fields time(1m), count(*): two services in one minute.
    const result: AggregateQueryResult = {
      columns: [columns[0], columns[2]],
      rows: [[iso(t0), 4], [iso(t0), 2], [iso(t0 + minute), 1]],
      truncated: false,
    }
    expect(toTimeSeries(result)).toBeNull()
  })

  it('is null when the result has two time columns, which no chart places rows by', () => {
    // | stats count(*) as n by time(1m) as t | fields t, t as tt, n: tt isn't a group of lines.
    const result: AggregateQueryResult = {
      columns: [columns[0], { ...columns[0], name: 'tt' }, columns[2]],
      rows: [[iso(t0), iso(t0), 4], [iso(t0 + minute), iso(t0 + minute), 1]],
      truncated: false,
    }
    expect(toTimeSeries(result)).toBeNull()
  })

  it('keeps empty neighbour buckets when the range has too many buckets to fill', () => {
    const late = t0 + 20_000 * minute
    const series = toTimeSeries({
      columns: [...columns],
      rows: [[iso(t0), 200, 1], [iso(late), 200, 2]],
      truncated: false,
      from: iso(t0 - 5 * minute),
      to: iso(late + 5 * minute),
    })!

    expect(series.times).toEqual([t0 - minute, t0, t0 + minute, late - minute, late, late + minute])
    expect(series.series[0].values).toEqual([0, 1, 0, 0, 2, 0])
  })
})

describe('isolatedPoints', () => {
  it('finds values with gaps on both sides', () => {
    expect(isolatedPoints([null, 3, null, 1, 2, null, 5])).toEqual([1, 6])
    expect(isolatedPoints([1, 2, null])).toBeNull()
  })
})
