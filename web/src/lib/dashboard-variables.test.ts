import { describe, expect, it } from 'vitest'
import type { DashboardVariable } from '@/lib/api'
import {
  fromDraftVariable,
  parseFiltersParam,
  parseVarsParam,
  resolveVariable,
  toDraftVariable,
  validateVariables,
  valuesFor,
  variableReferences,
  withVariable,
} from '@/lib/dashboard-variables'

const variable = (overrides: Partial<DashboardVariable> = {}): DashboardVariable => ({
  name: 'env',
  label: null,
  kind: 'list',
  options: ['prod', 'staging', 'dev'],
  query: null,
  multi: false,
  includeAll: false,
  default: [],
  ...overrides,
})

describe('parseVarsParam', () => {
  it('reads the JSON the URL keeps, dropping what can’t be a variable', () => {
    expect(parseVarsParam(JSON.stringify({ env: ['prod'], svc: [], bad$: ['x'], one: 'bare', num: [1, 'a'], obj: { a: 1 } }))).toEqual({
      env: ['prod'],
      svc: [],
      one: ['bare'],
      num: ['a'],
    })
    expect(parseVarsParam({ env: ['prod'] })).toEqual({ env: ['prod'] })
  })

  it.each([undefined, '', 'not json', '[1]', '"text"', JSON.stringify({ '1x': ['a'] })])('is undefined for %j', (raw) => {
    expect(parseVarsParam(raw)).toBeUndefined()
  })

  it('cuts very long values and lists', () => {
    const vars = parseVarsParam({ env: ['x'.repeat(1001), 'ok', 'a\0b', ...Array.from({ length: 200 }, (_, i) => String(i))] })
    expect(vars?.env[0]).toBe('ok')
    expect(vars?.env).toHaveLength(100)
  })
})

describe('parseFiltersParam', () => {
  it('keeps well-formed triples with a known operator', () => {
    const raw = JSON.stringify([
      ['@Service', '=', 'api'],
      ['Http.Route', 'like', '/users%'],
      ['x', 'drop table', 'y'],
      [' ', '=', 'y'],
      ['x', '=', 5],
      ['x', '='],
    ])
    expect(parseFiltersParam(raw)).toEqual([
      ['@Service', '=', 'api'],
      ['Http.Route', 'like', '/users%'],
    ])
    expect(parseFiltersParam('[]')).toBeUndefined()
    expect(parseFiltersParam('nope')).toBeUndefined()
  })
})

describe('resolveVariable', () => {
  it('takes a list’s value from the URL when it’s an option, else the default, else the first option', () => {
    expect(resolveVariable(variable(), { env: ['staging'] }, undefined)).toEqual(['staging'])
    expect(resolveVariable(variable(), { ENV: ['staging'] }, undefined)).toEqual(['staging'])
    expect(resolveVariable(variable(), { env: ['nope'] }, undefined)).toEqual(['prod'])
    expect(resolveVariable(variable({ default: ['dev'] }), {}, undefined)).toEqual(['dev'])
    expect(resolveVariable(variable({ default: ['dev'] }), { env: ['staging', 'prod'] }, undefined)).toEqual(['staging'])
    expect(resolveVariable(variable({ multi: true }), { env: ['staging', 'prod', 'staging'] }, undefined)).toEqual(['staging', 'prod'])
  })

  it('is All (null) for [] or no value when All is offered, and for an empty text box', () => {
    expect(resolveVariable(variable({ includeAll: true }), { env: [] }, undefined)).toBeNull()
    expect(resolveVariable(variable({ includeAll: true }), undefined, undefined)).toBeNull()
    expect(resolveVariable(variable({ includeAll: false }), { env: [] }, undefined)).toEqual(['prod'])
    expect(resolveVariable(variable({ kind: 'text', options: [] }), undefined, undefined)).toBeNull()
    expect(resolveVariable(variable({ kind: 'text', options: [], default: ['x'] }), undefined, undefined)).toEqual(['x'])
    expect(resolveVariable(variable({ kind: 'text', options: [], default: ['x'] }), { env: [''] }, undefined)).toBeNull()
    // [] is All for text too, not the default.
    expect(resolveVariable(variable({ kind: 'text', options: [], default: ['x'] }), { env: [] }, undefined)).toBeNull()
    expect(resolveVariable(variable({ kind: 'text', options: [] }), { env: ["' or 1=1 --"] }, undefined)).toEqual(["' or 1=1 --"])
  })

  it('waits for a query variable’s values only when it needs the first one', () => {
    const query = variable({ kind: 'query', options: [], query: 'select count(*) group by env' })
    expect(resolveVariable(query, undefined, undefined)).toBeUndefined()
    expect(resolveVariable(query, undefined, ['a', 'b'])).toEqual(['a'])
    expect(resolveVariable(query, undefined, [])).toBeNull()
    expect(resolveVariable(query, { env: ['gone'] }, undefined)).toEqual(['gone'])
    expect(resolveVariable({ ...query, includeAll: true }, undefined, undefined)).toBeNull()
  })
})

describe('valuesFor', () => {
  const variables = [variable(), variable({ name: 'Service', kind: 'text', options: [] })]

  it('gives the values of the variables a query names, matching names ignoring case', () => {
    expect(variableReferences('select count(*) where env = {{ENV}} and s in {{ service }} or x = {{env}}')).toEqual(['env', 'service'])
    expect(valuesFor('select count(*) where env = {{ENV}} and s in {{service}}', variables, [['prod'], null])).toEqual({
      values: { env: ['prod'], Service: null },
      waiting: false,
    })
    expect(valuesFor('select count(*)', variables, [undefined, undefined])).toEqual({ values: undefined, waiting: false })
    expect(valuesFor('select count(*) where env = {{env}}', variables, [undefined])).toEqual({ values: {}, waiting: true })
  })
})

describe('withVariable', () => {
  it('replaces the variable’s values whatever the case of its key, keeping the others', () => {
    expect(withVariable({ ENV: ['a'], svc: ['b'] }, 'env', [])).toEqual({ svc: ['b'], env: [] })
  })
})

describe('a variable called __proto__', () => {
  const proto = variable({ name: '__proto__', kind: 'text', options: [] })

  it('round-trips through the URL and into the request like any other', () => {
    const vars = withVariable({ env: ['prod'] }, '__proto__', ['api'])
    expect(Object.getPrototypeOf(vars)).toBe(Object.prototype)
    expect(Object.keys(vars)).toEqual(['env', '__proto__'])
    const url = JSON.stringify(vars)
    expect(url).toBe('{"env":["prod"],"__proto__":["api"]}')

    const parsed = parseVarsParam(url)!
    expect(Object.keys(parsed)).toEqual(['env', '__proto__'])
    expect(resolveVariable(proto, parsed, undefined)).toEqual(['api'])
    expect(resolveVariable(proto, withVariable(parsed, '__PROTO__', ['web']), undefined)).toEqual(['web'])

    const { values } = valuesFor('select count(*) where s = {{__proto__}}', [proto], [['api']])
    expect(JSON.stringify(values)).toBe('{"__proto__":["api"]}')
  })
})

describe('draft variables', () => {
  it('round-trips, sending only what the kind uses', () => {
    const list = variable({ label: 'Environment', multi: true, includeAll: true, default: ['prod', 'dev'] })
    expect(fromDraftVariable(toDraftVariable(list, 0))).toEqual(list)
    const draft = { ...toDraftVariable(list, 0), kind: 'text' as const, defaultText: ' x ' }
    expect(fromDraftVariable(draft)).toEqual({ ...list, kind: 'text', options: [], multi: false, includeAll: false, default: ['x'] })
    expect(fromDraftVariable({ ...toDraftVariable(list, 0), multi: false })).toMatchObject({ default: ['prod'] })
  })

  it('validates names, options and queries before saving', () => {
    const drafts = [
      toDraftVariable(variable({ name: 'env' }), 0),
      toDraftVariable(variable({ name: 'ENV' }), 1),
      { ...toDraftVariable(variable({ name: '1x' }), 2), optionsText: '\n \n' },
      toDraftVariable(variable({ name: 'q', kind: 'query', options: [], query: ' ' }), 3),
    ]
    expect(validateVariables(drafts)).toEqual({
      'variables[1].name': 'Another variable is called ENV.',
      'variables[2].name': 'Use letters, digits and _, not starting with a digit (up to 64).',
      'variables[2].options': 'Enter at least one option, one per line.',
      'variables[3].query': 'Enter a query whose first column holds the values.',
    })
  })
})
