import { describe, expect, it } from 'vitest'
// Shared with the integration tests, which check that this TQL parses on the server and matches the event.
import type cases from './property-filter.cases.json'
import fixtureText from './property-filter.cases.json?raw'
import { parseJson } from '@/lib/json'
import { appendFilter, hasClause, propertyFilter, type FilterTarget } from '@/lib/property-filter'

// As event details read it: integers beyond 2^53 keep their digits.
const fixture = parseJson<typeof cases>(fixtureText)

describe('propertyFilter', () => {
  it.each(fixture.cases.map((c) => [JSON.stringify(c.target), c] as const))('%s', (_, c) => {
    const target = c.target as FilterTarget
    expect(propertyFilter(target, c.value, 'include')).toBe(c.include)
    expect(propertyFilter(target, c.value, 'exclude')).toBe(c.exclude)
  })

  it('writes a large integer the browser rounded in e-notation, which compares as a double', () => {
    // Where JSON.rawJSON is missing, event details hold 12345678901234567890 as the nearest double.
    const rounded = JSON.parse('12345678901234567890') as number
    expect(propertyFilter({ path: ['Id64'] }, rounded, 'include')).toBe('Id64 = 1.2345678901234567e+19')
    expect(propertyFilter({ path: ['n'] }, -(2 ** 53), 'include')).toBe('n = -9.007199254740992e+15')
    expect(propertyFilter({ path: ['n'] }, 2 ** 53 - 1, 'include')).toBe('n = 9007199254740991')
    expect(propertyFilter({ path: ['n'] }, 1e21, 'include')).toBe('n = 1e+21')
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

describe('propertyFilter on computed fields', () => {
  it('writes $name, and nothing for a name TQL can’t write', () => {
    expect(propertyFilter({ computed: 'user' }, 'alice', 'include')).toBe("$user = 'alice'")
    expect(propertyFilter({ computed: 'kb' }, 2.5, 'exclude')).toBe('$kb != 2.5')
    expect(propertyFilter({ computed: 'user' }, null, 'include')).toBe('$user = null')
    expect(propertyFilter({ computed: 'a-b' }, 1, 'include')).toBeNull()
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

describe('hasClause', () => {
  it('is true for the clause alone or anded on at the end', () => {
    expect(hasClause(' K = 1 ', 'K = 1')).toBe(true)
    expect(hasClause('A = 1 and K = 1', 'K = 1')).toBe(true)
    expect(hasClause('(A = 1 or B = 2) and K = 1', 'K = 1')).toBe(true)
  })

  it('is false when a top-level or comes first, or the clause is elsewhere', () => {
    expect(hasClause('A = 1 or B = 2 and K = 1', 'K = 1')).toBe(false)
    expect(hasClause('K = 1 and A = 1', 'K = 1')).toBe(false)
    expect(hasClause('', 'K = 1')).toBe(false)
  })
})
