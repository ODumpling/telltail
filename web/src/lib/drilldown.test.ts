import { describe, expect, it } from 'vitest'
// Shared with the integration tests, which run each query and check that each filter counts exactly its row's events.
import type cases from './drilldown.cases.json'
import fixtureText from './drilldown.cases.json?raw'
import type { AggregateQueryResult, ResultColumn } from '@/lib/api'
import { barFilter, callsNow, drillDown, drillNote, drillTitle, isApproximate, maxQueryLength, ranAt } from '@/lib/drilldown'
import { parseJson } from '@/lib/json'
import type { TimeSeries } from '@/lib/time-series'
import { pickPoint, type Drill } from '@/components/drilldown'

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
        approximate: 'approximate' in row ? row.approximate : [],
        // Its count(P) columns: the drilldown lists the group's events, those without P too (decision 51).
        ...('uncounted' in c && { uncounted: c.uncounted }),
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
      approximate: [],
    })
    expect(drillDown(byService, [undefined, 'api'])).toEqual({ kind: 'events', query: "@Level = 'Error' and @Service = 'api'", dropped: [], approximate: [] })
    expect(drillDown({ ...byService, drilldown: { ...byService.drilldown!, where: null } }, [])).toEqual({
      kind: 'events',
      query: undefined,
      dropped: [],
      approximate: [],
    })
  })

  it('ends a range without one where the server ended it, and leaves one it left open (openEnd) open', () => {
    const now = '2026-12-03T10:00:30.000Z'
    const from = '2026-12-03T09:00:00.000Z'
    const ended = { ...byService, drilldown: { ...byService.drilldown!, now, from, to: now }, from }
    expect(ranAt(ended)).toEqual({ from, to: now })
    // A bucket past the instant ends there.
    expect(drillDown(ended, [Date.parse('2026-12-03T10:00:00Z'), 'api'])).toMatchObject({ from: '2026-12-03T10:00:00.000Z', to: now })
    // Left open: no end, and the bucket isn't cut at now (it counted events stamped later too).
    const open = { ...ended, drilldown: { ...ended.drilldown, to: undefined } }
    expect(ranAt(open)).toEqual({ from, to: undefined })
    expect(drillDown(open, [Date.parse('2026-12-03T10:00:00Z'), 'api'])).toMatchObject({ from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:01:00.000Z' })
    // Without a drilldown's range, the request's.
    expect(ranAt({ ...byService, drilldown: undefined, from, to: now })).toEqual({ from, to: now })
  })

  it('keeps a bound finer than a millisecond where it cuts a bucket', () => {
    const from = '2026-12-03T10:00:00.0005Z'
    const to = '2026-12-03T10:00:30.0005Z'
    const fine = { ...byService, drilldown: { ...byService.drilldown!, from, to } }
    expect(drillDown(fine, [Date.parse('2026-12-03T10:00:00Z'), 'api'])).toMatchObject({ from, to })
    // Inside the range, the bucket's own bounds.
    const wide = { ...fine, drilldown: { ...fine.drilldown, from: '2026-12-03T09:59:59.9995Z', to: '2026-12-03T10:01:00.0005Z' } }
    expect(drillDown(wide, [Date.parse('2026-12-03T10:00:00Z'), 'api'])).toMatchObject({ from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:01:00.000Z' })
  })

  // Gemini r5: compared to the millisecond, a start 0.5 ms past the bucket's end let it end before it started.
  it('compares a bucket’s bounds within one millisecond exactly', () => {
    const within = (from: string, to: string) => ({ ...byService, drilldown: { ...byService.drilldown!, from, to } })
    const bucket = [Date.parse('2026-12-03T10:00:00Z'), 'api']
    // Populated: both bounds inside the bucket, a fraction of a millisecond apart.
    expect(drillDown(within('2026-12-03T10:00:30.0001Z', '2026-12-03T10:00:30.0009Z'), bucket)).toMatchObject({
      from: '2026-12-03T10:00:30.0001Z',
      to: '2026-12-03T10:00:30.0009Z',
    })
    // Equal: empty, at that instant.
    expect(drillDown(within('2026-12-03T10:00:30.0005Z', '2026-12-03T10:00:30.0005Z'), bucket)).toMatchObject({
      from: '2026-12-03T10:00:30.0005Z',
      to: '2026-12-03T10:00:30.0005Z',
    })
    // A start 0.5 ms past the bucket's end: empty at the start, never reversed.
    const next = [Date.parse('2026-12-03T10:00:00Z'), 'api']
    expect(drillDown(within('2026-12-03T10:01:00.0005Z', '2026-12-03T10:02:00Z'), next)).toMatchObject({
      from: '2026-12-03T10:01:00.0005Z',
      to: '2026-12-03T10:01:00.0005Z',
    })
  })

  // GPT Sol r5: count(Elapsed) said 1 where its drilldown listed the group's 3 events. It lists the group (its
  // members), and the tooltip says so for a count of a property's values (not count(*) or count(distinct ...)).
  it('says a count of a property’s values doesn’t count the events without one that it lists', () => {
    const counts: AggregateQueryResult = {
      columns: [
        { name: '@Service', type: 'string', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
        { name: 'count(Elapsed)', type: 'number', kind: 'aggregate' },
        { name: 'count(distinct Route)', type: 'number', kind: 'aggregate' },
        { name: 'avg(Elapsed)', type: 'number', kind: 'aggregate' },
      ],
      rows: [],
      truncated: false,
      drilldown: { where: null, keys: ['@Service', null, null, null, null], bucket: null },
    }
    const drill = drillDown(counts, ['web'])!
    expect(drill).toEqual({ kind: 'events', query: "@Service = 'web'", dropped: [], approximate: [], uncounted: ['count(Elapsed)'] })
    expect(drillTitle(drill, 'web')).toBe('web: View events (lists the group’s events without a value too, which count(Elapsed) doesn’t count)')
    // Only counts of events: count(*) alone, other aggregates and metric series have no note.
    expect(drillNote(drillDown({ ...counts, columns: counts.columns.filter((c) => c.name !== 'count(Elapsed)') }, ['web'])!)).toBeUndefined()
  })

  // Opus r6: a count(*) line's points said "which count(Elapsed) doesn't count". A mark that draws one column (a line,
  // a single value) names only that column's count(P); a row (a table's) every one, with the verb agreeing.
  it('names only the count(P) of the column a mark draws; a whole row names each', () => {
    const counts: AggregateQueryResult = {
      columns: [
        { name: '@Service', type: 'string', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
        { name: 'count(Elapsed)', type: 'number', kind: 'aggregate' },
        { name: 'count(Bytes)', type: 'number', kind: 'aggregate' },
      ],
      rows: [],
      truncated: false,
      drilldown: { where: null, keys: ['@Service', null, null, null], bucket: null },
    }
    expect(drillNote(drillDown(counts, ['web'], 1)!)).toBeUndefined()
    expect(drillDown(counts, ['web'], 2)!.uncounted).toEqual(['count(Elapsed)'])
    expect(drillNote(drillDown(counts, ['web'])!)).toBe('lists the group’s events without a value too, which count(Elapsed), count(Bytes) don’t count')
  })

  it('says a key left out for reading now() again is why, not that no filter stands for it', () => {
    const recent = { ...byService, drilldown: { ...byService.drilldown!, keys: [null, null, null], readsNow: [false, true, false] } }
    const drill = drillDown(recent, [undefined, 'new'])!
    expect(drill).toEqual({ kind: 'events', query: "@Level = 'Error'", dropped: [], approximate: [], readsNow: ['@Service'] })
    expect(drillTitle(drill)).toBe('View events (not narrowed by @Service: it uses now(), which would be read again, not as the query ran)')
  })

  it('opens over the range the server ran, and never ends a bucket before it starts', () => {
    const now = '2026-12-03T10:00:30.000Z'
    const ran = { ...byService, drilldown: { ...byService.drilldown!, now, to: now } }
    // The server's bounds win (all time ran up to now).
    expect(ranAt(ran)).toEqual({ from: undefined, to: now })
    expect(ranAt({ ...ran, drilldown: { ...ran.drilldown, from: '2026-12-03T09:00:00.000Z' } })).toEqual({ from: '2026-12-03T09:00:00.000Z', to: now })
    // A bucket wholly past the end (which the server doesn't return) opens empty, not backwards.
    expect(drillDown(ran, [Date.parse('2026-12-03T11:00:00Z'), 'api'])).toMatchObject({ from: '2026-12-03T11:00:00.000Z', to: '2026-12-03T11:00:00.000Z' })
  })

  it('drops a key no comparison stands for, or a value no literal holds, and says so', () => {
    const drill = drillDown({ ...byService, drilldown: { ...byService.drilldown!, keys: [null, null, null] } }, [undefined, 'api'])!
    expect(drill).toEqual({ kind: 'events', query: "@Level = 'Error'", dropped: ['@Service'], approximate: [] })
    expect(drillTitle(drill, 'api')).toBe('api: View events (not narrowed by @Service: it can’t be written as a filter)')
    expect(drillDown(byService, [undefined, 'line\nbreak'])!.dropped).toEqual(['@Service'])
    expect(drillTitle(drillDown(byService, [undefined, 'api'])!)).toBe('View events')
  })

  it('marks an integer too large to tell from its neighbours, as kept or rounded where the browser can’t keep digits', () => {
    const byBig: AggregateQueryResult = {
      columns: [
        { name: 'Big', type: 'json', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
      ],
      rows: [],
      truncated: false,
      drilldown: { where: null, keys: ['Big', null], bucket: null },
    }
    // Without JSON.rawJSON, 9007199254740992 and 9007199254740993 parse to one number: one filter, compared as a double,
    // that both groups' events match, and the tooltip says so.
    const rounded = drillDown(byBig, [JSON.parse('9007199254740993')])!
    expect(rounded).toEqual({ kind: 'events', query: 'Big = 9.007199254740992e+15', dropped: [], approximate: ['Big'] })
    expect(drillDown(byBig, [JSON.parse('9007199254740992')])!.query).toBe(rounded.query)
    expect(drillTitle(rounded, '9007199254740992')).toBe(
      '9007199254740992: View events (Big may include adjacent values: integers this large can’t be told apart)',
    )
    // Kept as digits, they are exact inside the stores' integer range; at its ends (where a double is 2^64 or -2^63),
    // they equal stored numbers outside it that round alike.
    const raw = (digits: string) => parseJson<unknown[]>(`[${digits}]`)[0]
    expect(isApproximate(raw('9007199254740993'))).toBe(false)
    expect(isApproximate(raw('-9223372036854775295'))).toBe(false)
    expect(isApproximate(raw('-9223372036854775807'))).toBe(true)
    expect(isApproximate(raw('18446744073709550591'))).toBe(false)
    expect(isApproximate(raw('18446744073709550592'))).toBe(true)
    expect(isApproximate(raw('18446744073709551615'))).toBe(true)
    expect(isApproximate(raw('-9223372036854775808'))).toBe(true)
    expect(isApproximate(raw('99999999999999999999999'))).toBe(true)
    expect(isApproximate(2 ** 53 - 1)).toBe(false)
    expect(isApproximate(1.5)).toBe(false)
    // A number expression's groups are doubles, compared as doubles: exact.
    const byExpression = { ...byBig, columns: [{ name: 'Big * 1', type: 'number', kind: 'group' }, byBig.columns[1]] } satisfies AggregateQueryResult
    expect(drillDown(byExpression, [2 ** 60])!.approximate).toEqual([])
    expect(drillTitle({ kind: 'events', query: 'x', dropped: ['Tags'], approximate: ['Big'] })).toBe(
      'View events (not narrowed by Tags: it can’t be written as a filter; Big may include adjacent values: integers this large can’t be told apart)',
    )
  })

  it('notes how it is wider than the group, for a mark’s tooltip', () => {
    const json = { ...byService, columns: [byService.columns[0], { ...byService.columns[1], type: 'json' as const }, byService.columns[2]] }
    expect(drillNote(drillDown(json, [undefined, 'api'])!)).toBeUndefined()
    expect(drillNote(drillDown(json, [undefined, 2 ** 60])!)).toBe('@Service may include adjacent values: integers this large can’t be told apart')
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
      approximate: [],
    })
    expect(drillTitle(drillDown(metric, [])!)).toBe('View in Metrics')
    expect(drillDown({ ...metric, drilldown: { ...metric.drilldown!, where: null, groupBy: undefined } }, [])!.query).toBe('metric rate(requests)')
  })
})

describe('pickPoint', () => {
  const result: AggregateQueryResult = {
    columns: [
      { name: 'time(1m)', type: 'time', kind: 'group' },
      { name: '@Service', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [],
    truncated: false,
    drilldown: { where: null, keys: [null, '@Service', null], bucket: 60_000 },
  }
  const long = 'x'.repeat(maxQueryLength)
  const series: TimeSeries = {
    times: [Date.parse('2026-12-03T10:00:00Z')],
    series: [
      { label: 'api', values: [1], group: [undefined, 'api'] },
      { label: 'long', values: [2], group: [undefined, long] },
    ],
    hidden: 0,
  }
  const drill: Drill = (values, what) => {
    const d = drillDown(result, values)
    return d && ({ to: '/events', search: { filter: d.query, from: d.from, to: d.to }, title: drillTitle(d, what) } as const)
  }

  it('opens the whole bucket for a line without a row there (a count filled in as 0)', () => {
    const filled: TimeSeries = { ...series, series: [{ ...series.series[0], values: [0], filled: [true] }] }
    expect(pickPoint(result, filled, drill)(0, 0)?.search).toMatchObject({ filter: undefined })
    expect(pickPoint(result, { ...filled, series: [{ ...filled.series[0], filled: [false] }] }, drill)(0, 0)?.search).toMatchObject({ filter: "@Service = 'api'" })
  })

  it('opens the line picked, or the whole bucket when none was or its filter would be too long', () => {
    const pick = pickPoint(result, series, drill)
    expect(pick(0, 0)?.search).toEqual({ filter: "@Service = 'api'", from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:01:00.000Z' })
    expect(pick(0, null)?.search).toEqual({ filter: undefined, from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:01:00.000Z' })
    expect(pick(0, 1)?.search).toEqual({ filter: undefined, from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T10:01:00.000Z' })
  })

  it('notes only the picked line’s count(P), also when it opens the whole bucket', () => {
    const two: AggregateQueryResult = {
      columns: [
        { name: 'time(1m)', type: 'time', kind: 'group' },
        { name: 'count(*)', type: 'number', kind: 'aggregate' },
        { name: 'count(Elapsed)', type: 'number', kind: 'aggregate' },
      ],
      rows: [],
      truncated: false,
      drilldown: { where: null, keys: [null, null, null], bucket: 60_000 },
    }
    // No group keys: each line is an aggregate's, and a point opens its bucket.
    const lines: TimeSeries = {
      times: [Date.parse('2026-12-03T10:00:00Z')],
      series: [
        { label: 'count(*)', values: [3], aggregate: 1 },
        { label: 'count(Elapsed)', values: [1], aggregate: 2 },
      ],
      hidden: 0,
    }
    const noted: Drill = (values, what, shown) => {
      const d = drillDown(two, values, shown)
      return d && { to: '/events', search: {}, title: drillTitle(d, what) }
    }
    const pick = pickPoint(two, lines, noted)
    expect(pick(0, 0)?.title).toBe('View events')
    expect(pick(0, 1)?.title).toBe('View events (lists the group’s events without a value too, which count(Elapsed) doesn’t count)')
    // No line picked: the bucket's events, which every count(P) of it skips some of.
    expect(pick(0, null)?.title).toMatch(/which count\(Elapsed\) doesn’t count/)
  })
})

describe('barFilter', () => {
  it('keeps the list’s filter unless it or a signal reads now(): then the filter as the bars ran', () => {
    const ran = "@Timestamp > '2026-12-03T10:29:00.0000000Z'"
    expect(barFilter(' a or b ', { where: '(a or b)' }, false)).toEqual({ filter: 'a or b', signalsInWhere: false })
    expect(barFilter('@Timestamp > now() - 1m', { where: ran }, false)).toEqual({ filter: ran, signalsInWhere: false })
    expect(barFilter('a', { where: `x and a`, signalsInWhere: true }, true)).toEqual({ filter: 'x and a', signalsInWhere: true })
    expect(barFilter('', { where: null }, false)).toEqual({ filter: '', signalsInWhere: false })
  })

  it('without a spec, keeps the list’s filter only when it reads the same events whenever it is read', () => {
    expect(barFilter(' a or b ', undefined, false)).toEqual({ filter: 'a or b', signalsInWhere: false })
    // A `$` in a string isn't a computed field.
    expect(barFilter("Message = '$5'", null, false)).toEqual({ filter: "Message = '$5'", signalsInWhere: false })
    expect(barFilter('', undefined, false)).toEqual({ filter: '', signalsInWhere: false })
    expect(barFilter('a', undefined, true)).toBeNull()
    expect(barFilter('$recent', undefined, false)).toBeNull()
    expect(barFilter('@Timestamp > now() - 1m', undefined, false)).toBeNull()
  })

  it('tells a call of now() from the word in text, a name or another function', () => {
    expect(callsNow('@Timestamp > NOW ( ) - 1h')).toBe(true)
    expect(callsNow("Message = 'now()'")).toBe(false)
    expect(callsNow('`now(`(1) = 2 or snow(x) or a.now(1) or now = 1')).toBe(false)
  })

  it('skips the whitespace the server’s lexer does between now and (, and only that', () => {
    // .NET's char.IsWhiteSpace: U+0085 (which JS \s leaves out), no-break and other Unicode spaces, line separators.
    for (const space of ['\u0085', ' ', ' ', ' ', ' ', ' ', '　', '\t\n\v\f\r'])
      expect(callsNow(`@Timestamp > now${space}() - 1h`)).toBe(true)
    // U+FEFF (in JS \s) and U+200B aren't whitespace there: the lexer refuses them, so no call.
    expect(callsNow('@Timestamp > now﻿() - 1h')).toBe(false)
    expect(callsNow('@Timestamp > now​() - 1h')).toBe(false)
  })
})
