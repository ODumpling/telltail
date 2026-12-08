import { useQueries, useQueryClient, type Query } from '@tanstack/react-query'
import {
  filterOperators,
  maxFilters,
  maxVariables,
  variableOptionsQuery,
  type AdHocFilter,
  type DashboardVariable,
  type FilterOperator,
  type VariableKind,
  type VariableValues,
} from '@/lib/api'
import { tokenize } from '@/lib/tql'
import type { TimeRange } from '@/lib/time-range'

/**
 * Dashboard variables and ad-hoc filters in the URL, and the values panels run with. `vars` holds each chosen variable's
 * values by name (`[]`: All; a name left out: its default); `filters` holds `[property, operator, value]` triples.
 * Both are view state, never saved with the dashboard, so a link reproduces the view.
 */

/** The server's `QueryVariables` limits on what a query is given. */
const maxValues = 100
const maxValueLength = 1000
const maxPropertyLength = 1000

/** A variable name, as the server's `QueryVariables.IsValidName` reads one. */
export const variableNamePattern = /^[A-Za-z_][A-Za-z0-9_]{0,63}$/

export type VarsParam = Record<string, string[]>

export type FilterParam = [property: string, operator: FilterOperator, value: string]

/** The URL keeps search values as text (`searchSerialization`): JSON is decoded here; anything else is no value. */
function decoded(raw: unknown): unknown {
  if (typeof raw !== 'string') return raw
  try {
    return JSON.parse(raw)
  } catch {
    return undefined
  }
}

/** A value the server takes (`QueryVariables.Problem`): at most `maxValueLength` characters, no NUL. */
export const isText = (value: unknown): value is string => typeof value === 'string' && value.length <= maxValueLength && !value.includes('\0')

/**
 * Sets `key` as an own property, so a variable called `__proto__` is a key like any other (assigning it would set
 * the object's prototype, and the value would vanish).
 */
export function setOwn<T>(target: Record<string, T>, key: string, value: T) {
  Object.defineProperty(target, key, { value, enumerable: true, writable: true, configurable: true })
}

/** `vars` from the URL: names that could be variables, each with a list of values; anything else dropped (undefined when none is left). */
export function parseVarsParam(param: unknown): VarsParam | undefined {
  const raw = decoded(param)
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return undefined
  const vars: VarsParam = {}
  for (const [name, values] of Object.entries(raw).slice(0, maxVariables)) {
    if (!variableNamePattern.test(name)) continue
    // One value may be given bare (`{"env":"prod"}`), as someone writing a link by hand might.
    const list = typeof values === 'string' ? [values] : values
    if (!Array.isArray(list)) continue
    setOwn(vars, name, list.filter(isText).slice(0, maxValues))
  }
  return Object.keys(vars).length > 0 ? vars : undefined
}

/** `filters` from the URL: well-formed triples with a known operator (undefined when none is). */
export function parseFiltersParam(param: unknown): FilterParam[] | undefined {
  const raw = decoded(param)
  if (!Array.isArray(raw)) return undefined
  const filters = raw
    .filter(
      (f): f is FilterParam =>
        Array.isArray(f) &&
        f.length === 3 &&
        typeof f[0] === 'string' &&
        f[0].trim().length > 0 &&
        f[0].length <= maxPropertyLength &&
        (filterOperators as readonly unknown[]).includes(f[1]) &&
        isText(f[2]),
    )
    .slice(0, maxFilters)
  return filters.length > 0 ? filters : undefined
}

export const toFilters = (param: FilterParam[] | undefined): AdHocFilter[] =>
  (param ?? []).map(([property, operator, value]) => ({ property, operator, value }))

export const toFilterParam = (filters: AdHocFilter[]): FilterParam[] | undefined =>
  filters.length > 0 ? filters.map((f) => [f.property, f.operator, f.value]) : undefined

/** The URL's values for this variable: an exact name match first, else one that matches ignoring case. */
function chosenFor(variable: DashboardVariable, vars: VarsParam | undefined): string[] | undefined {
  if (!vars) return undefined
  if (Object.hasOwn(vars, variable.name)) return vars[variable.name]
  const key = Object.keys(vars).find((k) => k.toLowerCase() === variable.name.toLowerCase())
  return key === undefined ? undefined : vars[key]
}

/**
 * What a variable stands for: its values, or null for All; undefined while a query variable that needs its first value
 * is still loading. A list keeps only values among its options; one value unless `multi`; `[]` in the URL is All when
 * offered; values left out (or none left) take the default, and without one All when offered (and for text), else the
 * first value. A query variable keeps whatever the URL gives (its values can change with the time range).
 */
export function resolveVariable(variable: DashboardVariable, vars: VarsParam | undefined, options: string[] | undefined): string[] | null | undefined {
  const chosen = chosenFor(variable, vars)
  if (variable.kind === 'text') {
    // `[]` (or an empty value) is All, as for the others; only a value left out takes the default.
    const text = chosen ? (chosen[0] ?? '') : (variable.default[0] ?? '')
    return text === '' ? null : [text]
  }

  const keep = (values: string[]) => {
    const kept = variable.kind === 'list' ? values.filter((v) => variable.options.includes(v)) : values
    const unique = [...new Set(kept)]
    return variable.multi ? unique : unique.slice(0, 1)
  }
  if (chosen) {
    if (chosen.length === 0 && variable.includeAll) return null
    const kept = keep(chosen)
    if (kept.length > 0) return kept
  }
  const defaults = keep(variable.default)
  if (defaults.length > 0) return defaults
  if (variable.includeAll) return null
  const values = variable.kind === 'list' ? variable.options : options
  if (values === undefined) return undefined
  // A query that returns nothing: nothing to pick, so All rather than no match.
  return values.length > 0 ? [values[0]] : null
}

/** The URL's `vars` with this variable set to `values` (`[]`: All), the others kept. */
export function withVariable(vars: VarsParam | undefined, name: string, values: string[]): VarsParam {
  const next = { ...vars }
  for (const key of Object.keys(next)) if (key.toLowerCase() === name.toLowerCase()) delete next[key]
  setOwn(next, name, values)
  return next
}

/** How a variable's value reads, for its control and screen readers. */
export function describeValue(value: string[] | null | undefined): string {
  if (value === undefined) return 'Loading…'
  if (value === null) return 'All'
  if (value.length === 0) return 'None'
  return value.length <= 2 ? value.join(', ') : `${value.slice(0, 2).join(', ')} +${value.length - 2}`
}

/** A variable's label: its own, else its name. */
export const variableLabel = (variable: Pick<DashboardVariable, 'name' | 'label'>) => variable.label?.trim() || variable.name

/** The variables `query` names as `{{name}}`, lower-cased, each once (names match ignoring case, as on the server). */
export function variableReferences(query: string): string[] {
  const names = tokenize(query)
    .filter((t) => t.type === 'variable')
    .map((t) => t.text.slice(2, -2).trim().toLowerCase())
  return [...new Set(names)]
}

/**
 * The values to run `query` with: those of the variables it names (none: undefined, so a panel without variables keeps
 * running as before), and whether one of them isn't known yet. A name the dashboard lacks is left out (the server says so).
 */
export function valuesFor(
  query: string,
  variables: DashboardVariable[],
  resolved: (string[] | null | undefined)[],
): { values: VariableValues | undefined; waiting: boolean } {
  const names = variableReferences(query)
  if (names.length === 0) return { values: undefined, waiting: false }
  const values: VariableValues = {}
  let waiting = false
  for (const name of names) {
    const index = variables.findIndex((v) => v.name.toLowerCase() === name)
    if (index < 0) continue
    const value = resolved[index]
    if (value === undefined) waiting = true
    else setOwn(values, variables[index].name, value)
  }
  return { values, waiting }
}

/** A variable on screen: what it stands for (null: All; undefined: not known yet), and what it offers. */
export type VariableState = {
  variable: DashboardVariable
  value: string[] | null | undefined
  /** A list's options, a query's values once loaded (none when its query failed before it ever loaded). */
  options: string[] | undefined
  /** Why a query's values didn't load (or reload: `options` are then the last ones it had). */
  error: Error | null
  /** Whether a query's values loaded before (even none): an error is then a failed refresh. */
  loaded?: boolean
}

// Each option query's last error: one that never loaded forgets its error as each fetch starts (it is pending again).
// Dropped with the query when the cache drops it.
const lastErrors = new WeakMap<Query, Error>()

/**
 * Each variable's value: from the URL's `vars`, else its default. A query variable's values load in order, each query
 * run with the values of the variables before it that it names, so choosing one reloads those after it. With
 * `refreshMs` (the dashboard's auto-refresh) they reload that often too, as the panels do, so new values show up.
 */
export function useDashboardVariables(variables: DashboardVariable[], vars: VarsParam | undefined, range: TimeRange, refreshMs?: number) {
  const queryClient = useQueryClient()
  const configs = []
  const states: VariableState[] = []
  const resolved: (string[] | null | undefined)[] = []
  for (const variable of variables) {
    let options = variable.kind === 'list' ? variable.options : undefined
    let error: Error | null = null
    let loaded = false
    if (variable.kind === 'query' && variable.query) {
      const { values, waiting } = valuesFor(variable.query, variables, resolved)
      if (!waiting) {
        // Only what it notifies on: this hook reads the cache below, not the results.
        const config = {
          ...variableOptionsQuery({ query: variable.query, range, variables: values }),
          refetchInterval: refreshMs ?? (false as const),
          notifyOnChangeProps: ['data', 'error', 'failureCount'] as ('data' | 'error' | 'failureCount')[],
        }
        configs.push(config)
        const state = queryClient.getQueryState(config.queryKey)
        loaded = state?.data !== undefined
        // A failed query offers nothing to pick: the default, else All, so the panels still run, from its first failure
        // (retries go on behind, and their values show when one succeeds). A failed reload (auto-refresh, Refresh) keeps the
        // values it had, so the panels don't switch values over a passing error, but the control still says it failed.
        // It stays failed until a load succeeds: a refetch (auto-refresh) of one that never loaded starts as pending,
        // without its error, so the error is kept (lastErrors), and the value doesn't flicker to "not known yet" and back.
        const query = queryClient.getQueryCache().find({ queryKey: config.queryKey, exact: true })
        const failed =
          !!state && (state.status === 'error' || state.fetchFailureCount > 0 || state.errorUpdatedAt > state.dataUpdatedAt)
        const reason = state?.error ?? (state && state.fetchFailureCount > 0 ? state.fetchFailureReason : null)
        if (query && reason) lastErrors.set(query, reason)
        if (failed) {
          error = reason ?? (query && lastErrors.get(query)) ?? new Error('Couldn’t load values.')
          options = state?.data ?? []
        } else options = state?.data
      }
    }
    const value = resolveVariable(variable, vars, options)
    resolved.push(value)
    states.push({ variable, value, options, error, loaded })
  }
  // Subscribes to the option queries (loading those not cached), so their results rerender this.
  useQueries({ queries: configs })
  return { states, resolved }
}

/** A variable being edited: options and defaults as text, one per line. */
export type DraftVariable = {
  key: number
  name: string
  label: string
  kind: VariableKind
  optionsText: string
  query: string
  multi: boolean
  includeAll: boolean
  defaultText: string
}

const lines = (text: string) =>
  text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0)

export const toDraftVariable = (variable: DashboardVariable, key: number): DraftVariable => ({
  key,
  name: variable.name,
  label: variable.label ?? '',
  kind: variable.kind,
  optionsText: variable.options.join('\n'),
  query: variable.query ?? '',
  multi: variable.multi,
  includeAll: variable.includeAll,
  defaultText: variable.default.join('\n'),
})

export const newDraftVariable = (key: number, taken: string[]): DraftVariable => {
  let n = 1
  while (taken.some((name) => name.toLowerCase() === `var${n}`)) n++
  return { key, name: `var${n}`, label: '', kind: 'list', optionsText: '', query: '', multi: false, includeAll: true, defaultText: '' }
}

/** What a save sends: only the settings the kind uses. */
export function fromDraftVariable(draft: DraftVariable): DashboardVariable {
  const choices = draft.kind !== 'text'
  const defaultValues = draft.kind === 'text' ? (draft.defaultText.trim() ? [draft.defaultText.trim()] : []) : lines(draft.defaultText)
  return {
    name: draft.name.trim(),
    label: draft.label.trim() || null,
    kind: draft.kind,
    options: draft.kind === 'list' ? lines(draft.optionsText) : [],
    query: draft.kind === 'query' ? draft.query.trim() || null : null,
    multi: choices && draft.multi,
    includeAll: choices && draft.includeAll,
    default: draft.multi || draft.kind === 'text' ? defaultValues : defaultValues.slice(0, 1),
  }
}

/** Errors to show before saving, keyed as the server keys them (`variables[0].name`). */
export function validateVariables(variables: DraftVariable[]): Record<string, string> {
  const errors: Record<string, string> = {}
  const seen = new Set<string>()
  variables.forEach((draft, i) => {
    const name = draft.name.trim()
    if (!name) errors[`variables[${i}].name`] = 'Enter a name.'
    else if (!variableNamePattern.test(name))
      errors[`variables[${i}].name`] = 'Use letters, digits and _, not starting with a digit (up to 64).'
    else if (seen.has(name.toLowerCase())) errors[`variables[${i}].name`] = `Another variable is called ${name}.`
    seen.add(name.toLowerCase())
    if (draft.kind === 'list' && lines(draft.optionsText).length === 0) errors[`variables[${i}].options`] = 'Enter at least one option, one per line.'
    if (draft.kind === 'query' && !draft.query.trim()) errors[`variables[${i}].query`] = 'Enter a query whose first column holds the values.'
  })
  return errors
}
