import { CompletionContext } from '@codemirror/autocomplete'
import { EditorState } from '@codemirror/state'
import { describe, expect, it } from 'vitest'
import type { PropertyCatalog } from '@/lib/api'
import { pathKeys, spanBuiltIns, tokenize, tqlCompletions } from '@/lib/tql'

const catalog: PropertyCatalog = {
  sampled: 3,
  attributes: [
    { path: ['http.method'], values: ['GET', 'POST'] },
    { path: ['Customer', 'Tier'], values: ['gold'] },
    { path: ['Elapsed'], values: [1.5, 20] },
    { path: ['Retry'], values: [true] },
    { path: ['not'], values: [] },
    { path: ['it`s'], values: ["O'Brien"] },
  ],
  resource: [{ key: 'service.version', values: ['1.2.3'] }],
}

/** Completions at `cursor` (`|`, or `‸` in a piped query) in `text`. */
function complete(text: string, explicit = false, cursor = '|') {
  const pos = text.indexOf(cursor)
  const doc = text.replace(cursor, '')
  const result = tqlCompletions(() => catalog)(new CompletionContext(EditorState.create({ doc }), pos, explicit))
  return result && { from: result.from, to: result.to, options: result.options.map((o) => ({ label: o.label, apply: o.apply ?? o.label })) }
}

const labels = (text: string, explicit = false, cursor = '|') => complete(text, explicit, cursor)?.options.map((o) => o.label) ?? []

/** Completions asked for (Ctrl+Space) at `‸` in a piped query. */
const piped = (text: string, explicit = true) => labels(text, explicit, '‸')

describe('tokenize', () => {
  it.each([
    ["`http.method` = 'GET'", ['name:`http.method`', 'operator:=', "string:'GET'"]],
    ['Customer.`a``b`.c != 1.5e3', ['name:Customer.`a``b`.c', 'operator:!=', 'number:1.5e3']],
    ["@Resource.`k8s pod` like 'x''y", ['builtin:@Resource.`k8s pod`', 'name:like', "string:'x''y"]],
    ['not (a <> null) OR b', ['keyword:not', 'open:(', 'name:a', 'operator:<>', 'atom:null', 'close:)', 'keyword:OR', 'name:b']],
    ['`not` and Customer.', ['name:`not`', 'keyword:and', 'name:Customer.']],
    ['select count(*) group by time(5m)', ['name:select', 'name:count', 'open:(', 'star:*', 'close:)', 'name:group', 'name:by', 'name:time', 'open:(', 'number:5m', 'close:)']],
    ['a & `unterminated', ['name:a', 'error:&', 'name:`unterminated']],
    ["a not in ['x', -1]", ['name:a', 'keyword:not', 'name:in', 'open:[', "string:'x'", 'comma:,', 'operator:-', 'number:1', 'close:]']],
    ['Bytes/1024+a%2-b*3', ['name:Bytes', 'operator:/', 'number:1024', 'operator:+', 'name:a', 'operator:%', 'number:2', 'operator:-', 'name:b', 'star:*', 'number:3']],
    ['@Timestamp > now() - 1h', ['builtin:@Timestamp', 'operator:>', 'name:now', 'open:(', 'close:)', 'operator:-', 'number:1h']],
    ["Items[0].Sku = 'a' or Tags[?] != Tags[*]", ['name:Items[0].Sku', 'operator:=', "string:'a'", 'keyword:or', 'name:Tags[?]', 'operator:!=', 'name:Tags[*]']],
    ['Orders[?].Items[*].`a.b`[12] > 1', ['name:Orders[?].Items[*].`a.b`[12]', 'operator:>', 'number:1']],
    ["x in['a'] and `in`[0] = in.y[?]", ['name:x', 'name:in', 'open:[', "string:'a'", 'close:]', 'keyword:and', 'name:`in`[0]', 'operator:=', 'name:in.y[?]']],
    ['Tags [?] Tags[x] Items.[0]', ['name:Tags', 'open:[', 'error:?', 'close:]', 'name:Tags', 'open:[', 'name:x', 'close:]', 'name:Items.', 'open:[', 'number:0', 'close:]']],
    ['length(Tags[?]) > 1', ['name:length', 'open:(', 'name:Tags[?]', 'close:)', 'operator:>', 'number:1']],
    ["$user = 'a' and $KB_2>1", ['builtin:$user', 'operator:=', "string:'a'", 'keyword:and', 'builtin:$KB_2', 'operator:>', 'number:1']],
    ['$ $1 $user.name', ['builtin:$', 'builtin:$', 'number:1', 'builtin:$user', 'error:.', 'name:name']],
    ['@Service = {{service}} and env in {{ env_2 }}', ['builtin:@Service', 'operator:=', 'variable:{{service}}', 'keyword:and', 'name:env', 'name:in', 'variable:{{ env_2 }}']],
    ['a = {{1x}} or {b}', ['name:a', 'operator:=', 'error:{{', 'number:1x', 'error:}', 'error:}', 'keyword:or', 'error:{', 'name:b', 'error:}']],
    // As the server reads them: spaces only (not tabs or line breaks) inside the braces, names up to 64 characters.
    ['a = {{\tv}}', ['name:a', 'operator:=', 'error:{{', 'name:v', 'error:}', 'error:}']],
    [`a = {{${'v'.repeat(64)}}}`, ['name:a', 'operator:=', `variable:{{${'v'.repeat(64)}}}`]],
    [`a = {{${'v'.repeat(65)}}}`, ['name:a', 'operator:=', 'error:{{', `name:${'v'.repeat(65)}`, 'error:}', 'error:}']],
    ["a = 'x|y' | stats count(*)|limit 1", ['name:a', 'operator:=', "string:'x|y'", 'pipe:|', 'name:stats', 'name:count', 'open:(', 'star:*', 'close:)', 'pipe:|', 'name:limit', 'number:1']],
    ['`a|b` || c', ['name:`a|b`', 'pipe:|', 'pipe:|', 'name:c']],
  ])('%s', (text, expected) => {
    expect(tokenize(text).map((t) => `${t.type}:${t.text}`)).toEqual(expected)
  })
})

describe('pathKeys', () => {
  it.each([
    ['Customer.Tier', ['Customer', 'Tier']],
    ['`http.method`', ['http.method']],
    ['a.`b``c`.d', ['a', 'b`c', 'd']],
    ['Customer.', ['Customer', '']],
    ['`unterminated', ['unterminated']],
    ['Items[0].Sku', ['Items', '0', 'Sku']],
    ['Orders[?].Items[*].', ['Orders', '?', 'Items', '*', '']],
    ['Matrix[0][1]', ['Matrix', '0', '1']],
  ])('%s', (text, keys) => {
    expect(pathKeys(text)).toEqual(keys)
  })
})

describe('tqlCompletions', () => {
  it('offers built-ins, quoted property names and resource keys where a property goes', () => {
    const result = complete('htt|')!
    expect(result.from).toBe(0)
    const method = result.options.find((o) => o.label === 'http.method')
    expect(method?.apply).toBe('`http.method`')
    expect(result.options).toContainEqual({ label: 'Customer.Tier', apply: 'Customer.Tier' })
    expect(result.options).toContainEqual({ label: 'not', apply: '`not`' })
    expect(result.options).toContainEqual({ label: 'it`s', apply: '`it``s`' })
    expect(result.options).toContainEqual({ label: '@Resource.service.version', apply: '@Resource.service.version' })
    expect(result.options.map((o) => o.label)).toEqual(expect.arrayContaining(['@Level', '@Message', '@Exception', 'has']))
  })

  it('offers functions where a value goes, opening their parentheses', () => {
    const result = complete('@Timestamp > |', true)!
    expect(result.options).toContainEqual({ label: 'now', apply: 'now()' })
    expect(complete('star|')!.options).toContainEqual({ label: 'starts_with', apply: 'starts_with(' })
    expect(labels('a = 1 and |', true)).toEqual(expect.arrayContaining(['lower', 'length', 'hour_of_day', 'typeof']))
  })

  it('labels options in quoted form once a backtick is typed, so they still match', () => {
    const result = complete("@Level = 'Error' and `http|")!
    expect(result.from).toBe(21)
    expect(result.options).toContainEqual({ label: '`http.method`', apply: '`http.method`' })
  })

  it('completes nested paths from the whole path typed so far', () => {
    expect(complete('Customer.T|')).toMatchObject({ from: 0, options: expect.arrayContaining([{ label: 'Customer.Tier', apply: 'Customer.Tier' }]) })
  })

  it('offers common values after a comparison, as TQL literals', () => {
    expect(labels('`http.method` = |')).toEqual(["'GET'", "'POST'"])
    expect(labels('Elapsed > |')).toEqual(['1.5', '20'])
    expect(labels('Retry != |')).toEqual(['true'])
    expect(labels('`it``s` = |')).toEqual(["'O''Brien'"])
    expect(labels('@Resource.service.version = |')).toEqual(["'1.2.3'"])
    expect(labels('@Resource.`service.version` like |')).toEqual(["'1.2.3'"])
    expect(labels('@level >= |')).toEqual(["'Verbose'", "'Debug'", "'Information'", "'Warning'", "'Error'", "'Fatal'"])
    expect(labels('Unknown = |')).toEqual([])
    expect(labels('Elapsed like |')).toEqual([])
    expect(labels('`http.method` ci_contains |')).toEqual(["'GET'", "'POST'"])
    expect(complete('`http.method` matches |', true)).toBeNull()
    expect(complete('`http.method` search |', true)).toBeNull()
  })

  it('offers values inside an in list, of any type', () => {
    expect(labels('`http.method` in [|')).toEqual(["'GET'", "'POST'"])
    expect(labels("`http.method` not in ['GET', |")).toEqual(["'GET'", "'POST'"])
    expect(labels('Elapsed in [1, -2, null, |')).toEqual(['1.5', '20'])
    expect(labels('@Level IN [|')).toEqual(expect.arrayContaining(["'Error'", "'Fatal'"]))
    expect(labels("`http.method` in ['G|")).toEqual(["'GET'", "'POST'"])
    expect(labels('Elapsed in [(|')).toEqual([])
    expect(labels('Elapsed = [|')).toEqual([])
    expect(labels('Elapsed in [-|', true)).toEqual([])
    expect(labels('Elapsed in [1, -2|', true)).toEqual([])
  })

  it('replaces the whole value being typed, including a closing quote', () => {
    expect(complete("`http.method` = 'G|'")).toMatchObject({ from: 16, to: 19 })
  })

  it('offers operators and joins after an operand', () => {
    expect(labels('Elapsed |', true)).toEqual(['like', 'ci_contains', 'matches', 'search', 'in', 'not in', 'and', 'or'])
    expect(labels("a in ['x'] |", true)).toEqual(['and', 'or'])
    expect(labels("select in ['x'] |", true)).toEqual(['and', 'or'])
    expect(labels("select not in ['x'] |", true)).toEqual(['and', 'or'])
    expect(labels("Elapsed > 5 a|")).toEqual(['and', 'or'])
    expect(labels('select count(*) w|')).toEqual(['and', 'or', 'where', 'group by', 'having', 'order by', 'limit'])
  })

  it('offers the select clauses that may still follow, and aggregates in having and order by', () => {
    expect(labels('select count(*) where a = 1 |', true)).toEqual(['and', 'or', 'group by', 'having', 'order by', 'limit'])
    expect(labels('select count(*) group by a |', true)).toEqual(['having', 'order by', 'limit'])
    expect(labels('select count(*) having count(*) > 1 |', true)).toEqual(['and', 'or', 'order by', 'limit'])
    expect(labels('select count(*) order by count(*) |', true)).toEqual(['asc', 'desc', 'limit'])
    expect(labels('select count(*) order by count(*) desc |', true)).toEqual(['limit'])
    expect(labels('select count(*) order by count(*) limit 5 |', true)).toEqual([])
    expect(labels('select count(*) limit |', true)).toEqual([])
    expect(labels('select count(*) group by @Service having c|')).toEqual(expect.arrayContaining(['count(*)', 'not']))
    expect(labels('select count(*) group by @Service having |', true)).not.toEqual(expect.arrayContaining(['first(']))
    expect(labels('select count(*) group by @Service having |', true)).not.toContain('@Service')
    expect(labels('select count(*) having count(*) > 1 and |', true)).toEqual(expect.arrayContaining(['not', 'sum(']))
    expect(labels('select count(*) having count(*) > |', true)).not.toContain('has')
    expect(labels('select count(*) having sum(|', true)).toContain('@Service')
    expect(labels('select count(*) where limit > 5 and |', true)).toEqual(expect.arrayContaining(['not', '@Service']))
    expect(labels('select count(*) where having = 1 |', true)).toEqual(['and', 'or', 'group by', 'having', 'order by', 'limit'])
    expect(labels('select count(*) group by @Service order by c|')).toEqual(expect.arrayContaining(['count(*)', '@Service']))
    expect(labels('select count(*) group by @Service order by c|')).not.toContain('has')
    expect(labels('select count(*) group by @Service order by @|')).not.toContain('@Timestamp')
    expect(labels('select f|')).toEqual(expect.arrayContaining(['first(']))
  })

  it('offers then and else inside an if, and if where a value goes', () => {
    expect(labels('if Elapsed > 5 |', true)).toEqual(['and', 'or', 'then'])
    expect(labels('if Elapsed > 5 then 1 |', true)).toEqual(['and', 'or', 'else'])
    expect(labels('if Elapsed > 5 then 1 else 0 |', true)).toEqual(['and', 'or'])
    expect(labels('if a = 1 then if b = 2 then 1 else 2 |', true)).toEqual(['and', 'or', 'else'])
    expect(labels('if = 1 |', true)).toEqual(['and', 'or'])
    expect(labels('Elapsed > 5 and i|')).toContain('if')
    expect(labels('if Elapsed > 5 then E|')).toContain('Elapsed')
    expect(labels('Elapsed + |', true)).toContain('Elapsed')
    expect(labels('if -Elapsed > 5 |', true)).toEqual(['and', 'or', 'then'])
    expect(labels('Elapsed > Ela|')).toContain('Elapsed')
    expect(labels('select count(distinct if Elapsed > 5 |', true)).toContain('then')
  })

  it('offers aggregates in select and time buckets in group by', () => {
    expect(labels('select c|')).toEqual(expect.arrayContaining(['count(*)', 'percentile(']))
    expect(labels('select count(*), a|')).toEqual(expect.arrayContaining(['avg(']))
    expect(labels('select count(*) group by t|')).toEqual(expect.arrayContaining(['time(5m)', 'http.method']))
    expect(labels('Elapsed > 5 and c|')).not.toContain('count(*)')
    // An aggregate or a group by key is a value, not a condition.
    expect(labels('select l|')).toEqual(expect.arrayContaining(['lower', 'count(*)']))
    expect(labels('select l|')).not.toContain('starts_with')
    expect(labels('select count(*) group by e|')).not.toContain('ends_with')
    expect(labels('select count(*) group by a, h|')).not.toContain('has')
    expect(labels('select count(*) where s|')).toEqual(expect.arrayContaining(['starts_with', 'has', 'not', 'now']))
    // now() only compares with @Timestamp; a function's argument is a value too.
    expect(labels('select n|')).not.toContain('now')
    expect(labels('select count(*) group by n|')).not.toContain('now')
    expect(labels('lower(s|')).toEqual(expect.arrayContaining(['upper', '@Message']))
    expect(labels('lower(s|')).not.toEqual(expect.arrayContaining(['starts_with']))
    expect(labels('select sum(n|')).not.toContain('now')
    expect(labels('(s|')).toEqual(expect.arrayContaining(['starts_with', 'not']))
    // Every argument, not only the first; has() takes a property only.
    expect(labels('starts_with(Path, s|')).toEqual(expect.arrayContaining(['lower', '@Message']))
    expect(labels('starts_with(Path, s|')).not.toEqual(expect.arrayContaining(['starts_with']))
    expect(labels('index_of(lower(Path), n|')).not.toEqual(expect.arrayContaining(['now']))
    expect(labels('index_of(lower(Path), n|')).not.toEqual(expect.arrayContaining(['has']))
    expect(labels('select percentile(E|')).not.toEqual(expect.arrayContaining(['count(*)']))
    expect(labels('has(l|')).toEqual(expect.arrayContaining(['@Level']))
    expect(labels('has(l|')).not.toEqual(expect.arrayContaining(['lower']))
    expect(labels('has(l|')).not.toEqual(expect.arrayContaining(['if']))
    expect(labels('a in [1, 2] and s|')).toEqual(expect.arrayContaining(['starts_with', 'now']))
    // An if's branches are values; its condition isn't.
    expect(labels('if a = 1 then s|')).toEqual(expect.arrayContaining(['lower', 'if']))
    expect(labels('if a = 1 then s|')).not.toEqual(expect.arrayContaining(['starts_with']))
    expect(labels("lower(if a = 1 then 'x' else n|")).not.toEqual(expect.arrayContaining(['now']))
    expect(labels("lower(if a = 1 then 'x' else n|")).not.toEqual(expect.arrayContaining(['has']))
    expect(labels('lower(if s|')).toEqual(expect.arrayContaining(['starts_with', 'has']))
    // After an operator: a value; now() only compared with @Timestamp.
    expect(labels('Elapsed > E|')).toEqual(expect.arrayContaining(['Elapsed', 'length']))
    expect(labels('Elapsed > n|')).not.toEqual(expect.arrayContaining(['now']))
    expect(labels('lower(a) = s|')).not.toEqual(expect.arrayContaining(['starts_with']))
    expect(labels('Elapsed * s|')).not.toEqual(expect.arrayContaining(['has']))
    expect(labels('@Timestamp > n|')).toEqual(expect.arrayContaining(['now']))
    // @Timestamp and @Id only compare with their literals; hour_of_day() takes @Timestamp only.
    expect(labels('lower(@|')).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels('if a = 1 then @|')).not.toEqual(expect.arrayContaining(['@Id']))
    expect(labels('Elapsed + @|')).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels('a = 1 and @|')).toEqual(expect.arrayContaining(['@Timestamp', '@Id']))
    expect(labels('hour_of_day(@|')).toEqual(['@Timestamp'])
    expect(labels('@Timestamp > n|')).toEqual(['now'])
    expect(labels('@Id = x|')).toEqual([])
    expect(labels('select count(*) group by @|')).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels('select count(*) group by @|')).toEqual(expect.arrayContaining(['@Level']))
    // A string or now() on the left: @Timestamp (and @Id) on the right.
    expect(labels('now() - 7d < @|')).toEqual(['@Timestamp'])
    expect(labels('@Level = 1 and now() <= @|')).toEqual(['@Timestamp'])
    expect(labels('@Timestamp > now() - |', true)).toEqual([])
    expect(labels("'2024-01-01' < @|")).toEqual(expect.arrayContaining(['@Timestamp', '@Id']))
    expect(labels("'x' = @|")).toEqual(expect.arrayContaining(['@Id']))
    expect(labels('Elapsed < @|')).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels('`now` = 1 and Elapsed > E|')).toEqual(expect.arrayContaining(['Elapsed']))
    // An earlier condition's now() or string doesn't count.
    expect(labels('@Timestamp > now() - 1h and Elapsed > @|')).toEqual(expect.arrayContaining(['@Level']))
    expect(labels('@Timestamp > now() - 1h and Elapsed > @|')).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels('@Timestamp > now() - 1h and Elapsed + |', true)).toEqual(expect.arrayContaining(['Elapsed', 'length']))
    expect(labels('@Timestamp > now() - 1h or not Elapsed > E|')).toEqual(expect.arrayContaining(['Elapsed']))
    expect(labels('select count(*) where @Timestamp > now() - 1h and Elapsed > @|')).toEqual(expect.arrayContaining(['@Level']))
    expect(labels("@Level = 'x' and 'y' < @|")).toEqual(expect.arrayContaining(['@Timestamp', '@Id']))
    expect(labels('Elapsed = 1 and now() <= @|')).toEqual(['@Timestamp'])
    expect(labels("if Elapsed > 1 then 'a' else 'b' < @|")).not.toEqual(expect.arrayContaining(['@Timestamp']))
    expect(labels("if Elapsed > 1 then 'a' else 'b' < @|")).toEqual(expect.arrayContaining(['@Level']))
    // typeof() takes an attribute only.
    expect(labels('typeof(E|')).toEqual(expect.arrayContaining(['Elapsed', 'http.method']))
    expect(labels('typeof(E|')).not.toEqual(expect.arrayContaining(['@Level']))
    expect(labels('typeof(E|')).not.toEqual(expect.arrayContaining(['@Resource.service.version']))
    expect(labels('typeof(E|')).not.toEqual(expect.arrayContaining(['lower']))
  })

  it('stays quiet until something is typed, unless asked', () => {
    expect(complete('Elapsed > 5 and |')).toBeNull()
    expect(labels('Elapsed > 5 and |', true)).toContain('@Level')
    expect(complete("@Message = 'x|")).toBeNull()
  })

  it('works before the catalog loads', () => {
    const result = tqlCompletions(() => undefined)(new CompletionContext(EditorState.create({ doc: '@L' }), 2, false))
    expect(result?.options.map((o) => o.label)).toContain('@Level')
  })
})

describe('tqlCompletions with computed fields', () => {
  const withFields = (text: string, explicit = false) => {
    const pos = text.indexOf('|')
    const doc = text.replace('|', '')
    const fields = [
      { name: 'user', attribute: false },
      { name: 'kb', attribute: false },
      { name: 'route', attribute: true },
    ]
    const result = tqlCompletions(() => catalog, undefined, () => fields)(new CompletionContext(EditorState.create({ doc }), pos, explicit))
    return result?.options.map((o) => o.label) ?? []
  }

  it('offers them where a property goes, and operators after one', () => {
    expect(withFields('$|')).toEqual(expect.arrayContaining(['$user', '$kb']))
    expect(withFields('a = 1 and |', true)).toEqual(expect.arrayContaining(['$user', '$kb', 'extract']))
    expect(withFields('$user |', true)).toEqual(expect.arrayContaining(['like', 'in', 'and']))
    expect(withFields('select sum(|', true)).toContain('$kb')
  })

  it('offers only those that stand for an attribute where only attributes go', () => {
    expect(withFields('typeof(|', true)).toContain('$route')
    expect(withFields('typeof($|').filter((l) => l.startsWith('$'))).toEqual(['$route'])
  })

  it('leaves them out where only attributes go, and without any', () => {
    expect(withFields('typeof(|', true)).not.toContain('$user')
    expect(labels('a = 1 and |', true).some((l) => l.startsWith('$'))).toBe(false)
  })
})

describe('tqlCompletions for spans', () => {
  it('offers span built-ins and status/kind values', () => {
    const complete = (text: string) => {
      const pos = text.indexOf('|')
      const result = tqlCompletions(() => undefined, spanBuiltIns)(
        new CompletionContext(EditorState.create({ doc: text.replace('|', '') }), pos, true),
      )
      return result?.options.map((o) => o.label) ?? []
    }
    expect(complete('|')).toEqual(expect.arrayContaining(['@Duration', '@Status', '@Name', '@Kind', '@Service']))
    expect(complete('|')).not.toContain('@Level')
    expect(complete('@Status = |')).toEqual(["'Unset'", "'Ok'", "'Error'"])
    expect(complete('@kind = |')).toContain("'Client'")
  })
})

describe('tqlCompletions in piped queries', () => {
  const stages = ['where', 'eval', 'parse', 'lookup', 'join', 'stats', 'sort', 'limit', 'fields']

  it('offers the stages after |, when asked or typing', () => {
    expect(piped("@Level = 'Error' | ‸")).toEqual(stages)
    expect(piped('| ‸', false)).toEqual([])
    expect(piped('| st‸', false)).toEqual(stages)
    expect(complete('| ‸', true, '‸')?.options.find((o) => o.label === 'stats')?.apply).toBe('stats ')
    expect(piped("| stats count(*) | 'x‸")).toEqual([])
  })

  it('offers aggregates, then as and by, then keys and time buckets in stats', () => {
    expect(piped('| stats ‸')).toEqual(expect.arrayContaining(['count(*)', 'sum(', 'percentile(', '@Level', 'Elapsed']))
    expect(piped('| stats ‸')).not.toContain('has')
    expect(piped('| stats count(*) ‸')).toEqual(['as', 'by'])
    expect(piped('| stats count(*) as ‸')).toEqual([])
    expect(piped('| stats count(*) as n ‸')).toEqual(['by'])
    expect(piped('| stats count(*) as n, ‸')).toContain('count(*)')
    expect(piped('| stats count(*) by ‸')).toEqual(expect.arrayContaining(['@Service', 'time(5m)', 'Elapsed']))
    expect(piped('| stats count(*) by ‸')).not.toContain('count(*)')
    expect(piped('| stats count(*) by @Service ‸')).toEqual(['as'])
    expect(piped('| stats count(*) by @Service as s, ‸')).toEqual(expect.arrayContaining(['@Level']))
    expect(piped('| stats sum(‸')).toEqual(expect.arrayContaining(['Elapsed', 'lower', 'to_number']))
  })

  it('names only the columns of stats after it', () => {
    const where = piped('| stats count(*) as n, sum(Elapsed), percentile( Elapsed , 95) by @Service as svc, time(5m) | where ‸')
    expect(where).toEqual(expect.arrayContaining(['n', 'sum(Elapsed)', 'percentile(Elapsed, 95)', 'svc', 'time(5m)', 'not', 'lower']))
    expect(where).not.toContain('@Level')
    expect(where).not.toContain('Elapsed')
    expect(piped('| stats count(*) by @Service | sort ‸')).toEqual(expect.arrayContaining(['count(*)', '@Service']))
    expect(piped('| stats count(*) by @Service | sort ‸')).not.toContain('@Level')
    expect(piped('| stats count(*) as n | eval half = n / 2 | where ‸')).toEqual(expect.arrayContaining(['n', 'half']))
    // typeof() of a column of an attribute, or a field of one (Neon r3).
    expect(piped('| stats count(*) by Tags | eval t = typeof(‸')).toContain('Tags')
    expect(piped('| eval a = Http | eval t = typeof(‸')).toContain('a')
    // A key that is an expression is named by its as name only (its text reads a property, no column).
    const keys = piped('| stats sum(Elapsed / 2) by Elapsed / 1024, lower(@Service), Elapsed % 2 as odd | sort ‸')
    expect(keys).toEqual(expect.arrayContaining(['sum(Elapsed / 2)', 'odd']))
    expect(keys).not.toContain('Elapsed / 1024')
    expect(keys).not.toContain('lower(@Service)')
    // A key in parentheses is named without them.
    const wrapped = piped('| stats count(*) by ((Elapsed)), (Elapsed) + (1) | where ‸')
    expect(wrapped).toContain('Elapsed')
    expect(wrapped).not.toContain('(Elapsed)')
    expect(wrapped.some((w) => w.includes('+'))).toBe(false)
    const bucketPlus = piped('| stats count(*) by time(5m) + (1) | where ‸')
    expect(bucketPlus).not.toContain('time(5m)')
    expect(bucketPlus).not.toContain('time(5m) + (1)')
  })

  it('names only the columns of the last stats after more than one', () => {
    const second = piped('| stats count(*) as n by @Service, time(1h) | stats max(n) as peak, avg(n) by @Service | where ‸')
    expect(second).toEqual(expect.arrayContaining(['peak', 'avg(n)', '@Service']))
    expect(second).not.toContain('n')
    expect(second).not.toContain('time(1h)')
    expect(second).not.toContain('Elapsed')
    // A later stats takes the columns before it (and fields made of them) for its aggregates and keys.
    const argument = piped('| stats count(*) as n by @Service | eval half = n / 2 | stats sum(‸')
    expect(argument).toEqual(expect.arrayContaining(['n', 'half', '@Service']))
    expect(argument).not.toContain('Elapsed')
    expect(piped('| stats count(*) as n by @Service, time(1h) | stats count(*) by ‸')).toEqual(expect.arrayContaining(['@Service', 'n']))
    expect(piped('| stats count(*) as n by @Service | sort n desc | limit 3 | stats count(*) | ‸')).toEqual(stages)
  })

  it('offers a later stats time() at whole numbers of the buckets before it (#410)', () => {
    const timeKeys = (query: string) => piped(query).filter((label) => label.startsWith('time('))
    // The column of the time(1h) before is among the fields (offered once); then 1d, a whole number of 1h.
    expect(timeKeys('| stats count(*) as n by @Service, time(1h) | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    // Named with as: the width before as a function, then the next round width that is a whole number of it.
    expect(timeKeys('| stats count(*) as n by time(5m) as t | stats sum(n) by ‸')).toEqual(['time(5m)', 'time(1h)'])
    expect(timeKeys('| stats count(*) by time(90m) as t | stats count(*) by ‸')).toEqual(['time(90m)', 'time(1d)'])
    expect(timeKeys('| stats count(*) by time(11m) as t | stats count(*) by ‸')).toEqual(['time(11m)'])
    expect(timeKeys('| stats count(*) by time(1d) as t | stats count(*) by ‸')).toEqual(['time(1d)', 'time(7d)'])
    // Written in a smaller unit: offered as the server writes it.
    expect(timeKeys('| stats count(*) by time(120s) as t | stats count(*) by ‸')).toEqual(['time(2m)', 'time(1h)'])
    // No time key before: no time() at all.
    expect(timeKeys('| stats count(*) as n by @Service | stats count(*) by ‸')).toEqual([])
    expect(timeKeys('| stats count(*) as n | where n > 1 | stats count(*) by ‸')).toEqual([])
    // The stats before keeps the time column of the one before it, with its width; a later time(1d) is the width after.
    expect(timeKeys('| stats count(*) as n by time(1h) as t, @Service | stats sum(n) as m by t | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    expect(timeKeys('| stats count(*) as n by time(1h) as t | stats sum(n) as m by time(1d) | stats count(*) by ‸')).toEqual(['time(1d)', 'time(7d)'])
    expect(timeKeys('| stats count(*) as n by time(1h) as t | stats sum(n) as m by @Service | stats count(*) by ‸')).toEqual([])
    // Stages between stats don't change it; the first stats still offers time(5m).
    expect(timeKeys('| stats count(*) as n by time(1h) as t | where n > 1 | eval k = n * 2 | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    expect(timeKeys('| where Elapsed > 1 | stats count(*) by ‸')).toEqual(['time(5m)'])
    expect(timeKeys('select count(*) group by ‸')).toEqual(['time(5m)'])
    // A field that takes the time column's name hides it: a key of that name isn't a time key (Sol r1).
    expect(timeKeys('| stats count(*) as n by time(1h) as t | eval t = n | stats count(*) by t | stats count(*) by ‸')).toEqual([])
    expect(timeKeys('| stats count(*) as n by time(1h) as t | eval t = n | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    // Names are compared by their keys: `a.b` is one, a.b two (Sol r1).
    expect(timeKeys('| stats count(*) by time(1h) as `a.b`, a | stats count(*) by a.b | stats count(*) by ‸')).toEqual([])
    expect(timeKeys('| stats count(*) by time(1h) as `a.b` | stats count(*) by `a.b` | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    // A time(60m) column is named time(1h), as the server names it, and offered once (Sol r1).
    expect(timeKeys('| stats count(*) by time(60m) | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    // fields ... as hides it too; Time(1h) and time(120s) columns are offered once, as the server names them (Opus r1).
    expect(timeKeys('| stats count(*) as n by time(1h) as t | fields n as t | stats sum(t) as m by t | stats count(*) by ‸')).toEqual([])
    expect(timeKeys('| stats count(*) as n by Time(1h) | stats count(*) by ‸')).toEqual(['time(1h)', 'time(1d)'])
    expect(timeKeys('| stats count(*) as n by time(120s) | stats count(*) by ‸')).toEqual(['time(2m)', 'time(1h)'])
    // A time(w) column without as can't be named: `time(1h)` is a field of that name (Sol r2).
    expect(timeKeys('| stats count(*) as `time(1h)` by time(1h) | stats count(*) by `time(1h)` | stats count(*) by ‸')).toEqual([])
    // A field made of the time column is it again (Sol r2), in order within a stage.
    const kept = (between: string) => timeKeys(`| stats count(*) as n by time(1h) as t | ${between} | stats count(*) by ‸`)
    expect(kept('fields t as t | stats count(*) by t')).toEqual(['time(1h)', 'time(1d)'])
    expect(kept('eval t = t | stats count(*) by t')).toEqual(['time(1h)', 'time(1d)'])
    expect(kept('fields t as u, n | stats count(*) by u')).toEqual(['time(1h)', 'time(1d)'])
    expect(kept('eval u = (t) | stats count(*) by u')).toEqual(['time(1h)', 'time(1d)'])
    expect(kept('eval u = t, t = n | stats count(*) by u')).toEqual(['time(1h)', 'time(1d)'])
    expect(kept('eval u = t, t = n | stats count(*) by t')).toEqual([])
    expect(kept('eval u = t, u = n | stats count(*) by u')).toEqual([])
    expect(kept("parse to_text(n) '(\\d)' as t | stats count(*) by t")).toEqual([])
    // After stats, time(w) as a value is its column without as (Opus r3); with as, time(w) names no column.
    const unnamed = (between: string) => timeKeys(`| stats count(*) as n by time(1h) | ${between} | stats count(*) by ‸`)
    expect(unnamed('eval u = time(1h) | stats count(*) by u')).toEqual(['time(1h)', 'time(1d)'])
    expect(unnamed('fields (time(60m)) as u | stats count(*) by u')).toEqual(['time(1h)', 'time(1d)'])
    expect(unnamed('eval u = time(1h) + 1 | stats count(*) by u')).toEqual([])
    expect(kept('eval u = time(1h) | stats count(*) by u')).toEqual([])
    // A field called as right after by is a key, not the as keyword (Sol r4).
    expect(unnamed('eval AS = time(1h) | stats count(*) by AS')).toEqual(['time(1h)', 'time(1d)'])
  })

  it('offers the fields earlier stages give, alongside properties', () => {
    const fields = piped("| parse @Message 'user=(\\w+) took (\\d+)' as user, ms | eval kb = Elapsed / 1024 | where ‸")
    expect(fields).toEqual(expect.arrayContaining(['user', 'ms', 'kb', '@Level', 'Elapsed', 'not']))
    expect(piped('| eval kb = Elapsed / 1024, mb = ‸')).toEqual(expect.arrayContaining(['kb', '@Level', 'to_number']))
    expect(piped('| eval kb = Elapsed / 1024, mb = ‸')).not.toContain('has')
    // Not the field being defined, but an earlier one of its name.
    expect(piped('| eval kb = Elapsed / 1024, mb = ‸')).not.toContain('mb')
    expect(piped('| eval kb = 1 | eval kb = kb + 1, mb = ‸')).toContain('kb')
    expect(piped("| parse @Message '(\\w+)' as user | stats count(*) by ‸")).toContain('user')
  })

  it('offers what each stage takes next, and nothing where it takes a name or number', () => {
    expect(piped('| eval ‸')).toEqual([])
    expect(piped('| eval kb ‸')).toEqual([])
    expect(piped('| eval kb = Elapsed ‸')).toEqual([])
    // A value of the attribute named like the field isn't the field's value.
    expect(piped('| eval `http.method` = ‸')).not.toContain("'GET'")
    expect(piped('| eval x = if `http.method` = ‸')).toEqual(["'GET'", "'POST'"])
    expect(piped('| eval x = if Elapsed > 1 ‸')).toEqual(expect.arrayContaining(['and', 'then']))
    expect(piped('| parse ‸')).toEqual(expect.arrayContaining(['@Message', 'lower']))
    expect(piped('| parse ‸')).not.toContain('has')
    expect(piped("| parse @Message 'x(\\d+)' ‸")).toEqual(['as'])
    expect(piped("| parse @Message 'x(\\d+)' as ‸")).toEqual([])
    expect(piped("| parse @Message 'x(\\d+)(y)' as a, ‸")).toEqual([])
    expect(piped('| lookup ‸')).toEqual([])
    expect(piped('| lookup owners ‸')).toEqual(['on'])
    expect(piped('| lookup owners on ‸')).toEqual([])
    expect(piped('| lookup owners on service = ‸')).toEqual(expect.arrayContaining(['@Service', 'lower']))
    expect(piped('| lookup owners on service = ‸')).not.toContain('has')
    expect(piped('| lookup owners on service = ‸')).toContain('to_text')
    expect(piped('| lookup owners on service = @Service ‸')).toEqual(['ci'])
    expect(piped('| lookup owners on service = to_text(Code) ‸')).toEqual(['ci'])
    expect(piped('| lookup owners on service = @Service ci ‸')).toEqual([])
    expect(piped('| lookup owners on service = ci ‸')).toEqual(['ci'])
    expect(piped('| lookup owners on service = if @Level = null then ci else @Service ‸')).toEqual(['ci'])
    expect(piped('| sort Elapsed ‸')).toEqual(['asc', 'desc'])
    expect(piped('| sort Elapsed desc ‸')).toEqual([])
    expect(piped('| sort Elapsed desc, ‸')).toEqual(expect.arrayContaining(['Elapsed', '@Timestamp']))
    expect(piped('| fields @Level ‸')).toEqual(['as'])
    expect(piped('| fields @Level as ‸')).toEqual([])
    expect(piped('| fields @Level as level, ‸')).toEqual(expect.arrayContaining(['@Message', '@Timestamp']))
    expect(piped('| limit ‸')).toEqual([])
    expect(piped('| nope ‸')).toEqual([])
  })

  it('completes a join: left or inner, its query as a query of its own, then on, its keys and their values', () => {
    expect(piped('| join ‸')).toEqual(['left', 'inner'])
    expect(piped('| join in‸', false)).toEqual(['left', 'inner'])
    expect(piped('| join inner ‸')).toEqual([])
    // Inside the parentheses: a filter, then the stages but lookup and join, naming none of the query's fields.
    expect(piped('| eval kb = Elapsed / 1024 | join (‸')).toEqual(expect.arrayContaining(['@Level', 'Elapsed', 'not']))
    expect(piped('| eval kb = Elapsed / 1024 | join (‸')).not.toContain('kb')
    expect(piped("| join (@Level = ‸")).toEqual(expect.arrayContaining(["'Error'"]))
    expect(piped('| join left (| ‸')).toEqual(stages.filter((s) => s !== 'lookup' && s !== 'join'))
    expect(piped('| join (@Level = 1 | stats count(*) ‸')).toEqual(['as', 'by'])
    expect(piped('| join (| stats count(*) as n by @Service | where ‸')).toEqual(expect.arrayContaining(['n', '@Service']))
    expect(piped('| join (| stats count(*) as n by @Service | where ‸')).not.toContain('@Level')
    expect(piped('| join (| eval x = length(‸')).toEqual(expect.arrayContaining(['Elapsed']))
    // After it: on, the keys not yet matched, a value of the query's own.
    expect(piped('| join (| stats count(*) as n by @Service, time(1h)) ‸')).toEqual(['on'])
    // No keys: no on (Sol r2).
    expect(piped('| join (| stats count(*) as total) ‸')).toEqual([])
    expect(piped('| join (| stats count(*) as n by @Service, time(1h) as t) on ‸')).toEqual(['@Service', 't'])
    expect(piped('| join (| stats count(*) as n by @Service, time(1h)) on @Service, ‸')).toEqual(['time(1h)'])
    expect(piped('| join (| stats count(*) as n by @Service) on @Service ‸')).toEqual([])
    expect(piped('| eval s = lower(@Service) | join (| stats count(*) as n by @Service as s) on s = ‸')).toEqual(expect.arrayContaining(['s', '@Service', 'lower']))
    expect(piped('| join (| stats count(*) as n by @Service as s) on s = ‸')).not.toContain('has')
    expect(piped('| join (| stats count(*) as n by @Service as s) on s = @Service ‸')).toEqual([])
    // Two names of one key are one key: matched by either, the other a field (Sol r2).
    expect(piped('| join (| stats count(*) as total by @Service, Code | fields @Service, @Service as svc, Code, total) on @Service, ‸')).toEqual(['Code'])
    expect(piped('| join (| stats count(*) as total by @Service, Code | fields @Service, @Service as svc, Code, total) on ‸')).toEqual(['@Service', 'svc', 'Code'])
    const aliased = piped('| join (| stats count(*) as total by @Service, Code | fields @Service, @Service as svc, Code, total) on @Service, Code | where ‸')
    expect(aliased).toEqual(expect.arrayContaining(['svc', 'total']))
    // Matched by its other name, a key's @ name isn't a field (Opus r4).
    expect(piped('| stats count(*) as c by @Service as svc | join (| stats count(*) as total by @Service | fields @Service, @Service as svc, total) on svc | where ‸')).not.toContain('@Service')
    // A key's eval name, kept by fields; a key written quoted or in parentheses is the key (Sol r3).
    expect(piped('| join (| stats count(*) as n by @Service | eval svc = @Service | fields svc, n) ‸')).toEqual(['on'])
    expect(piped('| join (| stats count(*) as n by @Service | eval svc = @Service | fields svc, n) on ‸')).toEqual(['svc'])
    expect(piped('| join (| stats count(*) as n by @Service | eval svc = 1 | fields svc, n) on ‸')).toEqual([])
    expect(piped('| join (| stats count(*) as n by @Service as svc, Host) on `svc` = @Service, ‸')).toEqual(['Host'])
    expect(piped('| join (| stats count(*) as n by @Service, Host) on (@Service), ‸')).toEqual(['Host'])
    expect(piped('| join (| stats count(*) as n by @Service as svc, Host) on `svc` = @Service, Host | where ‸')).not.toContain('svc')
    // Its columns after its fields: a key under its as name (Sol r1).
    expect(piped('| join (| stats count(*) as n by @Service | fields @Service as svc, n) on ‸')).toEqual(['svc'])
    const renamed = piped('| join (| stats count(*) as n, max(Elapsed) as top by @Service | fields @Service as svc, n) on svc | where ‸')
    expect(renamed).toContain('n')
    expect(renamed).not.toContain('svc')
    expect(renamed).not.toContain('top')
    // Its columns with a plain name but its keys are fields after it: max(Elapsed) needs as to be one (Sol r4).
    const after = piped('| join (| stats count(*) as n, max(Elapsed) as top by @Service as s) on s | where ‸')
    expect(after).toEqual(expect.arrayContaining(['n', 'top', '@Level']))
    expect(after).not.toContain('s')
    expect(piped('| join (| stats count(*) as n, max(Elapsed) by @Service) on @Service | where ‸')).not.toContain('max(Elapsed)')
    // A time key's value is a time (Sol r4): @Timestamp, or after stats a column of these rows.
    expect(piped('| join (| stats count(*) as n by time(1h)) on time(1h) = ‸')).toEqual(['@Timestamp'])
    expect(piped('| join (| stats count(*) as n by time(1h) as t) on t = ‸')).toEqual(['@Timestamp'])
    // A key grouping an earlier time column is a time too (Opus r5).
    expect(piped('| join (| stats count(*) as n by time(1h) as t | stats sum(n) as s by t) on t = ‸')).toEqual(['@Timestamp'])
    expect(piped('| join (| stats count(*) as n by time(1h) as t | eval u = t | stats sum(n) as s by u) on u = ‸')).toEqual(['@Timestamp'])
    expect(piped('| join (| stats count(*) as n by time(1h) as t | fields t as u, n | stats sum(n) as s by u) on u = ‸')).toEqual(['@Timestamp'])
    expect(piped('| join (| stats count(*) as n by time(1h) as t | eval t = 1 | stats sum(n) as s by t) on t = ‸')).not.toEqual(['@Timestamp'])
    expect(piped('| stats count(*) as c by time(1h) | join (| stats count(*) as n by time(1h)) on time(1h) = ‸')).toEqual(['time(1h)'])
    // After stats only these rows' time columns, under their as names (Opus r6).
    expect(piped('| stats count(*) as c by time(1h) as w, @Service | join (| stats count(*) as n by time(1h) as t | stats sum(n) as s by t) on t = ‸')).toEqual(['w'])
    expect(piped('| stats count(*) as c by @Service | join (| stats count(*) as n by time(1h)) on time(1h) = ‸')).toEqual([])
    expect(piped('| join (| stats count(*) as n by @Service) on @Service = ‸')).toContain('@Service')
    // A key named by an eval of itself stays the key; one parse names anew isn't (Sol r4).
    expect(piped('| join (| stats count(*) as n by svc | eval svc = svc) on ‸')).toEqual(['svc'])
    expect(piped("| join (| stats count(*) as n by svc | parse Host as '*' as svc) on ‸")).toEqual([])
    // A built-in's name in any case is the built-in; a quoted attribute named like one isn't (Sol r4).
    expect(piped('| join (| stats count(*) as n by @Service, Host) on @service, ‸')).toEqual(['Host'])
    expect(piped('| join (| stats count(*) as n by `@Service`, @Service) on `@Service`, ‸')).toEqual(['@Service'])
    expect(piped('| join (| stats count(*) as n by @Resource.`a`, @Resource.`A`) on @Resource.`A`, ‸')).toEqual(['@Resource.`a`'])
    const columns = piped('| stats count(*) as c by @Service | join (| stats count(*) as all) | where ‸')
    expect(columns).toEqual(expect.arrayContaining(['c', 'all']))
    expect(columns).not.toContain('@Level')
  })

  it('completes a where stage as a filter', () => {
    expect(piped('| where Elapsed ‸')).toEqual(expect.arrayContaining(['and', 'or', 'like', 'in']))
    expect(piped('| where a = 1 and ‸')).toEqual(expect.arrayContaining(['not', 'has', '@Level']))
    expect(piped('| where `http.method` = ‸')).toEqual(["'GET'", "'POST'"])
  })
})
