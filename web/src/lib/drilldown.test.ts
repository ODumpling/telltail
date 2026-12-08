import { describe, expect, it } from 'vitest'
// Shared with the integration tests, which run each query and check that each filter counts exactly its row's events.
import type cases from './drilldown.cases.json'
import fixtureText from './drilldown.cases.json?raw'
import type { AggregateQueryResult, ResultColumn } from '@/lib/api'
import { drillDown, drillTitle, maxQueryLength } from '@/lib/drilldown'
import { parseJson } from '@/lib/json'

// As results are read: integers beyond 2^53 keep their digits.
const fixture = parseJson<typeof cases>(fixtureText)

describe('drillDown', () => {
  it.each(fixture.cases.flatMap((c) => c.rows.map((row) => [c.query, JSON.stringify(row.values), c, row] as const)))(
    '%s: %s',
    (_query, _values, c, row) => {
      const result = { columns: c.columns as ResultColumn[], drilldown: c.drilldown, from: fixture.from, to: fixture.to }
      const drill = drillDown(result, row.values)
      expect(drill).toEqual({
        kind: 'events',
        query: row.filter,
        ...('from' in row && { from: row.from, to: row.to }),
        dropped: 'dropped' in row ? row.dropped : [],
      })
    },
  )

  const byService: AggregateQueryResult = {
    columns: [
      { name: 'time(1m)', type: 'time', kind: 'group' },
      { name: '@Service', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [],
    truncated: false,
    drilldown: { where: "@Level = 'Error'", keys: [null, '@Service', null], bucket: 60_000 },
  }

  it('leaves out columns given no value: a bucket without its series, or no bucket', () => {
    expect(drillDown(byService, [Date.parse('2026-12-03T10:00:00Z'), undefined])).toEqual({
      kind: 'events',
      query: "@Level = 'Error'",
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:01:00.000Z',
      dropped: [],
    })
    expect(drillDown(byService, [undefined, 'api'])).toEqual({ kind: 'events', query: "@Level = 'Error' and @Service = 'api'", dropped: [] })
    expect(drillDown({ ...byService, drilldown: { ...byService.drilldown!, where: null } }, [])).toEqual({ kind: 'events', query: undefined, dropped: [] })
  })

  it('drops a key no comparison stands for, or a value no literal holds, and says so', () => {
    const drill = drillDown({ ...byService, drilldown: { ...byService.drilldown!, keys: [null, null, null] } }, [undefined, 'api'])!
    expect(drill).toEqual({ kind: 'events', query: "@Level = 'Error'", dropped: ['@Service'] })
    expect(drillTitle(drill, 'api')).toBe('api: View events (not narrowed by @Service: it can’t be written as a filter)')
    expect(drillDown(byService, [undefined, 'line\nbreak'])!.dropped).toEqual(['@Service'])
    expect(drillTitle(drillDown(byService, [undefined, 'api'])!)).toBe('View events')
  })

  it('has none without the server’s drilldown, or past the longest query', () => {
    expect(drillDown({ ...byService, drilldown: undefined }, [undefined, 'api'])).toBeNull()
    expect(drillDown(byService, [undefined, 'x'.repeat(maxQueryLength)])).toBeNull()
  })

  it('opens a metric series in the metrics explorer, over the panel’s range', () => {
    const metric: AggregateQueryResult = {
      ...byService,
      drilldown: { where: "@Service = 'api'", keys: [null, 'host', null], bucket: 60_000, metric: 'metric rate(requests)', groupBy: 'time(1m), host' },
    }
    expect(drillDown(metric, ['2026-12-03T10:00:00Z', "it's"])).toEqual({
      kind: 'metrics',
      query: "metric rate(requests) where @Service = 'api' and host = 'it''s' group by time(1m), host",
      dropped: [],
    })
    expect(drillTitle(drillDown(metric, [])!)).toBe('View in Metrics')
    expect(drillDown({ ...metric, drilldown: { ...metric.drilldown!, where: null, groupBy: undefined } }, [])!.query).toBe('metric rate(requests)')
  })
})
