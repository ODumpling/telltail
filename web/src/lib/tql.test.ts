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

/** Completions at `|` in `text`. */
function complete(text: string, explicit = false) {
  const pos = text.indexOf('|')
  const doc = text.replace('|', '')
  const result = tqlCompletions(() => catalog)(new CompletionContext(EditorState.create({ doc }), pos, explicit))
  return result && { from: result.from, to: result.to, options: result.options.map((o) => ({ label: o.label, apply: o.apply ?? o.label })) }
}

const labels = (text: string, explicit = false) => complete(text, explicit)?.options.map((o) => o.label) ?? []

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
    expect(labels('select count(*) having count(*) > |', true)).not.toContain('not')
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
