// Project lint rules, loaded by oxlint as a JS plugin (`.oxlintrc.json` → `jsPlugins`).
//
// `mutation-callback-setters`: a `useMutation` `onError` or `onSettled` can run after its component unmounted, and
// query-core turns a throw there into an unhandled rejection; once a test's jsdom is gone a state setter throws (#311).
// So every state setter (the second element `useState` or `useReducer` returns) such a callback can reach must run
// only once the component's own `mounted()` (or a `stillOpen()` its parent hands it) said it's still there, with no
// `await` in between.
//
// Followed: inline callbacks, method shorthand, string and template keys, a callback held in a local (also via `useCallback`, `as`,
// `!`, `?:`, `&&`/`||`), options held in a local, spread from one or built by `mutationOptions(...)`, and local
// helper functions the callback calls or passes on (whatever their name), with the guard at the call site.
// A setter passed as a value (`onError: setError`, `.then(setError)`) is reported: it can be called at any time.
//
// Not covered (reported although safe, or missed):
// - setters reached through a member (`form.setX()`) or a prop (a parent's callback: the parent guards its own);
// - options or callbacks from another module, a function's return value, `useMemo`, or `useMutation(a || b)`;
// - a guard held in a variable (`const alive = mounted()`), or a `switch` case's early return;
// - an `await` in a branch that returns before the setter, or in an `if`'s other branch, still breaks the guard;
// - a setter in a synchronous nested callback (`rows.forEach((r) => setX(r))`) needs its own guard;
// - an `await` later in a loop body that comes round again before the setter;
// - a setter as a default parameter (`(f = setX) => …`) is reported as passed on, the parameter's calls aren't followed.

const GUARD = /^(?:mounted|stillOpen)$/
const LATE_CALLBACKS = new Set(['onError', 'onSettled'])
const FUNCTION = new Set(['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration'])
const STATE_HOOKS = new Set(['useState', 'useReducer'])
// Wrappers that don't change what runs: type assertions, `show<T>`, parentheses and optional chains (`mounted?.()`).
const WRAPPERS = new Set([
  'TSAsExpression',
  'TSSatisfiesExpression',
  'TSNonNullExpression',
  'TSTypeAssertion',
  'TSInstantiationExpression',
  'ParenthesizedExpression',
  'ChainExpression',
])

const unwrap = (node) => {
  while (node && WRAPPERS.has(node.type)) node = node.expression
  return node
}
/** The nearest ancestor that isn't a wrapper. */
const outer = (node) => {
  let parent = node.parent
  while (parent && WRAPPERS.has(parent.type)) parent = parent.parent
  return parent
}
const calleeName = (callee) =>
  callee.type === 'Identifier' ? callee.name : callee.type === 'MemberExpression' && !callee.computed ? callee.property.name : undefined
const keyName = ({ key, computed }) => {
  if (key.type === 'Identifier' && !computed) return key.name
  if (key.type === 'TemplateLiteral' && key.expressions.length === 0) return key.quasis[0].value.cooked
  return typeof key.value === 'string' ? key.value : undefined
}

const start = (node) => node.range?.[0] ?? node.start
const end = (node) => node.range?.[1] ?? node.end

const isGuardCall = (node) => node?.type === 'CallExpression' && node.callee.type === 'Identifier' && GUARD.test(node.callee.name)
const NONE = -1
/**
 * If `test` is true only while the component is mounted (`mounted()`, `mounted() && …`), where the guard call that
 * establishes it ends: from there on the component is known mounted. Otherwise `NONE`.
 */
function assertsMounted(test) {
  test = unwrap(test)
  if (isGuardCall(test)) return end(test)
  if (test?.type === 'UnaryExpression' && test.operator === '!') return deniesMounted(test.argument)
  if (test?.type !== 'LogicalExpression') return NONE
  const left = assertsMounted(test.left)
  const right = assertsMounted(test.right)
  // `a && b`: the later guard holds once both ran; `a || b`: either side may be the one that ran, so both must assert.
  if (test.operator === '&&') return right !== NONE ? right : left
  if (test.operator === '||') return left !== NONE && right !== NONE ? Math.min(left, right) : NONE
  return NONE
}
/** If `test` is true whenever the component is gone (`!mounted()`, `!mounted() || …`): the mirror of `assertsMounted`. */
function deniesMounted(test) {
  test = unwrap(test)
  if (test?.type === 'UnaryExpression' && test.operator === '!') return assertsMounted(test.argument)
  if (test?.type !== 'LogicalExpression') return NONE
  const left = deniesMounted(test.left)
  const right = deniesMounted(test.right)
  if (test.operator === '||') return right !== NONE ? right : left
  if (test.operator === '&&') return left !== NONE && right !== NONE ? Math.min(left, right) : NONE
  return NONE
}
const exits = (statement) =>
  statement.type === 'ReturnStatement' || statement.type === 'ThrowStatement' || (statement.type === 'BlockStatement' && statement.body.length > 0 && exits(statement.body.at(-1)))
/** `if (!mounted()) return` (or `throw`, or a block ending in either), with no `else`. */
const exitsUnlessMounted = (statement) =>
  statement.type === 'IfStatement' && !statement.alternate && deniesMounted(statement.test) !== NONE && exits(statement.consequent)

function nearestFunction(node) {
  for (let parent = node.parent; parent; parent = parent.parent) if (FUNCTION.has(parent.type)) return parent
  return undefined
}

/**
 * Where, before `node` in its own function, a guard said the component is still mounted, or undefined. Only the
 * guard's own function counts: a nested callback runs later than the guard around it.
 */
function guardBefore(node, fn) {
  for (let child = node, parent = node.parent; parent && child !== fn; child = parent, parent = parent.parent) {
    const { type } = parent
    if ((type === 'IfStatement' || type === 'ConditionalExpression') && parent.test !== child) {
      const at = parent.consequent === child ? assertsMounted(parent.test) : deniesMounted(parent.test)
      if (at !== NONE) return at
    }
    if (type === 'LogicalExpression' && parent.right === child) {
      const at = parent.operator === '&&' ? assertsMounted(parent.left) : parent.operator === '||' ? deniesMounted(parent.left) : NONE
      if (at !== NONE) return at
    }
    if (type === 'BlockStatement') {
      const guard = parent.body.slice(0, parent.body.indexOf(child)).findLast(exitsUnlessMounted)
      if (guard) return deniesMounted(guard.test)
    }
  }
  return undefined
}

const mutationCallbackSetters = {
  meta: {
    type: 'problem',
    docs: { description: 'A state setter a `useMutation` `onError` or `onSettled` can reach checks the component’s `mounted()` first (#311).' },
    messages: {
      unguarded:
        '`{{setter}}` runs from a `useMutation` `{{callback}}`, which can run after unmount, and a throw there is an unhandled rejection. Check the component’s own `mounted()` first, with no `await` in between (#311).',
      passed:
        '`{{setter}}` is passed on from a `useMutation` `{{callback}}`, so it can run after unmount. Pass a function that checks the component’s own `mounted()` first (#311).',
    },
    schema: [],
  },
  create(context) {
    const { sourceCode } = context
    const reported = new Set()
    const awaitsByFunction = new Map()

    // Types (`typeof setX`, interface members) aren't code that runs: only assertions' expressions are walked.
    const children = (node, each) => {
      for (const key of sourceCode.visitorKeys[node.type] ?? []) {
        const value = node[key]
        for (const child of Array.isArray(value) ? value : [value])
          if (child && typeof child.type === 'string' && (!child.type.startsWith('TS') || WRAPPERS.has(child.type))) each(child)
      }
    }

    /** Where `fn` itself (not a function nested in it) waits: each `await`, and each `for await` loop's head. */
    function awaitsIn(fn) {
      let awaits = awaitsByFunction.get(fn)
      if (awaits) return awaits
      awaits = []
      const visit = (node) => {
        if (FUNCTION.has(node.type)) return
        if (node.type === 'AwaitExpression') awaits.push({ at: start(node), node })
        if (node.type === 'ForOfStatement' && node.await) awaits.push({ at: start(node.body) })
        children(node, visit)
      }
      visit(fn.body)
      awaitsByFunction.set(fn, awaits)
      return awaits
    }

    /** Whether `node` (a setter's or helper's call) runs only while the component is mounted, with no `await` since. */
    function isGuarded(node, entry, guardedAtEntry) {
      const fn = nearestFunction(node)
      if (!fn) return false
      let from = guardBefore(node, fn)
      if (from === undefined && guardedAtEntry && fn === entry) from = start(fn.body)
      // `await show(e)` runs `show(e)` before it waits: only an await that doesn't contain the call comes first.
      const contains = (wait) => wait.node && start(wait.node) <= start(node) && end(node) <= end(wait.node)
      return from !== undefined && !awaitsIn(fn).some((wait) => wait.at >= from && wait.at < end(node) && !contains(wait))
    }

    const variableOf = (identifier) => {
      for (let scope = sourceCode.getScope(identifier); scope; scope = scope.upper) {
        const variable = scope.set.get(identifier.name)
        if (variable) return variable
      }
      return undefined
    }

    /** `[, setX] = useState(…)` or `[, dispatch] = useReducer(…)` (also `React.useState`). */
    function isSetter(variable) {
      // A same-named type or interface can be the first definition.
      const definition = variable?.defs.find((d) => d.type === 'Variable')
      if (!definition) return false
      const { id, init } = definition.node
      const call = unwrap(init)
      if (id.type !== 'ArrayPattern' || call?.type !== 'CallExpression' || !STATE_HOOKS.has(calleeName(call.callee))) return false
      const second = id.elements[1]
      return second?.type === 'Identifier' && second.name === variable.name
    }

    /** The functions and setters a callback value can be (a parameter or prop is a parent's, not ours to check). */
    function callbacksOf(value, seen = new Set()) {
      value = unwrap(value)
      if (!value || seen.has(value)) return []
      seen.add(value)
      if (FUNCTION.has(value.type)) return [{ fn: value }]
      if (value.type === 'ConditionalExpression') return [...callbacksOf(value.consequent, seen), ...callbacksOf(value.alternate, seen)]
      if (value.type === 'LogicalExpression') return [...callbacksOf(value.left, seen), ...callbacksOf(value.right, seen)]
      if (value.type === 'CallExpression' && calleeName(value.callee) === 'useCallback') return callbacksOf(value.arguments[0], seen)
      if (value.type !== 'Identifier') return []
      const variable = variableOf(value)
      if (isSetter(variable)) return [{ setter: value }]
      // An overloaded or declared function's first definition is a signature with no body.
      const declared = variable?.defs.find((d) => d.type === 'FunctionName' && d.node.body)
      if (declared) return [{ fn: declared.node }]
      const definition = variable?.defs.find((d) => d.type === 'Variable')
      if (definition?.node.id.type === 'Identifier') return callbacksOf(definition.node.init, seen)
      return []
    }

    /** The object literals `useMutation`'s options can come from. */
    function optionsOf(value, seen = new Set()) {
      value = unwrap(value)
      if (!value || seen.has(value)) return []
      seen.add(value)
      if (value.type === 'ObjectExpression')
        return [value, ...value.properties.filter((p) => p.type === 'SpreadElement').flatMap((p) => optionsOf(p.argument, seen))]
      if (value.type === 'CallExpression' && calleeName(value.callee) === 'mutationOptions') return optionsOf(value.arguments[0], seen)
      const definition = value.type === 'Identifier' ? variableOf(value)?.defs.find((d) => d.type === 'Variable') : undefined
      return definition?.node.id.type === 'Identifier' ? optionsOf(definition.node.init, seen) : []
    }

    const report = (node, messageId, setter, callback) => {
      if (reported.has(node)) return
      reported.add(node)
      context.report({ node, messageId, data: { setter, callback } })
    }

    /**
     * Reports every setter `fn` reaches unguarded. `guardedAtEntry`: `fn` is a helper called where the component was
     * known to be mounted, which holds until its first `await`.
     */
    function check(fn, callback, guardedAtEntry, seen) {
      const key = `${start(fn)}:${guardedAtEntry}`
      if (!fn.body || seen.has(key)) return
      seen.add(key)
      const visit = (node) => {
        // A named function is checked where it's called or passed on, with the guard there; an inline one is a
        // callback that runs later, so only its own guards count.
        if (node !== fn.body && (node.type === 'FunctionDeclaration' || (FUNCTION.has(node.type) && outer(node).type === 'VariableDeclarator'))) return
        // Only reads of a variable that run: not keys, member names, labels, a declaration's own name or `typeof`.
        const read = node.type === 'Identifier' && variableOf(node)?.references.some((r) => r.identifier === node && r.isRead())
        const around = read && outer(node)
        // `const s = setX` (or `= show`) only names it: where `s` goes is what's checked.
        const named = around && around.type === 'VariableDeclarator' && around.id.type === 'Identifier'
        if (read && !named && !(around.type === 'UnaryExpression' && around.operator === 'typeof')) {
          const called = around.type === 'CallExpression' && unwrap(around.callee) === node ? around : undefined
          for (const target of callbacksOf(node)) {
            if (target.fn) check(target.fn, callback, called ? isGuarded(called, fn, guardedAtEntry) : false, seen)
            else if (!called) report(node, 'passed', target.setter.name, callback)
            else if (!isGuarded(called, fn, guardedAtEntry)) report(called, 'unguarded', target.setter.name, callback)
          }
        }
        children(node, visit)
      }
      visit(fn.body)
    }

    return {
      CallExpression(node) {
        if (calleeName(node.callee) !== 'useMutation') return
        for (const options of optionsOf(node.arguments[0])) {
          for (const property of options.properties) {
            const callback = property.type === 'Property' ? keyName(property) : undefined
            if (!LATE_CALLBACKS.has(callback)) continue
            for (const target of callbacksOf(property.value)) {
              if (target.setter) report(property.value, 'passed', target.setter.name, callback)
              else check(target.fn, callback, false, new Set())
            }
          }
        }
      },
    }
  },
}

export default {
  meta: { name: 'telltail' },
  rules: { 'mutation-callback-setters': mutationCallbackSetters },
}
