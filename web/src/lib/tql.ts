import type { Completion, CompletionContext, CompletionResult } from '@codemirror/autocomplete'
import { HighlightStyle, StreamLanguage } from '@codemirror/language'
import { tags } from '@lezer/highlight'
import { logLevels, type PropertyCatalog } from '@/lib/api'
import { literal, propertyName } from '@/lib/property-filter'

/**
 * TQL for the query editor: a forgiving tokenizer (never throws; the server reports errors), highlighting and
 * autocomplete. The server's `TqlLexer`/`TqlParser` are the reference; this only has to agree on token boundaries.
 */

export type TokenType =
  | 'string'
  | 'number'
  | 'name' // property path or contextual word (like, select, has, ...)
  | 'builtin' // @Level, @Resource.key, $computed
  | 'variable' // {{name}}: a dashboard variable
  | 'keyword' // and, or, not
  | 'atom' // true, false, null
  | 'operator' // comparisons and + - / % (* is 'star')
  | 'open' // ( or [
  | 'close' // ) or ]
  | 'comma'
  | 'star'
  | 'pipe' // |, between the stages of a piped query
  | 'error'

export type Token = { type: TokenType; from: number; to: number; text: string }

const keywords = new Set(['and', 'or', 'not'])
const atoms = new Set(['true', 'false', 'null'])
const nameStart = /[\p{L}_]/u
const namePart = /[\p{L}\p{N}_]/u

/** End of a bare or backtick-quoted path segment starting at `pos` (an unterminated quote runs to the end). */
function segmentEnd(text: string, pos: number): number {
  if (text[pos] === '`') {
    let i = pos + 1
    while (i < text.length) {
      if (text[i] === '`') {
        if (text[i + 1] !== '`') return i + 1
        i++
      }
      i++
    }
    return text.length
  }
  let i = pos + 1
  while (i < text.length && namePart.test(text[i])) i++
  return i
}

const isSegmentStart = (c: string | undefined) => c !== undefined && (c === '`' || nameStart.test(c))

/** An array step right after a name: `[n]`, `[?]` or `[*]`. */
const arrayStep = /^\[(?:\?|\*|\d+)\]/

/**
 * segment ('.' segment | array step)*, keeping a trailing '.' so `Customer.` can be completed. Array steps only with
 * `elements` (attribute paths), and not after a bare keyword or `in` (`x in['a']` is the in operator and a list).
 */
function pathEnd(text: string, pos: number, elements = false): number {
  let i = segmentEnd(text, pos)
  let steps = elements && (text[pos] === '`' || !/^(in|and|or|not|true|false|null)$/i.test(text.slice(pos, i)))
  for (;;) {
    const step = steps ? arrayStep.exec(text.slice(i)) : null
    if (step) {
      i += step[0].length
      continue
    }
    if (text[i] !== '.') break
    i++
    if (!isSegmentStart(text[i])) break
    i = segmentEnd(text, i)
    steps = elements
  }
  return i
}

function readToken(text: string, pos: number): { type: TokenType; end: number } {
  const c = text[pos]
  const two = text.slice(pos, pos + 2)
  if (c === "'" || c === '"') {
    let i = pos + 1
    while (i < text.length) {
      if (text[i] === c) {
        if (text[i + 1] !== c) return { type: 'string', end: i + 1 }
        i++
      }
      i++
    }
    return { type: 'string', end: text.length }
  }
  if (c === '@') return { type: 'builtin', end: isSegmentStart(text[pos + 1]) ? pathEnd(text, pos + 1) : pos + 1 }
  // A computed field: $ and a plain ASCII name, as the server's lexer reads it (no keys or elements).
  if (c === '$') return { type: 'builtin', end: pos + 1 + (/^[A-Za-z_][A-Za-z0-9_]*/.exec(text.slice(pos + 1))?.[0].length ?? 0) }
  // A dashboard variable: {{name}}, spaces (not tabs or line breaks) allowed inside the braces, a name of at most 64
  // characters, as the server's lexer reads it.
  if (two === '{{') {
    const match = /^\{\{ *[A-Za-z_][A-Za-z0-9_]{0,63} *\}\}/.exec(text.slice(pos))
    return match ? { type: 'variable', end: pos + match[0].length } : { type: 'error', end: pos + 2 }
  }
  if (/\d/.test(c) || (c === '.' && /\d/.test(text[pos + 1] ?? ''))) {
    const match = /^(?:\d*\.?\d+|\d+\.)(?:[eE][+-]?\d+)?[\p{L}\p{N}_.]*/u.exec(text.slice(pos))!
    return { type: 'number', end: pos + match[0].length }
  }
  if (isSegmentStart(c)) {
    const end = pathEnd(text, pos, true)
    const word = text.slice(pos, end).toLowerCase()
    return { type: keywords.has(word) ? 'keyword' : atoms.has(word) ? 'atom' : 'name', end }
  }
  if (['!=', '<>', '<=', '>='].includes(two)) return { type: 'operator', end: pos + 2 }
  if (c === '=' || c === '<' || c === '>' || c === '-' || c === '+' || c === '/' || c === '%') return { type: 'operator', end: pos + 1 }
  if (c === '(' || c === '[') return { type: 'open', end: pos + 1 }
  if (c === ')' || c === ']') return { type: 'close', end: pos + 1 }
  if (c === ',') return { type: 'comma', end: pos + 1 }
  if (c === '*') return { type: 'star', end: pos + 1 }
  if (c === '|') return { type: 'pipe', end: pos + 1 }
  return { type: 'error', end: pos + (text.codePointAt(pos)! > 0xffff ? 2 : 1) }
}

export function tokenize(text: string): Token[] {
  const tokens: Token[] = []
  let pos = 0
  while (pos < text.length) {
    if (/\s/.test(text[pos])) {
      pos++
      continue
    }
    const { type, end } = readToken(text, pos)
    tokens.push({ type, from: pos, to: end, text: text.slice(pos, end) })
    pos = end
  }
  return tokens
}

/**
 * A path's keys, unquoted: `` Customer.`a.b` `` → `['Customer', 'a.b']`. A trailing '.' adds an empty last key. An array
 * step is a key of its own: `Items[0].Sku` → `['Items', '0', 'Sku']`, `Tags[?]` → `['Tags', '?']`.
 */
export function pathKeys(text: string): string[] {
  const keys: string[] = []
  let pos = 0
  while (pos <= text.length) {
    let end = pos < text.length ? segmentEnd(text, pos) : pos
    const raw = text.slice(pos, end)
    keys.push(raw.startsWith('`') ? raw.slice(1, raw.endsWith('`') && raw.length > 1 ? -1 : undefined).replaceAll('``', '`') : raw)
    for (let step = arrayStep.exec(text.slice(end)); step; step = arrayStep.exec(text.slice(end))) {
      keys.push(step[0].slice(1, -1))
      end += step[0].length
    }
    if (text[end] !== '.') break
    pos = end + 1
  }
  return keys
}

const textOperators = new Set(['like', 'ci_contains', 'matches', 'search'])
/** Functions of a value (as the server's TqlFunction, plus starts_with/ends_with and now), with their arguments. */
const valueFunctions: readonly (readonly [name: string, args: string])[] = [
  ['starts_with', '(text, prefix)'],
  ['ends_with', '(text, suffix)'],
  ['lower', '(text)'],
  ['upper', '(text)'],
  ['length', '(text or array)'],
  ['substring', '(text, start, length)'],
  ['index_of', '(text, search)'],
  ['extract', "(text, 'regex')"],
  ['to_number', '(text)'],
  ['to_text', '(value)'],
  ['hour_of_day', '(@Timestamp)'],
  ['day_of_week', '(@Timestamp)'],
  ['typeof', '(attribute)'],
  ['now', '() - 1h'],
]
/** The functions in valueFunctions that are conditions, not values. */
const conditionFunctions = new Set(['starts_with', 'ends_with'])
/** The functions whose arguments are text (or, for typeof and to_text, an attribute): never @Timestamp or @Id. */
const textFunctions = new Set(['starts_with', 'ends_with', 'lower', 'upper', 'length', 'substring', 'index_of', 'extract', 'to_number', 'to_text', 'typeof'])
const functions = new Set(['has', 'count', 'sum', 'avg', 'min', 'max', 'percentile', 'first', 'last', 'time', ...valueFunctions.map(([name]) => name)])
const isOperand = (type: TokenType | null) =>
  type === 'name' || type === 'builtin' || type === 'variable' || type === 'string' || type === 'number' || type === 'atom' || type === 'close'

/**
 * Whether `if` at `pos` (just after it) starts a conditional rather than naming an attribute, as the server's parser
 * decides: the next token has to start its condition (`if = 1` and `if in [1]` are the attribute `if`).
 */
function startsCondition(text: string, pos: number): boolean {
  let i = pos
  while (i < text.length && /\s/.test(text[i])) i++
  if (i >= text.length) return false
  const { type, end } = readToken(text, i)
  const word = text.slice(i, end).toLowerCase()
  if (type === 'keyword') return word === 'not' && !/^\s*in(?![\p{L}\p{N}_.])/iu.test(text.slice(end))
  if (type === 'name') return !textOperators.has(word) && !['in', 'then', 'else'].includes(word)
  if (type === 'operator') return text[i] === '-'
  return type === 'open' ? text[i] === '(' : type === 'builtin' || type === 'variable' || type === 'string' || type === 'number' || type === 'atom'
}

/** The `if`, `then` and `else` keywords among `tokens` of `text`: if opens a conditional, then and else follow an operand. */
function conditionalKeywords(text: string, tokens: Token[]): { keywords: Set<number>; pending: 'then' | 'else' | null } {
  const keywords = new Set<number>()
  const open: ('then' | 'else')[] = []
  tokens.forEach((token, i) => {
    const word = token.text.toLowerCase()
    const prev = tokens[i - 1]
    // count(distinct if ...): distinct after ( is a keyword.
    const keywordBefore = /^(where|by|select)$/i.test(prev?.text ?? '') || (/^distinct$/i.test(prev?.text ?? '') && tokens[i - 2]?.text === '(')
    const afterOperand = prev && isOperand(prev.type) && !keywords.has(i - 1) && !keywordBefore
    if (token.type !== 'name') return
    if (word === 'if' && !afterOperand && startsCondition(text, token.to)) {
      keywords.add(i)
      open.push('then')
    } else if (word === open.at(-1) && afterOperand) {
      keywords.add(i)
      if (open.pop() === 'then') open.push('else')
    }
  })
  return { keywords, pending: open.at(-1) ?? null }
}

// select like 'x', select in [...], select not in [...]: filters on an attribute called select (as isAggregateQuery).
const filterAfterSelect = (rest: string) => /^\s*(?:like|ci_contains|matches|search|in|not)(?![\p{L}\p{N}_.])/iu.test(rest)

/** The stages of a piped query (the server's `TqlParser.PipeStages`), with what each takes. */
export const pipeStages: readonly (readonly [name: string, args: string])[] = [
  ['where', '<condition>'],
  ['eval', '<name> = <value>, ...'],
  ['parse', "<text> '<regex>' as <name>, ..."],
  ['lookup', '<table> on <column> = <value> [ci]'],
  ['join', '[left|inner] (<piped query>) [on <key> [= <value>], ...]'],
  ['stats', '<aggregate> [as <name>], ... [by <key>, ...]'],
  ['sort', '<value> [asc|desc], ...'],
  ['limit', '<n>'],
  ['fields', '<value> [as <name>], ...'],
]
const stageNames = new Set(pipeStages.map(([name]) => name))

/** The contextual words of each stage, keywords after an operand (`stats count(*) as n by x`). */
const stageWords: Record<string, readonly string[]> = {
  parse: ['as'],
  lookup: ['on', 'ci'],
  join: ['on'],
  stats: ['as', 'by'],
  sort: ['asc', 'desc'],
  fields: ['as'],
}

type HighlightState = {
  prev: TokenType | null
  prevWord: string
  /** In a piped query: the stage being written (after its keyword), lower case. */
  stage: string | null
  select: boolean
  /** In a select's order by, where asc and desc are keywords. */
  orderBy: boolean
  first: boolean
  infixNot: boolean
  /** The parentheses open, and the depths at which a join's query opened (its stage again after it closes). */
  depth: number
  joins: number[]
  /** The keywords open conditionals wait for, innermost last. */
  ifs: ('then' | 'else')[]
}

/** Highlighting: keywords, contextual words (like, select ... where ... group by), functions, properties, values. */
export const tqlLanguage = StreamLanguage.define<HighlightState>({
  name: 'tql',
  startState: () => ({ prev: null, prevWord: '', stage: null, select: false, orderBy: false, first: true, infixNot: false, depth: 0, joins: [], ifs: [] }),
  copyState: (state) => ({ ...state, joins: [...state.joins], ifs: [...state.ifs] }),
  token(stream, state) {
    if (stream.eatSpace()) return null
    const text = stream.string
    const from = stream.pos
    const { type, end } = readToken(text, from)
    stream.pos = end
    const word = text.slice(from, end).toLowerCase()
    const next = text.slice(end).trimStart()[0]
    // tql-prefixed: plain names like "builtin" are legacy stream token names with their own tags.
    let style: string
    if (type === 'name') {
      const after = state.prev
      // A stage's keyword right after |, and its contextual words after an operand (not a quoted name).
      if (after === 'pipe' && stageNames.has(word) && text[from] !== '`') {
        style = 'keyword'
        state.stage = word
      } else if (state.stage === 'join' && state.prevWord === 'join' && (word === 'left' || word === 'inner')) style = 'keyword'
      else if (state.stage && stageWords[state.stage]?.includes(word) && isOperand(after) && !state.prevWord && !state.ifs.length) style = 'keyword'
      // After an operand, not after a contextual keyword (where in in [1] group by in).
      else if ((textOperators.has(word) || word === 'in') && isOperand(after) && !state.prevWord) style = 'keyword'
      // The line is all the highlighter sees: an if that ends one starts a conditional on the next.
      else if (word === 'if' && !(isOperand(after) && !state.prevWord) && (startsCondition(text, end) || /^\s*$/.test(text.slice(end)))) {
        style = 'keyword'
        state.ifs.push('then')
      } else if (word === state.ifs.at(-1) && isOperand(after) && !state.prevWord) {
        style = 'keyword'
        if (state.ifs.pop() === 'then') state.ifs.push('else')
      }
      else if (word === 'in' && state.infixNot) style = 'keyword' // property not in [...]
      else if (word === 'select' && state.first && next !== undefined && /[\p{L}_@]/u.test(next) && !filterAfterSelect(text.slice(end))) {
        style = 'keyword'
        state.select = true
      } else if (state.select && (word === 'where' || word === 'group' || word === 'having' || word === 'limit') && isOperand(after) && !state.prevWord) style = 'keyword'
      else if (state.orderBy && word === 'limit' && (state.prevWord === 'asc' || state.prevWord === 'desc')) style = 'keyword'
      else if (state.select && word === 'order' && isOperand(after) && !state.prevWord && /^\s*by(?![\p{L}\p{N}_.])/iu.test(text.slice(end))) style = 'keyword'
      else if (state.select && word === 'by' && (state.prevWord === 'group' || state.prevWord === 'order')) {
        style = 'keyword'
        state.orderBy = state.prevWord === 'order'
      } else if (state.orderBy && (word === 'asc' || word === 'desc') && isOperand(after) && !state.prevWord) style = 'keyword'
      else if ((state.select || state.stage === 'stats') && word === 'distinct' && after === 'open') style = 'keyword'
      else if (functions.has(word) && next === '(') style = 'function'
      else style = 'property'
    } else {
      style = { builtin: 'builtin', variable: 'variable', keyword: 'keyword', atom: 'atom', string: 'string', number: 'number', operator: 'operator', star: 'operator', pipe: 'operator', open: 'paren', close: 'paren', comma: 'punctuation', error: 'invalid' }[type]
    }
    // A join's query: a query of its own inside its parentheses, then the join's stage again (its on).
    if (type === 'open') {
      if (state.stage === 'join' && text[from] === '(' && /^(join|left|inner)$/.test(state.prevWord)) {
        state.joins.push(state.depth)
        Object.assign(state, { stage: null, select: false, orderBy: false, ifs: [] })
      }
      state.depth++
    } else if (type === 'close' && state.depth > 0) {
      state.depth--
      if (state.joins.at(-1) === state.depth) {
        state.joins.pop()
        Object.assign(state, { stage: 'join', select: false, orderBy: false, ifs: [] })
      }
    }
    // A new stage: what the one before had open is closed.
    if (type === 'pipe') Object.assign(state, { stage: null, select: false, orderBy: false, ifs: [] })
    state.infixNot = type === 'keyword' && word === 'not' && isOperand(state.prev) && !state.prevWord
    state.prev = type
    state.prevWord = style === 'keyword' ? word : ''
    state.first = false
    return `tql-${style}`
  },
  tokenTable: {
    'tql-keyword': tags.keyword,
    'tql-atom': tags.atom,
    'tql-string': tags.string,
    'tql-number': tags.number,
    'tql-property': tags.propertyName,
    'tql-builtin': tags.special(tags.propertyName),
    'tql-variable': tags.special(tags.variableName),
    'tql-function': tags.function(tags.variableName),
    'tql-operator': tags.operator,
    'tql-paren': tags.paren,
    'tql-punctuation': tags.separator,
    'tql-invalid': tags.invalid,
  },
})

export const tqlHighlightStyle = HighlightStyle.define([
  { tag: tags.keyword, class: 'tql-keyword text-violet-700 dark:text-violet-400' },
  { tag: tags.atom, class: 'tql-atom text-sky-700 dark:text-sky-400' },
  { tag: tags.string, class: 'tql-string text-emerald-700 dark:text-emerald-400' },
  { tag: tags.number, class: 'tql-number text-sky-700 dark:text-sky-400' },
  { tag: tags.propertyName, class: 'tql-property text-foreground' },
  { tag: tags.special(tags.propertyName), class: 'tql-builtin text-amber-700 dark:text-amber-400' },
  { tag: tags.special(tags.variableName), class: 'tql-variable text-teal-700 dark:text-teal-400' },
  { tag: tags.function(tags.variableName), class: 'tql-function text-violet-700 dark:text-violet-400' },
  { tag: tags.operator, class: 'tql-operator text-muted-foreground' },
  { tag: tags.invalid, class: 'tql-invalid text-destructive' },
])

/** Event built-ins, as TQL names. */
export const builtIns = [
  'Level',
  'Message',
  'MessageTemplate',
  'Timestamp',
  'Exception',
  'TraceId',
  'SpanId',
  'Service',
  'Environment',
  'ErrorGroup',
  'EventType',
  'Pattern',
  'Id',
] as const

/** Span built-ins (trace list filters), as TQL names. */
export const spanBuiltIns = ['Timestamp', 'TraceId', 'SpanId', 'Service', 'Environment', 'ErrorGroup', 'Name', 'Kind', 'Status', 'Duration'] as const

export const spanStatuses = ['Unset', 'Ok', 'Error'] as const
export const spanKinds = ['Unspecified', 'Internal', 'Server', 'Client', 'Producer', 'Consumer'] as const

const comparison = new Set(['=', '!=', '<>', '<', '<=', '>', '>='])
const aggregates = ['count(*)', 'count(', 'sum(', 'avg(', 'min(', 'max(', 'percentile(', 'first(', 'last(']

/**
 * The select clause `text` ends in (the last clause keyword), if any. where, having and limit are clauses only after
 * an operand: after a keyword or an operator they name an attribute (`where limit > 5`).
 */
function selectClause(text: string): 'where' | 'group by' | 'having' | 'order by' | 'limit' | undefined {
  const tokens = tokenize(text)
  for (let i = tokens.length - 1; i >= 0; i--) {
    if (tokens[i].type !== 'name') continue
    const word = tokens[i].text.toLowerCase()
    const prev = tokens[i - 1]
    if (word === 'by' && prev?.type === 'name' && /^(group|order)$/i.test(prev.text)) return `${prev.text.toLowerCase()} by` as 'group by' | 'order by'
    const afterOperand = !!prev && isOperand(prev.type) && !(prev.type === 'name' && /^(select|where|by|having|limit|then|else|if)$/i.test(prev.text))
    if ((word === 'where' || word === 'having' || word === 'limit') && afterOperand) return word
  }
  return undefined
}

/** The clauses that may follow an operand in `clause`. */
const nextClauses = {
  none: ['where', 'group by', 'having', 'order by', 'limit'],
  where: ['group by', 'having', 'order by', 'limit'],
  'group by': ['having', 'order by', 'limit'],
  having: ['order by', 'limit'],
  'order by': ['asc', 'desc', 'limit'],
  limit: [],
} as const

/** A computed field for completion: its name, and whether it stands for an attribute (so `typeof()` takes it). */
export type ComputedName = { name: string; attribute: boolean }

/**
 * Autocomplete: built-ins, computed fields, attribute paths and resource keys (quoted where TQL needs it) where a
 * property can go, their common values after a comparison, and keywords/operators after an operand. `catalog` and
 * `computed` (the computed fields) are read on each call, so they can arrive after the editor is created.
 */
export function tqlCompletions(
  catalog: () => PropertyCatalog | undefined,
  names: readonly string[] = builtIns,
  computed: () => readonly ComputedName[] | undefined = () => undefined,
) {
  return (context: CompletionContext): CompletionResult | null => {
    const text = context.state.sliceDoc(0, context.pos)
    const tokens = tokenize(text)
    const last = tokens.at(-1)
    const typing =
      last && last.to === context.pos && last.type !== 'operator' && last.type !== 'open' && last.type !== 'close' && last.type !== 'comma' && last.type !== 'star' && last.type !== 'pipe'
        ? last
        : undefined
    const preceding = typing ? tokens.slice(0, -1) : tokens
    // In a piped query, the stage being written: completed from its own tokens (after its keyword).
    const piped = pipelineAt(preceding)
    const before = piped?.tokens ?? preceding
    const prev = before.at(-1)
    const subject = before.at(-2)
    const from = typing?.from ?? context.pos
    // Replace the whole token under the cursor, e.g. the closing quote closeBrackets added.
    const to = typing ? (tokenize(context.state.doc.toString()).find((t) => t.from === from)?.to ?? context.pos) : context.pos
    const word = typing?.text ?? ''
    const select =
      !piped && tokens[0]?.text.toLowerCase() === 'select' && tokens.length > 1 && tokens[1].type !== 'operator' && !filterAfterSelect(text.slice(tokens[0].to))
    const clause = select ? selectClause(text.slice(0, from)) : undefined
    const data = catalog()

    // Right after |: the stages.
    if (piped && piped.stage === undefined) {
      if ((!typing && !context.explicit) || (typing && typing.type !== 'name')) return null
      // A joined query has no lookup or join of its own.
      const stages = piped.joined ? pipeStages.filter(([label]) => label !== 'lookup' && label !== 'join') : pipeStages
      return { from, to, options: stages.map(([label, detail]) => ({ label, apply: `${label} `, type: 'keyword', detail })) }
    }
    const stage = piped?.stage
    // Where a stage takes a name of its own (eval x =, as x, lookup's table and columns) or a number (limit): nothing to offer.
    const stageAt = stage !== undefined ? stageSlot(stage, before, text) : undefined
    // A joined time key's value is a time (Sol r4): @Timestamp, or after stats these rows' time columns (Opus r6). Another
    // name of a time (eval t = @Timestamp, an earlier join's time column) is taken too but not offered: the server says
    // which are (Opus r5).
    if (stageAt === 'time') {
      if (!typing && !context.explicit) return null
      const { keys, times } = joinedColumns(preceding)
      const labels = piped?.columnsOnly ? [...keys].filter(([, key]) => times.has(key)).map(([label]) => label) : ['@Timestamp']
      return labels.length > 0 ? { from, to, options: labels.map((label) => ({ label, type: piped?.columnsOnly ? 'variable' : 'constant' })) } : null
    }
    const slot = stageAt
    if (slot === 'none') return null
    if (slot && typeof slot === 'object') {
      if (!typing && !context.explicit) return null
      return slot.length > 0 ? { from, to, options: slot.map((label) => ({ label, type: 'keyword' })) } : null
    }

    // property in [|  or  property not in ['a', |
    const list = listSubject(before)
    if (list) {
      if (prev?.text === '-') return null // a negative number is being written
      if (typing && typing.type !== 'string' && typing.type !== 'number' && typing.type !== 'atom') return null
      const options = valuesFor(list, data)
      return options.length > 0 ? { from, to, options } : null
    }

    // property = |  or  property like |
    const valueSlot =
      slot !== 'value' && prev && subject && (subject.type === 'name' || subject.type === 'builtin') &&
      ((prev.type === 'operator' && comparison.has(prev.text)) || (prev.type === 'name' && textOperators.has(prev.text.toLowerCase())))
    // A name after a comparison operator is the other property (a = b): property completion below.
    const otherProperty = typing && (typing.type === 'name' || typing.type === 'builtin') && prev?.type === 'operator'
    if (valueSlot && !otherProperty) {
      if (typing && typing.type !== 'string' && typing.type !== 'number' && typing.type !== 'atom') return null
      // A regular expression isn't a value; stored values would need escaping to work as one. A search is words, whose
      // quotes, * and ~ a stored value would need escaping from too.
      if (prev.text.toLowerCase() === 'matches' || prev.text.toLowerCase() === 'search') return null
      // like / ci_contains take text only.
      const options = valuesFor(subject, data).filter((o) => prev.type === 'operator' || o.type === 'text')
      // @Timestamp compares with now() as well as a date.
      if (prev.type === 'operator' && subject.text.toLowerCase() === '@timestamp' && !typing) {
        options.push({ label: 'now', apply: 'now()', type: 'function', detail: '() - 1h' })
      }
      return options.length > 0 ? { from, to, options } : null
    }

    if (!typing && !context.explicit) return null
    if (typing?.type === 'string' || typing?.type === 'number') return null

    // After an operand: operators and joins.
    const { keywords, pending } = conditionalKeywords(text, before)
    if (prev && isOperand(prev.type) && !(prev.type === 'name' && /^(not|select|where|by|having|limit)$/i.test(prev.text)) && !keywords.has(before.length - 1)) {
      if (clause === 'limit') return null
      // group by and order by keys are values (order by ones take asc or desc once), not conditions.
      const keys = (clause === 'group by' || clause === 'order by') && !pending && !enclosingCall(before)
      const property = (prev.type === 'name' || prev.type === 'builtin') && !keys
      const ordered = /^(asc|desc)$/i.test(prev.text)
      const options: Completion[] = [
        ...(property ? [...textOperators, 'in', 'not in'].map((label) => ({ label, type: 'keyword' })) : []),
        ...(keys ? [] : ['and', 'or'].map((label) => ({ label, type: 'keyword' }))),
        ...(pending ? [{ label: pending, type: 'keyword' }] : []),
        ...(select ? nextClauses[clause ?? 'none'].filter((label) => !(ordered && (label === 'asc' || label === 'desc'))).map((label) => ({ label, type: 'keyword' })) : []),
      ]
      return { from, to, options }
    }
    if (clause === 'limit') return null

    // A property (or not/has/a function/aggregate) goes here.
    const quoted = word.includes('`')
    // The function whose argument starts here (after its '(' or a comma), if any.
    const call = prev?.type === 'open' || prev?.type === 'comma' ? enclosingCall(before) : undefined
    // having and order by read aggregates (and order by the group keys).
    const atAggregate =
      (select && !call && (prev?.text.toLowerCase() === 'select' || (prev?.type === 'comma' && !clause) || clause === 'having' || clause === 'order by')) ||
      slot === 'aggregate'
    // having tests aggregates only (outside an aggregate's argument): no properties, first() or last() (not always
    // numbers); not where a condition starts.
    const havingOnly = select && !call && clause === 'having'
    // An aggregate, a group by key or a function's argument is a value: no conditions, and no now() (it only compares
    // with @Timestamp). has() takes a property only.
    const atGroupKey =
      (select && !call && (clause === 'group by' || clause === 'order by') && (prev?.text.toLowerCase() === 'by' || prev?.type === 'comma')) || slot === 'key'
    // A stage's value (an eval's, a sort or fields one, parse's text, lookup's): not a condition.
    const atValue = slot === 'value' || slot === 'key'
    // An if's then and else branches are values too.
    const atBranch = !!prev && /^(then|else)$/i.test(prev.text) && keywords.has(before.length - 1)
    // After a comparison or arithmetic operator (a = b, a + b): a value; now() only compared with @Timestamp.
    const atOperand = prev?.type === 'operator' || (prev?.type === 'star' && isOperand(subject?.type ?? null))
    const nowHere = atOperand && comparison.has(prev.text) && subject?.text.toLowerCase() === '@timestamp'
    const conditions = !atAggregate && !atGroupKey && !atValue && !call && !atBranch && !atOperand
    // has() takes a property, typeof() an attribute: no functions or if.
    const values = call !== 'has' && call !== 'typeof'
    // @Timestamp and @Id only compare with their literals: not in an expression, a branch, a text function or group by.
    // A comparison whose left side is a string can be with @Timestamp or @Id the other way round ('...' < @Timestamp).
    const left = atOperand ? leftOperand(before) : []
    // After then/else the comparison is with the whole if (if c then 'a' else 'b' < x), not with the string or now().
    const inIf = /^(then|else)$/i.test(before.at(-2 - left.length)?.text ?? '')
    const afterString = comparison.has(prev?.text ?? '') && left.length === 1 && left[0].type === 'string' && !inIf
    const timeOrId = !atBranch && (!atOperand || afterString) && (!atGroupKey || stage === 'sort' || stage === 'fields') && !(call && textFunctions.has(call))
    // now() ... <op>: only @Timestamp after a comparison, only a duration after + or -.
    if (atOperand && !inIf && left.some((t, k) => t.type === 'name' && t.text.toLowerCase() === 'now' && left[k + 1]?.text === '(')) {
      return comparison.has(prev.text) && names.includes('Timestamp')
        ? { from, to, options: [{ label: '@Timestamp', type: 'constant' }] }
        : null
    }
    // hour_of_day() and day_of_week() take @Timestamp only.
    const timestampOnly = call === 'hour_of_day' || call === 'day_of_week'
    if (timestampOnly) {
      return names.includes('Timestamp') ? { from, to, options: [{ label: '@Timestamp', type: 'constant' }] } : null
    }
    // @Timestamp compares with a date string or now() only, @Id with a UUID string only.
    if (atOperand && subject?.type === 'builtin' && /^@(timestamp|id)$/i.test(subject.text)) {
      return nowHere ? { from, to, options: [{ label: 'now', apply: 'now()', type: 'function', detail: '() - 1h' }] } : null
    }
    // typeof() takes an attribute: built-ins and resource attributes have fixed types. A piped query's fields and columns
    // are offered too: those of an attribute's value are taken (Neon r3), the server says which aren't.
    const attributesOnly = call === 'typeof'
    const havingCondition = havingOnly && !atOperand && !atBranch
    // After a stats stage, only its columns (and the fields made of them) can be named.
    const columnsOnly = !!piped?.columnsOnly && !atAggregate
    const events = !havingOnly && !columnsOnly
    const options: Completion[] = [
      ...(havingCondition ? [{ label: 'not', type: 'keyword' }] : []),
      ...(piped?.fields ?? []),
      ...(events ? names : [])
        .filter((name) => !attributesOnly && (timeOrId || (name !== 'Timestamp' && name !== 'Id')))
        .map((name) => ({ label: `@${name}`, type: 'constant' })),
      ...(events ? (computed() ?? []) : [])
        .filter((field) => !attributesOnly || field.attribute)
        .map(({ name }) => ({ label: `$${name}`, type: 'variable', detail: 'computed' })),
      ...(events ? (data?.attributes ?? []) : []).flatMap(({ path, values }) => {
        const apply = propertyName({ path })
        return apply ? [{ label: quoted ? apply : path.join('.'), apply, type: 'property', detail: sample(values) }] : []
      }),
      ...(attributesOnly || !events ? [] : (data?.resource ?? [])).flatMap(({ key, values }) => {
        const apply = propertyName({ resource: key })
        return apply ? [{ label: quoted ? apply : `@Resource.${key}`, apply, type: 'property', detail: sample(values) }] : []
      }),
      ...(conditions
        ? [
            { label: 'not', type: 'keyword' },
            { label: 'has', apply: 'has(', type: 'function', detail: '(property)' },
          ]
        : []),
      ...valueFunctions
        .filter(([label]) => values && (conditions || (label === 'now' ? nowHere : !conditionFunctions.has(label))))
        .map(([label, detail]) => ({ label, apply: label === 'now' ? 'now()' : `${label}(`, type: 'function', detail })),
      ...(values ? [{ label: 'if', apply: 'if ', type: 'keyword', detail: '... then ... else ...' }] : []),
      ...(atAggregate ? aggregates.filter((label) => !havingOnly || (label !== 'first(' && label !== 'last(')).map((label) => ({ label, type: 'function' })) : []),
      // time(w) after by: of @Timestamp in a select or a first stats; of the time column of the stats before in a later one,
      // w a whole number of its buckets (the column itself, when named time(w), is among the fields already).
      ...(prev?.text.toLowerCase() === 'by' ? (select ? ['time(5m)'] : stage === 'stats' ? piped!.buckets : []) : [])
        .filter((label) => !piped?.fields.some((field) => field.label === label))
        .map((label) => ({ label, type: 'function' })),
    ]
    return { from, to, options }
  }
}

/**
 * The tokens of the operand left of the operator that ends `tokens` (`now() - 7d` in `x and now() - 7d <`): back to the
 * enclosing '(' or '[', a comma, another comparison, or a joining keyword.
 */
function leftOperand(tokens: Token[]): Token[] {
  let depth = 0
  let i = tokens.length - 2
  for (; i >= 0; i--) {
    const token = tokens[i]
    if (token.type === 'close') depth++
    else if (token.type === 'open') {
      if (depth === 0) break
      depth--
    } else if (depth === 0) {
      if (token.type === 'comma' || (token.type === 'operator' && comparison.has(token.text))) break
      // and / or / not are keyword tokens; the other words are names.
      if (token.type === 'keyword' || (token.type === 'name' && /^(if|then|else|where|by|select)$/i.test(token.text))) break
    }
  }
  return tokens.slice(i + 1, -1)
}

/**
 * A piped query's stage at the cursor (undefined right after |), its tokens after its keyword, what it can name, and the
 * time(...) keys a stats there can take; joined: in a join's query (which has no lookup or join of its own).
 */
type PipelineAt = { stage: string | undefined; tokens: Token[]; fields: Completion[]; columnsOnly: boolean; buckets: string[]; joined?: boolean }

/**
 * The stage of a piped query `tokens` (before the cursor) end in; undefined for a query without |. In a join's open
 * parentheses, the joined query's: its filter (as a where) or its own stage, naming none of the query's fields.
 */
function pipelineAt(tokens: Token[]): PipelineAt | undefined {
  const open = openJoin(tokens)
  if (open !== undefined) {
    const inner = tokens.slice(open + 1)
    return { ...(pipelineAt(inner) ?? { stage: 'where', tokens: inner, fields: [], columnsOnly: false, buckets: ['time(5m)'] }), joined: true }
  }
  const pipes = pipesOf(tokens)
  const last = pipes.at(-1)
  if (last === undefined) return undefined
  const keyword = tokens[last + 1]
  if (!keyword) return { stage: undefined, tokens: [], fields: [], columnsOnly: false, buckets: [] }
  // The fields the stages before give (an eval's earlier ones too); a stats stage's rows have only its columns.
  const fields = new Map<string, string>()
  let columnsOnly = false
  // The time key of the last stats before, if any (null: that stats has none).
  let time: StatsTime | null | undefined
  pipes.forEach((pipe, k) => {
    const name = stageName(tokens[pipe + 1])
    const current = k === pipes.length - 1
    if (current && name !== 'eval') return
    const stage = tokens.slice(pipe + 2, pipes[k + 1] ?? tokens.length)
    if (name === 'stats') {
      fields.clear()
      columnsOnly = true
      time = statsTime(stage, time ?? undefined) ?? null
    }
    let given = stageFields(name, stage)
    if (time && name !== 'stats') renameTime(name, stage, time.names)
    // In the eval being written, the field being defined isn't in scope in its own definition (an earlier one of its name is).
    const [defined, equals] = current ? (stageParts(name, stage).at(-1)?.tokens ?? []) : []
    if (defined?.type === 'name' && equals?.text === '=') given = given.slice(0, -1)
    for (const [label, detail] of given) fields.set(label, detail)
  })
  return {
    stage: stageName(keyword),
    tokens: tokens.slice(last + 2),
    fields: [...fields].map(([label, detail]) => ({ label, type: 'variable', detail })),
    columnsOnly,
    // A first stats buckets @Timestamp at any width; a later one the time column of the stats before, at a whole number
    // of its buckets (that width, and the next of 1s, 1m, 1h, 1d or 7d that is one), and needs one (#410).
    buckets: time === undefined ? ['time(5m)'] : time ? laterBuckets(time.width).map((w) => `time(${formatWidth(w)})`) : [],
  }
}

/** Where the query's own | are: outside parentheses (a joined query's are its own). */
function pipesOf(tokens: Token[]): number[] {
  let depth = 0
  return tokens.flatMap((t, i) => {
    if (t.type === 'open') depth++
    else if (t.type === 'close') depth = Math.max(0, depth - 1)
    return t.type === 'pipe' && depth === 0 ? [i] : []
  })
}

/** The '(' of the join whose query `tokens` end in (still open), innermost; undefined outside one. */
function openJoin(tokens: Token[]): number | undefined {
  const open: number[] = []
  tokens.forEach((t, i) => {
    if (t.type === 'open') open.push(i)
    else if (t.type === 'close') open.pop()
  })
  return open.findLast((i) => opensJoin(tokens, i))
}

/** Whether the token at `i` is the '(' of a join's query: `| join (` or `| join left|inner (`. */
function opensJoin(tokens: Token[], i: number): boolean {
  if (tokens[i]?.text !== '(') return false
  let j = i - 1
  if (tokens[j]?.type === 'name' && /^(left|inner)$/i.test(tokens[j].text)) j--
  return tokens[j]?.type === 'name' && tokens[j].text.toLowerCase() === 'join' && tokens[j - 1]?.type === 'pipe'
}

/** A join stage's query (its tokens inside the parentheses) and what follows it; undefined before its '(' or while it's open. */
function joinedQuery(stage: Token[]): { tokens: Token[]; rest: Token[] } | undefined {
  const open = stage[0]?.type === 'name' && /^(left|inner)$/i.test(stage[0].text) ? 1 : 0
  if (stage[open]?.text !== '(') return undefined
  let depth = 0
  const close = stage.findIndex((t, i) => i >= open && (depth += t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0) === 0)
  return close < 0 ? undefined : { tokens: stage.slice(open + 1, close), rest: stage.slice(close + 1) }
}

/**
 * A joined query's columns (its fields after its last stage), and of those its last stats' keys: each column's name → the
 * key it holds (its name in that stats), so two names of one key are one key (Sol r2), through eval and fields (Sol r3).
 */
function joinedColumns(tokens: Token[]): { columns: string[]; keys: Map<string, string>; times: Set<string> } {
  let columns: string[] = []
  // Every name of a key so far (an eval's too), whether a column or not.
  let aliases = new Map<string, string>()
  // The keys that are times (time(1h), @Timestamp, a time column of an earlier stats), by their names in that stats:
  // matched only by a time (Sol r4, Opus r5).
  let times = new Set<string>()
  // Every name of a time so far (a time key's, an eval's or fields' name for one): what makes a later key a time.
  let timeNames = new Set<string>()
  const keyOfName = (text: string) => [...aliases].find(([label]) => sameName(label, text))?.[1]
  const isTime = (written: Token[]) => {
    const part = unwrapped(written)
    return isTimeKey(part) || (part.length === 1 && [...timeNames].some((label) => sameName(label, part[0].text)))
  }
  const forget = (names: Set<string> | Map<string, string>, defined: string) => {
    for (const label of [...names.keys()]) if (sameName(label, defined)) names.delete(label)
  }
  const pipes = pipesOf(tokens)
  pipes.forEach((pipe, k) => {
    const name = stageName(tokens[pipe + 1])
    const stage = tokens.slice(pipe + 2, pipes[k + 1] ?? tokens.length)
    if (name === 'stats') {
      columns = []
      const keyed = stageParts(name, stage).filter((part) => part.keys)
      aliases = new Map(keyed.flatMap(keyName).map((key) => [key, key]))
      times = new Set(keyed.filter((part) => isTime(part.tokens)).flatMap(keyName))
      timeNames = new Set(times)
    }
    if (name === 'eval') {
      // name = <a key's name>: another name of it; a name given anything else is no longer one. The value is read
      // before the name is given (eval svc = svc keeps svc the key: Sol r4).
      for (const { tokens: [defined, equals, ...value] } of stageParts(name, stage)) {
        if (defined?.type !== 'name' || equals?.text !== '=') continue
        const key = keyOfName(joined(unwrapped(value)))
        const time = isTime(value)
        forget(aliases, defined.text)
        forget(timeNames, defined.text)
        if (key !== undefined) aliases.set(defined.text, key)
        if (time) timeNames.add(defined.text)
      }
    }
    if (name === 'parse') {
      // parse's names are new fields: a key's name it gives is no longer the key's (Sol r4).
      for (const [defined] of stageFields(name, stage)) {
        forget(aliases, defined)
        forget(timeNames, defined)
      }
    }
    if (name === 'fields') {
      // Its columns are the rows' now: each named by its as name, or as written; a key under another name is still one (Sol r1).
      const parts = stageParts(name, stage).map((part) => ({ written: joined(unwrapped(part.tokens)), name: part.name?.text, time: isTime(part.tokens) }))
      columns = parts.map((part) => part.name ?? part.written)
      aliases = new Map(parts.flatMap((part) => {
        const key = keyOfName(part.written)
        return key === undefined ? [] : [[part.name ?? part.written, key] as const]
      }))
      timeNames = new Set(parts.filter((part) => part.time).map((part) => part.name ?? part.written))
      return
    }
    columns = [...new Set([...columns, ...stageFields(name, stage).map(([label]) => label)])]
  })
  return { columns, keys: new Map([...aliases].filter(([label]) => columns.some((column) => sameName(column, label)))), times }
}

/** Whether a stats key, as its tokens, is a time: time(...) or @Timestamp. */
function isTimeKey(part: Token[]): boolean {
  return (part.length === 1 && part[0].type === 'builtin' && part[0].text.toLowerCase() === '@timestamp') || (part.length > 1 && isNamedKey(part))
}

/**
 * Whether two names, as written, are one: a name quoted with backticks is the name (`svc` is svc), a built-in's is in
 * any case (@service is @Service), and a quoted attribute named like a built-in (`@Service`) isn't the built-in (Sol r4).
 */
function sameName(a: string, b: string): boolean {
  const bare = (text: string) => {
    // Only the built-in's own name is in any case: a path after it (@Resource.`a`) is as written (Opus r5).
    if (!/^`(?:[^`]|``)*`$/.test(text)) return text.startsWith('@') ? text.replace(/^@[^.]*/, (builtin) => builtin.toLowerCase()) : text
    const name = text.slice(1, -1).replaceAll('``', '`')
    return name.startsWith('@') ? `\`${name}` : name
  }
  return bare(a) === bare(b)
}

/** A join's on, split at the commas outside parentheses: each key [= value]; [] without on. */
function joinOn(rest: Token[]): Token[][] {
  const [on, ...matched] = rest
  if (on?.type !== 'name' || on.text.toLowerCase() !== 'on') return []
  const parts: Token[][] = [[]]
  let depth = 0
  for (const t of matched) {
    depth += t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0
    if (t.type === 'comma' && depth === 0) parts.push([])
    else parts.at(-1)!.push(t)
  }
  return parts
}

/** A stats key's name after stats, if it has one: its as name, or a property or time(...) as written. */
function keyName({ tokens: written, name }: StagePart): string[] {
  const part = unwrapped(written)
  return name ? [name.text] : part.length > 0 && isNamedKey(part) ? [joined(part)] : []
}

/**
 * A stats stage's time key: its buckets' width in seconds, and the names (as columnName gives them) that are its column
 * as the stages after it go: its as name, fields made of it (eval u = t, fields t as u), none once a field takes it.
 */
type StatsTime = { width: number; names: Set<string> }

/** A field's or column's name as the server compares them: by its keys (`` `a.b` `` is one, a.b two). */
const columnName = (text: string) => JSON.stringify(pathKeys(text))

/** The name of a time(w) column without as, which only time(w) as a value names (never a written name: those start with [). */
const bucketColumn = (width: number) => `time(${formatWidth(width)})`

/** Whether a value's tokens are one of `names` (in parentheses or not): a name, or after stats time(w) for its column. */
const namesOne = (value: Token[], names: Set<string>) => {
  const part = unwrapped(value)
  const bucket = bucketWidth(part)
  if (bucket !== undefined) return names.has(bucketColumn(bucket))
  return part.length === 1 && part[0].type === 'name' && names.has(columnName(part[0].text))
}

/**
 * The time key of a stats stage, from its tokens after its keyword, as the server's parser finds it: a time(w) key, or (in a
 * later stats) a key that is the time column of the stats `before`, whose buckets it keeps.
 */
function statsTime(tokens: Token[], before: StatsTime | undefined): StatsTime | undefined {
  for (const { tokens: written, name, keys } of stageParts('stats', tokens)) {
    if (!keys) continue
    const part = unwrapped(written)
    const bucket = bucketWidth(part)
    const kept = !!before && namesOne(part, before.names)
    const width = bucket ?? (kept ? before!.width : undefined)
    if (width === undefined) continue
    // Named by its as name, else by its text: a kept column's name; a time(w) key's, time(1h), which no name can be
    // written as (`time(1h)` is a field of that name), and a later stage's time(1h) value names (eval u = time(1h)).
    const column = name ? columnName(name.text) : bucket === undefined ? columnName(part[0].text) : bucketColumn(bucket)
    return { width, names: new Set([column]) }
  }
  return undefined
}

/**
 * The names that are the time column after a stage that isn't stats: a field of its own takes a name, unless it is the
 * time column again (eval u = t, fields t as u), as the server's Define binds it.
 */
function renameTime(stage: string, tokens: Token[], names: Set<string>) {
  for (const { tokens: written, name } of stageParts(stage, tokens)) {
    const [field, equals, ...value] = written
    const defined = stage === 'eval' ? (field?.type === 'name' && equals?.text === '=' ? { name: field, value } : undefined) : stage === 'fields' && name ? { name, value: written } : undefined
    if (defined) {
      if (namesOne(defined.value, names)) names.add(columnName(defined.name.text))
      else names.delete(columnName(defined.name.text))
    }
  }
  // parse's names are fields of their own.
  if (stage === 'parse') for (const [label] of stageFields(stage, tokens)) names.delete(columnName(label))
}

const units: Record<string, number> = { s: 1, m: 60, h: 3600, d: 86400 }

/** The width in seconds of a time(w) key's tokens (a whole number and a unit, 1s to 366d, as the server's lexer reads it). */
function bucketWidth(part: Token[]): number | undefined {
  const [time, open, width, close] = part
  if (part.length !== 4 || time.type !== 'name' || time.text.toLowerCase() !== 'time' || open.text !== '(' || close.text !== ')') return undefined
  const match = width.type === 'number' ? /^(\d+)([smhd])$/.exec(width.text) : null
  const seconds = match ? Number(match[1]) * units[match[2]] : 0
  return seconds >= 1 && seconds <= 366 * 86400 ? seconds : undefined
}

/** A bucket width as the server writes it: in the largest of d, h, m and s it is a whole number of. */
function formatWidth(seconds: number): string {
  const [unit, size] = Object.entries(units).reverse().find(([, size]) => seconds % size === 0)!
  return `${seconds / size}${unit}`
}

/** The widths a later stats's time(w) can be offered at: the width before, then the next round one that is a whole number of it. */
function laterBuckets(width: number): number[] {
  const next = [1, 60, 3600, 86400, 7 * 86400].find((w) => w > width && w % width === 0)
  return next === undefined ? [width] : [width, next]
}

/** A stage's keyword, lower case ('' for anything else: a quoted name is never one). */
const stageName = (token: Token | undefined) => (token?.type === 'name' && stageNames.has(token.text.toLowerCase()) ? token.text.toLowerCase() : '')

/**
 * A stage's parts: its comma-separated items (stats': its aggregates, then after by its keys; parse's: one), each with
 * whether it has as, and the name after it.
 */
function stageParts(stage: string, tokens: Token[]): StagePart[] {
  const parts: StagePart[] = [{ tokens: [], as: false, keys: false }]
  let depth = 0
  tokens.forEach((t, i) => {
    const part = parts.at(-1)!
    const word = t.type === 'name' ? t.text.toLowerCase() : ''
    // A contextual word after a value of its part (not as the name after as, nor a field called as right after by or a comma).
    const afterValue = i > 0 && isOperand(tokens[i - 1].type) && !(part.as && part.name === undefined) && (part.tokens.length > 0 || part.as)
    const close = t.type === 'close' && depth > 0
    if (depth > 0 || t.type === 'open') {
      depth += t.type === 'open' ? 1 : close ? -1 : 0
      part.tokens.push(t)
    } else if (part.as && part.name === undefined) {
      part.name = t
    } else if (t.type === 'comma' && stage !== 'parse') {
      parts.push({ tokens: [], as: false, keys: part.keys })
    } else if (stage === 'stats' && word === 'by' && afterValue && !part.keys) {
      parts.push({ tokens: [], as: false, keys: true })
    } else if (part.as) {
      // parse's names after the first: fields of their own, not part of the text.
    } else if (word === 'as' && afterValue && (stage === 'parse' || stage === 'stats' || stage === 'fields')) {
      part.as = true
    } else {
      part.tokens.push(t)
    }
  })
  return parts
}

type StagePart = { tokens: Token[]; as: boolean; name?: Token; keys: boolean }

/** The fields (or, of stats, columns) a stage gives, as named after it, with what each is. */
function stageFields(stage: string, tokens: Token[]): [label: string, detail: string][] {
  switch (stage) {
    case 'eval':
      return stageParts(stage, tokens).flatMap(({ tokens: [name, equals] }) =>
        name?.type === 'name' && equals?.text === '=' ? [[name.text, 'field'] as [string, string]] : [],
      )
    case 'parse': {
      // parse <text> '<regex>' as a, b: the names after as.
      const as = tokens.findIndex((t, i) => t.type === 'name' && t.text.toLowerCase() === 'as' && tokens[i - 1]?.type === 'string')
      return as < 0 ? [] : tokens.slice(as + 1).flatMap((t) => (t.type === 'name' ? [[t.text, 'field'] as [string, string]] : []))
    }
    case 'stats':
      // A key that is an expression (Bytes / 1024) has no name but its as name: only a property or time() is named as written.
      return stageParts(stage, tokens).flatMap(({ tokens: written, name, keys }) => {
        // A key in parentheses is named without them: by (Http.Status) gives Http.Status.
        const part = keys ? unwrapped(written) : written
        // A time(w) key is named with its width as the server writes it (time(60m) is time(1h)).
        const bucket = keys && !name ? bucketWidth(part) : undefined
        return name
          ? [[name.text, 'column']]
          : bucket !== undefined
            ? [[`time(${formatWidth(bucket)})`, 'column'] as [string, string]]
          : part.length > 0 && (!keys || isNamedKey(part))
            ? [[joined(part), 'column'] as [string, string]]
            : []
      })
    case 'fields':
      return stageParts(stage, tokens).flatMap(({ name }) => (name ? [[name.text, 'field'] as [string, string]] : []))
    case 'join': {
      // The joined query's columns but those on matches (another name of a key is a field: Sol r2). Only a plain name
      // can be a field's: the server leaves out a matched key's other names that aren't (@Service: Opus r4) and refuses
      // any other column without one (max(Elapsed) needs as: Sol r4).
      const query = joinedQuery(tokens)
      if (!query) return []
      const { columns } = joinedColumns(query.tokens)
      const matched = joinOn(query.rest).map((part) => joined(unwrapped(keyOf(part))))
      const plain = (label: string) => /^(?:[\p{L}_][\p{L}\p{N}_]*|`(?:[^`]|``)*`)$/u.test(label)
      return columns.filter((label) => plain(label) && !matched.some((key) => sameName(label, key))).map((label) => [label, 'field'] as [string, string])
    }
    default:
      return []
  }
}

/** The tokens without the parentheses around them all: (Http.Status) is Http.Status, (a) + (b) stays as it is. */
function unwrapped(written: Token[]): Token[] {
  let part = written
  while (part.length > 2 && part[0].type === 'open' && closesAtEnd(part)) part = part.slice(1, -1)
  return part
}

/** Whether a stats key, as its tokens, can be named after stats as written: a property, or time(...). */
function isNamedKey(part: Token[]): boolean {
  const [first, second] = part
  if (part.length === 1) return first.type === 'name' || first.type === 'builtin'
  // time(...) as a whole: its parenthesis closes at the end (not time(5m) + (1)).
  return first.type === 'name' && first.text.toLowerCase() === 'time' && second?.type === 'open' && closesAtEnd(part.slice(1))
}

/** Whether the parenthesis the tokens start with closes at their last token. */
function closesAtEnd(part: Token[]): boolean {
  let depth = 0
  return part.findIndex((t) => (depth += t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0) === 0) === part.length - 1
}

/**
 * A stats column's name as the server writes it, from its tokens: a space after a comma, around words and binary
 * operators, none inside parentheses (`count( * )` is `count(*)`, `percentile(a,95)` is `percentile(a, 95)`).
 */
function joined(part: Token[]): string {
  const binary = (i: number) => {
    const t = part[i]
    return (t.type === 'operator' || t.type === 'star') && i > 0 && isOperand(part[i - 1].type)
  }
  return part.reduce((text, t, i) => {
    const before = part[i - 1]
    const words = before && isOperand(before.type) && before.type !== 'close' && isOperand(t.type) && t.type !== 'close'
    const space = before && (before.type === 'comma' || words || binary(i) || binary(i - 1))
    return text + (space ? ' ' : '') + t.text
  }, '')
}

/**
 * What goes at the cursor in a piped query's stage, from its tokens after its keyword: nothing to offer ('none': a name of
 * its own, lookup's table or columns, limit's number), the keywords that may follow a value (`as`, `by`, `asc`, ...),
 * an aggregate, a key or value (stats', sort's, fields', an eval's, parse's text, lookup's value; never a condition), a time
 * (a join's time key's value), or undefined where the usual rules apply (a where's condition, inside a value).
 */
function stageSlot(stage: string, tokens: Token[], text: string): 'none' | 'aggregate' | 'key' | 'value' | 'time' | readonly string[] | undefined {
  if (stage === 'where') return undefined
  if (stage === 'limit' || !stageNames.has(stage)) return 'none'
  if (stage === 'lookup') {
    // lookup <table> on <column> = <value>
    if (tokens.length < 4) return tokens.length === 1 ? ['on'] : 'none'
    if (tokens.length === 4) return 'value'
  }
  if (stage === 'join') return joinSlot(tokens, text)
  const parts = stageParts(stage, tokens)
  const part = parts.at(-1)!
  const prev = tokens.at(-1)
  // After as: its name (parse's names), then (stats) by.
  if (part.as) return stage === 'parse' || part.name === undefined ? 'none' : stage === 'stats' && !part.keys ? ['by'] : []
  const { keywords, pending } = conditionalKeywords(text, part.tokens)
  const open = part.tokens.reduce((depth, t) => depth + (t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0), 0) > 0
  const afterValue = !!prev && part.tokens.length > 0 && isOperand(prev.type) && !keywords.has(part.tokens.length - 1) && !pending && !open
  switch (stage) {
    case 'eval':
      // <name> = <value>, ...
      if (part.tokens.length < 2) return 'none'
      if (part.tokens.length === 2) return part.tokens[1].text === '=' ? 'value' : 'none'
      return afterValue ? [] : undefined
    case 'parse':
      if (part.tokens.length === 0) return 'value'
      if (prev?.type === 'string' && !open) return ['as']
      return afterValue ? 'none' : undefined
    case 'stats':
      if (part.tokens.length === 0) return part.keys ? 'key' : 'aggregate'
      return afterValue ? ['as', ...(part.keys ? [] : ['by'])] : undefined
    case 'sort':
      if (part.tokens.length === 0) return 'key'
      return afterValue ? (/^(asc|desc)$/i.test(prev.text) ? [] : ['asc', 'desc']) : undefined
    case 'fields':
      if (part.tokens.length === 0) return 'key'
      return afterValue ? ['as'] : undefined
    default: {
      // lookup's value, then ci once: after a value, not as the value (a field called ci) nor an if's keyword.
      const before = part.tokens.length - 2
      const ci = /^ci$/i.test(prev?.text ?? '') && before > 3 && isOperand(part.tokens[before].type) && !keywords.has(before)
      return afterValue ? (ci ? [] : ['ci']) : undefined
    }
  }
}

/**
 * What goes at the cursor in a join stage (its query's parentheses closed, see pipelineAt): left or inner before its
 * query, on after it, then the joined query's keys not yet matched, and after a key's = its value (the query's own).
 */
function joinSlot(tokens: Token[], text: string): ReturnType<typeof stageSlot> {
  const query = joinedQuery(tokens)
  if (!query) return tokens.length === 0 ? ['left', 'inner'] : 'none'
  const { keys, times } = joinedColumns(query.tokens)
  // The key an on part matches, by any of its names.
  const keyMatched = (part: Token[]) => [...keys].find(([label]) => sameName(label, joined(unwrapped(keyOf(part)))))?.[1]
  // on only when its last stats has keys (without, its one row joins every row: Sol r2).
  if (query.rest.length === 0) return keys.size > 0 ? ['on'] : []
  const parts = joinOn(query.rest)
  if (parts.length === 0) return 'none'
  const part = parts.at(-1)!
  if (part.length === 0) {
    // The keys not yet matched, by any of their names.
    const used = new Set(parts.slice(0, -1).map(keyMatched))
    return [...keys].filter(([, key]) => !used.has(key)).map(([label]) => label)
  }
  const equals = keyOf(part).length
  if (equals === part.length) return []
  const value = part.slice(equals + 1)
  if (value.length === 0) return times.has(keyMatched(part) ?? '') ? 'time' : 'value'
  const { keywords, pending } = conditionalKeywords(text, value)
  const prev = value.at(-1)!
  const open = value.reduce((d, t) => d + (t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0), 0) > 0
  return isOperand(prev.type) && !keywords.has(value.length - 1) && !pending && !open ? [] : undefined
}

/** A join key's tokens before its = (all of them without one). */
function keyOf(part: Token[]): Token[] {
  let depth = 0
  const equals = part.findIndex((t) => (depth += t.type === 'open' ? 1 : t.type === 'close' ? -1 : 0) === 0 && t.type === 'operator' && t.text === '=')
  return equals < 0 ? part : part.slice(0, equals)
}

/** The (lower-case) name of the function call whose parentheses are open at the end of `tokens`, if any. */
function enclosingCall(tokens: Token[]): string | undefined {
  let depth = 0
  for (let i = tokens.length - 1; i >= 0; i--) {
    if (tokens[i].type === 'close') depth++
    else if (tokens[i].type === 'open' && depth-- === 0) {
      const name = tokens[i - 1]?.type === 'name' ? tokens[i - 1].text.toLowerCase() : undefined
      return name && functions.has(name) ? name : undefined
    }
  }
  return undefined
}

/** The property of the `in [...]` list being written at the end of `tokens` (after `[` or a comma), if any. */
function listSubject(tokens: Token[]): Token | undefined {
  let i = tokens.length - 1
  if (tokens[i]?.type !== 'comma' && tokens[i]?.text !== '[' && tokens[i]?.text !== '-') return undefined
  while (i >= 0 && tokens[i].text !== '[') {
    const type = tokens[i].type
    if (type !== 'comma' && type !== 'string' && type !== 'number' && type !== 'atom' && !(type === 'operator' && tokens[i].text === '-')) return undefined
    i--
  }
  const op = tokens[i - 1]
  if (op?.type !== 'name' || op.text.toLowerCase() !== 'in') return undefined
  const subject = tokens[i - 2]?.type === 'keyword' && tokens[i - 2].text.toLowerCase() === 'not' ? tokens[i - 3] : tokens[i - 2]
  return subject && (subject.type === 'name' || subject.type === 'builtin') ? subject : undefined
}

function sample(values: readonly unknown[]): string | undefined {
  const first = values[0]
  return first === undefined ? undefined : typeof first === 'string' ? first : JSON.stringify(first)
}

function valuesFor(property: Token, data: PropertyCatalog | undefined): Completion[] {
  let values: readonly unknown[] = []
  if (property.type === 'builtin') {
    const name = property.text.slice(1)
    const resource = /^resource\./i.exec(name)
    if (/^level$/i.test(name)) values = logLevels
    else if (/^status$/i.test(name)) values = spanStatuses
    else if (/^kind$/i.test(name)) values = spanKinds
    else if (resource) values = data?.resource.find((r) => r.key === pathKeys(name.slice(resource[0].length)).join('.'))?.values ?? []
  } else {
    const keys = pathKeys(property.text)
    values = data?.attributes.find((a) => a.path.length === keys.length && a.path.every((k, i) => k === keys[i]))?.values ?? []
  }
  return values.flatMap((value) => {
    const label = literal(value)
    return label === null ? [] : [{ label, type: typeof value === 'string' ? 'text' : 'constant' }]
  })
}
