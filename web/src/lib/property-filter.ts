/** Built-in event fields the drawer offers as filters, by TQL name (`@Level`, ...). */
export type FilterBuiltIn = 'Level' | 'Service' | 'Environment' | 'TraceId' | 'SpanId' | 'EventType' | 'MessageTemplate'

/** What a click-to-filter clause compares: a built-in, or an attribute by its key path (`['Customer', 'Tier']`). */
export type FilterTarget = { builtIn: FilterBuiltIn } | { path: readonly string[] }

export type FilterMode = 'include' | 'exclude'

// TQL keywords; a path can't start with one (the lexer reads it as the keyword).
const keywords = new Set(['and', 'or', 'not', 'true', 'false', 'null'])

// Same rule as the TQL lexer (char.IsLetter / IsLetterOrDigit on UTF-16 units): BMP letters, decimal digits, `_`.
const identifier = /^[\p{L}_][\p{L}\p{Nd}_]*$/u
const astral = /[\u{10000}-\u{10FFFF}]/u

const isName = (key: string) => identifier.test(key) && !astral.test(key)

/**
 * The TQL for a property, or null when TQL can't name it. TQL paths are dotted bare names with no quoting, so a key
 * with a dot, space, dash or leading digit (e.g. OTLP's flat `http.method`) can't be filtered on.
 */
export function propertyName(target: FilterTarget): string | null {
  if ('builtIn' in target) return `@${target.builtIn}`
  const { path } = target
  if (path.length === 0 || !path.every(isName) || keywords.has(path[0].toLowerCase())) return null
  return path.join('.')
}

/** A TQL literal for a JSON value, or null for objects, arrays and text the filter box can't hold (NUL, line breaks). */
export function literal(value: unknown): string | null {
  if (value === null) return 'null'
  if (typeof value === 'boolean') return String(value)
  // String(n) is plain or e-notation (1e+21, 5e-7), both valid TQL; JSON numbers are always finite.
  if (typeof value === 'number') return Number.isFinite(value) ? String(value) : null
  // NUL is rejected by TQL; line breaks would vanish in the single-line filter box.
  if (typeof value === 'string') return /[\0\n\r]/.test(value) ? null : `'${value.replaceAll("'", "''")}'`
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

/** True when `or` appears outside parentheses and string literals. */
function hasTopLevelOr(filter: string): boolean {
  let depth = 0
  for (let i = 0; i < filter.length; i++) {
    const c = filter[i]
    if (c === "'" || c === '"') {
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
