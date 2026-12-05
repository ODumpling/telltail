import { describe, expect, it } from 'vitest'
// Shared with the integration tests, which check that this TQL parses on the server and matches the event.
import type cases from './property-filter.cases.json'
import fixtureText from './property-filter.cases.json?raw'
import { parseJson } from '@/lib/json'
import { appendFilter, propertyFilter, type FilterTarget } from '@/lib/property-filter'

// As event details read it: integers beyond 2^53 keep their digits.
const fixture = parseJson<typeof cases>(fixtureText)

describe('propertyFilter', () => {
  it.each(fixture.cases.map((c) => [JSON.stringify(c.target), c] as const))('%s', (_, c) => {
    const target = c.target as FilterTarget
    expect(propertyFilter(target, c.value, 'include')).toBe(c.include)
    expect(propertyFilter(target, c.value, 'exclude')).toBe(c.exclude)
  })

  it('compares @EventType as a number', () => {
    expect(propertyFilter({ builtIn: 'EventType' }, 3735928559, 'include')).toBe('@EventType = 3735928559')
  })

  it('quotes keyword paths case-insensitively, but only in the first segment', () => {
    expect(propertyFilter({ path: ['True'] }, 1, 'include')).toBe('`True` = 1')
    expect(propertyFilter({ path: ['Null'] }, 1, 'include')).toBe('`Null` = 1')
    expect(propertyFilter({ path: ['Request', 'and'] }, 1, 'include')).toBe('Request.and = 1')
  })

  it.each([[{ path: [] }], [{ path: ['a', ''] }], [{ path: ['a\nb'] }], [{ path: ['a\0'] }], [{ resource: '' }], [{ resource: 'a\rb' }]])(
    'skips names TQL or the editor cannot hold (%j)',
    (target) => {
      expect(propertyFilter(target as FilterTarget, 1, 'include')).toBeNull()
    },
  )

  it.each(['a\0b', 'a\nb', 'a\r\nb'])('skips text the filter box cannot hold (%j)', (text) => {
    expect(propertyFilter({ path: ['Raw'] }, text, 'include')).toBeNull()
  })
})

describe('appendFilter', () => {
  it.each(fixture.combined.map((c) => [c.filter, c.clause, c.expected] as const))(
    '%j and %j',
    (filter, clause, expected) => {
      expect(appendFilter(filter, clause)).toBe(expected)
    },
  )

  it('ignores or inside double-quoted strings and parentheses', () => {
    expect(appendFilter(`"x or y"`, 'A = 1')).toBe(`"x or y" and A = 1`)
    expect(appendFilter('(A = 1 or B = 2) and C = 3', 'D = 4')).toBe('(A = 1 or B = 2) and C = 3 and D = 4')
    expect(appendFilter('@or = 1', 'D = 4')).toBe('@or = 1 and D = 4')
  })
})
