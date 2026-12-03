import { describe, expect, it } from 'vitest'
import { aggregateCsv, aggregateJson, csvCell, exportFileName } from '@/lib/export'
import type { AggregateQueryResult } from '@/lib/api'

describe('Export files', () => {
  it('writes RFC 4180 cells and defuses formulas like the server', () => {
    expect(csvCell('plain')).toBe('plain')
    expect(csvCell('a,b')).toBe('"a,b"')
    expect(csvCell('say "hi"\nbye')).toBe('"say ""hi""\nbye"')
    for (const formula of ['=1+1', '+1', '-1', '@SUM(A1)', '\tx', '\rx', '\nx', '＝1+1', '＋1', '－1', '＠SUM(A1)']) expect(csvCell(formula)).toBe(`"'${formula}"`)
    expect(csvCell('a;=cmd;b;-1')).toBe("a;'=cmd;b;'-1")
    expect(csvCell('=x;+y')).toBe(`"'=x;'+y"`)
    expect(csvCell('x\n=1')).toBe(`"x\n'=1"`)
    expect(csvCell('x\r\n@a')).toBe(`"x\r\n'@a"`)
    expect(csvCell('a,b;"=1')).toBe(`"a,b;""'=1"`)
    expect(csvCell(-1.5)).toBe('-1.5')
    expect(csvCell(null)).toBe('')
    expect(csvCell(undefined)).toBe('')
    expect(csvCell({ a: [1, 'x,y'] })).toBe('"{""a"":[1,""x,y""]}"')
  })

  const result: AggregateQueryResult = {
    columns: [
      { name: 'time(1h)', type: 'time', kind: 'group' },
      { name: '@Service', type: 'string', kind: 'group' },
      { name: 'count(*)', type: 'number', kind: 'aggregate' },
    ],
    rows: [
      ['2026-12-03T10:00:00+00:00', 'api', 2],
      ['2026-12-03T11:00:00+00:00', null, 1],
    ],
    truncated: true,
    from: '2026-12-03T10:00:00.000Z',
    to: '2026-12-03T12:00:00.000Z',
  }

  it('writes an aggregate result as CSV and JSON', () => {
    expect(aggregateCsv(result)).toBe('time(1h),"\'@Service",count(*)\r\n2026-12-03T10:00:00+00:00,api,2\r\n2026-12-03T11:00:00+00:00,,1\r\n')
    expect(JSON.parse(aggregateJson(result))).toEqual({
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T12:00:00.000Z',
      columns: result.columns,
      rows: result.rows,
      truncated: true,
    })
  })

  it('names files after what they hold and when, in UTC', () => {
    const now = new Date('2026-12-03T09:05:07Z')
    expect(exportFileName('Errors over time (API)', 'csv', now)).toBe('errors-over-time-api-20261203T090507Z.csv')
    expect(exportFileName('!!!', 'json', now)).toBe('telltail-20261203T090507Z.json')
  })
})
