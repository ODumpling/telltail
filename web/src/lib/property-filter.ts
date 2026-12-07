import { isRawJson } from '@/lib/json'

/** Built-in event fields the drawer offers as filters, by TQL name (`@Level`, ...). */
export type FilterBuiltIn = 'Level' | 'Service' | 'Environment' | 'TraceId' | 'SpanId' | 'EventType' | 'MessageTemplate' | 'Pattern'

/**
 * What a click-to-filter clause compares: a built-in, an attribute by its key path (`['Customer', 'Tier']`), a
 * resource attribute by its key (`'service.version'`), or a computed field by its name (`'user'`, written `$user`).
 */
export type FilterTarget = { builtIn: FilterBuiltIn } | { path: readonly string[] } | { resource: string } | { computed: string }

export type FilterMode = 'include' | 'exclude'

// TQL keywords; a bare path can't start with one (the lexer reads it as the keyword).
const keywords = new Set(['and', 'or', 'not', 'true', 'false', 'null'])

// Same rule as the TQL lexer (char.IsLetter / IsLetterOrDigit on UTF-16 units): BMP letters, decimal digits, `_`.
const identifier = /^[\p{L}_][\p{L}\p{Nd}_]*$/u
const astral = /[\u{10000}-\u{10FFFF}]/u

const isName = (key: string) => identifier.test(key) && !astral.test(key)

/**
 * A path segment as TQL (same rule as the server's `TqlNames.Quote`): bare when it's a plain name (and, as the
 * `first` segment, not a keyword), else backtick-quoted with backticks doubled: `http.method` → `` `http.method` ``.
 */
export function quoteName(key: string, first = true): string {
  return isName(key) && !(first && keywords.has(key.toLowerCase())) ? key : `\`${key.replaceAll('`', '``')}\``
}

// NUL is rejected by TQL; line breaks would vanish in the single-line editor.
const unwritable = /[\0\n\r]/

/** The TQL for a property, or null when TQL can't name it (an empty key, or one with NUL or a line break). */
export function propertyName(target: FilterTarget): string | null {
  if ('builtIn' in target) return `@${target.builtIn}`
  if ('computed' in target) return /^[A-Za-z_][A-Za-z0-9_]*$/.test(target.computed) ? `$${target.computed}` : null
  if ('resource' in target) {
    // Resource keys are flat: the text after `@Resource.` is the key, dots included.
    const { resource: key } = target
    if (key === '' || unwritable.test(key)) return null
    return `@Resource.${key.split('.').every(isName) ? key : quoteName(key)}`
  }
  const { path } = target
  if (path.length === 0 || path.some((key) => key === '' || unwritable.test(key))) return null
  return path.map((key, i) => quoteName(key, i === 0)).join('.')
}

/** A TQL literal for a JSON value, or null for objects, arrays and text the filter box can't hold (NUL, line breaks). */
export function literal(value: unknown): string | null {
  if (value === null) return 'null'
  if (typeof value === 'boolean') return String(value)
  // String(n) is plain or e-notation (1e+21, 5e-7), both valid TQL; JSON numbers are always finite. A whole number of
  // 2^53 or more in size that wasn't kept exact (the browser can't) may be rounded: written as digits, TQL would compare
  // it exactly and miss the stored integer, so it is written in e-notation, which TQL compares as a double.
  if (typeof value === 'number') {
    if (!Number.isFinite(value)) return null
    return Math.abs(value) >= 2 ** 53 && Number.isInteger(value) ? value.toExponential() : String(value)
  }
  // An integer beyond 2^53, kept exact: its digits are a valid TQL number.
  if (isRawJson(value)) return value.rawJSON
  if (typeof value === 'string') return unwritable.test(value) ? null : `'${value.replaceAll("'", "''")}'`
  return null
}

/**
 * `name = value` (include) or `name != value` (exclude), or null when the property or value can't be expressed.
 * Exclude keeps events without the property (`!=` is `not =`); for null it means "has a value".
 */
export function propertyFilter(target: FilterTarget, value: unknown, mode: FilterMode): string | null {
  const name = propertyName(target)
  const text = literal(value)
  if (name === null || text === null) return null
  return `${name} ${mode === 'include' ? '=' : '!='} ${text}`
}

/** `filter and clause`; the filter is parenthesized when a top-level `or` would otherwise bind looser than `and`. */
export function appendFilter(filter: string, clause: string): string {
  const current = filter.trim()
  if (!current) return clause
  return hasTopLevelOr(current) ? `(${current}) and ${clause}` : `${current} and ${clause}`
}

/**
 * True when `filter` already narrows to `clause`: it is the clause, or ends with `and` the clause with no top-level
 * `or` before it (`A or B and clause` reads `A or (B and clause)`, so appending would still narrow it).
 */
export function hasClause(filter: string, clause: string): boolean {
  const current = filter.trim()
  return current === clause || (current.endsWith(` and ${clause}`) && !hasTopLevelOr(current))
}

/** True when `or` appears outside parentheses, string literals and quoted names. */
function hasTopLevelOr(filter: string): boolean {
  let depth = 0
  for (let i = 0; i < filter.length; i++) {
    const c = filter[i]
    if (c === "'" || c === '"' || c === '`') {
      // A doubled quote inside a string ends and restarts it, which this skip handles too.
      const end = filter.indexOf(c, i + 1)
      if (end < 0) return false
      i = end
    } else if (c === '(') depth++
    else if (c === ')') depth--
    else if (/[\p{L}\p{N}_@.]/u.test(c)) {
      let end = i
      while (end < filter.length && /[\p{L}\p{N}_@.]/u.test(filter[end])) end++
      if (depth <= 0 && filter.slice(i, end).toLowerCase() === 'or') return true
      i = end - 1
    }
  }
  return false
}
