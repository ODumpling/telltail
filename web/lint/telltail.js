// Project lint rules, loaded by oxlint as a JS plugin (`.oxlintrc.json` → `jsPlugins`).
//
// `mutation-callback-setters`: a `useMutation` `onError` or `onSettled` can run after its component unmounted, and
// query-core turns a throw there into an unhandled rejection; once a test's jsdom is gone a state setter throws (#311).
// So every state setter (the second element `useState` or `useReducer` returns) such a callback can reach must run
// only once the component's own `mounted()` (or a `stillOpen()` its parent hands it) said it's still there.
//
// Followed: inline callbacks, method shorthand, string keys, a callback held in a local (also via `useCallback`, `as`,
// `satisfies`, `!`, `?:`, `&&`/`||`), options held in a local, spread from one or built by `mutationOptions(...)`, and
// local helper functions the callback calls or passes on (whatever their name), with the guard at the call site.
// A setter passed as a value (`onError: setError`, `.then(setError)`) is reported: it can be called at any time.
//
// Not covered: setters reached through a member (`form.setX()`, `ref.current.set()`) or through a prop (a parent's
// callback: the parent guards its own); options or callbacks from another module or a function's return value; a
// setter in a nested callback called synchronously (`rows.forEach((r) => setX(r))` under a guard is still reported);
// an `await` later in a loop body that comes round again before the setter.

const GUARD = /^(?:mounted|stillOpen)$/
const LATE_CALLBACKS = new Set(['onError', 'onSettled'])
const FUNCTION = new Set(['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration'])
const STATE_HOOKS = new Set(['useState', 'useReducer'])
const WRAPPERS = new Set(['TSAsExpression', 'TSSatisfiesExpression', 'TSNonNullExpression', 'TSTypeAssertion', 'ParenthesizedExpression'])

const unwrap = (node) => {
  while (node && WRAPPERS.has(node.type)) node = node.expression
  return node
}
const calleeName = (callee) =>
  callee.type === 'Identifier' ? callee.name : callee.type === 'MemberExpression' && !callee.computed ? callee.property.name : undefined
const keyName = (property) =>
  property.key.type === 'Identifier' && !property.computed ? property.key.name : typeof property.key.value === 'string' ? property.key.value : undefined

const start = (node) => node.range?.[0] ?? node.start
const end = (node) => node.range?.[1] ?? node.end
const contains = (outer, inner) => start(outer) <= start(inner) && end(inner) <= end(outer)

const isGuardCall = (node) => {
  node = unwrap(node)
  return node?.type === 'CallExpression' && node.callee.type === 'Identifier' && GUARD.test(node.callee.name)
}
/** True only while the component is mounted: `mounted()`, `mounted() && …`. */
const assertsMounted = (test) => {
  test = unwrap(test)
  return isGuardCall(test) || (test?.type === 'LogicalExpression' && test.operator === '&&' && (assertsMounted(test.left) || assertsMounted(test.right)))
}
/** True whenever the component is gone: `!mounted()`, `!mounted() || …`. */
const deniesMounted = (test) => {
  test = unwrap(test)
  return (
    (test?.type === 'UnaryExpression' && test.operator === '!' && isGuardCall(test.argument)) ||
    (test?.type === 'LogicalExpression' && test.operator === '||' && (deniesMounted(test.left) || deniesMounted(test.right)))
  )
}
const EXIT = new Set(['ReturnStatement', 'ThrowStatement'])
/** A statement after which the rest of its block doesn't run. */
const exits = (statement) => EXIT.has(statement.type) || (statement.type === 'BlockStatement' && statement.body.length > 0 && exits(statement.body.at(-1)))
/** `if (!mounted()) return` (or `throw`, or a block ending in either), with no `else`. */
const exitsUnlessMounted = (statement) => statement.type === 'IfStatement' && !statement.alternate && deniesMounted(statement.test) && exits(statement.consequent)

function nearestFunction(node) {
  for (let parent = node.parent; parent; parent = parent.parent) if (FUNCTION.has(parent.type)) return parent
  return undefined
}

/**
 * Where, before `node` in its own function, a guard said the component is still mounted (the guard's end), or
 * undefined. Only the guard's own function counts: a nested callback runs later than the guard around it.
 */
function guardBefore(node, fn) {
  for (let child = node, parent = node.parent; parent && child !== fn; child = parent, parent = parent.parent) {
    const { type } = parent
    if ((type === 'IfStatement' || type === 'ConditionalExpression') && parent.test !== child) {
      if (parent.consequent === child && assertsMounted(parent.test)) return end(parent.test)
      if (parent.alternate === child && deniesMounted(parent.test)) return end(parent.test)
    }
    if (type === 'LogicalExpression' && parent.right === child) {
      if (parent.operator === '&&' && assertsMounted(parent.left)) return end(parent.left)
      if (parent.operator === '||' && deniesMounted(parent.left)) return end(parent.left)
    }
    if (type === 'BlockStatement' || type === 'Program') {
      let found
      for (const statement of parent.body) {
        if (statement === child) break
        if (exitsUnlessMounted(statement)) found = end(statement)
      }
      if (found !== undefined) return found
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

    const children = (node, each) => {
      for (const key of sourceCode.visitorKeys[node.type] ?? []) {
        const value = node[key]
        if (Array.isArray(value)) value.forEach((child) => child && typeof child.type === 'string' && each(child))
        else if (value && typeof value.type === 'string') each(value)
      }
    }

    /** Where `fn` itself (not a function nested in it) waits: each `await`, and each `for await` loop's head. */
    function awaitsIn(fn) {
      let awaits = awaitsByFunction.get(fn)
      if (awaits) return awaits
      awaits = []
      const visit = (node) => {
        if (FUNCTION.has(node.type)) return
        if (node.type === 'AwaitExpression') awaits.push({ node, at: start(node) })
        if (node.type === 'ForOfStatement' && node.await) awaits.push({ node, at: start(node.body) })
        children(node, visit)
      }
      visit(fn.body)
      awaitsByFunction.set(fn, awaits)
      return awaits
    }

    /** An `await` inside a statement that then exits (`{ await x; return }`) without containing `node`: it never comes first. */
    function leavesFirst(wait, node, fn) {
      if (inFinally(node)) return false
      for (let s = wait.node; s && s !== fn; s = s.parent) if (!contains(s, node) && (EXIT.has(s.type) || (s.type === 'BlockStatement' && exits(s)))) return true
      return false
    }
    function inFinally(node) {
      for (let child = node, parent = node.parent; parent; child = parent, parent = parent.parent) if (parent.type === 'TryStatement' && parent.finalizer === child) return true
      return false
    }

    /** Whether `node` (a setter call, or a helper's call) runs only while the component is mounted. */
    function isGuarded(node, entry, guardedAtEntry) {
      const fn = nearestFunction(node)
      if (!fn) return false
      let from = guardBefore(node, fn)
      if (from === undefined && guardedAtEntry && fn === entry) from = start(fn.body)
      if (from === undefined) return false
      return !awaitsIn(fn).some((wait) => wait.at >= from && wait.at < end(node) && !leavesFirst(wait, node, fn))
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
      const definition = variable?.defs[0]
      if (definition?.type !== 'Variable') return false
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
      if (value.type === 'CallExpression' && ['useCallback', 'useMemo'].includes(calleeName(value.callee))) {
        const [first] = value.arguments
        // useMemo(() => fn): the factory returns the callback.
        if (calleeName(value.callee) === 'useMemo') return FUNCTION.has(first?.type) && first.body.type !== 'BlockStatement' ? callbacksOf(first.body, seen) : []
        return callbacksOf(first, seen)
      }
      if (value.type !== 'Identifier') return []
      const variable = variableOf(value)
      if (isSetter(variable)) return [{ setter: value }]
      const definition = variable?.defs[0]
      if (definition?.type === 'FunctionName') return [{ fn: definition.node }]
      if (definition?.type === 'Variable' && definition.node.id.type === 'Identifier') return callbacksOf(definition.node.init, seen)
      return []
    }

    /** The object literals `useMutation`'s options can come from. */
    function optionsOf(value, seen = new Set()) {
      value = unwrap(value)
      if (!value || seen.has(value)) return []
      seen.add(value)
      if (value.type === 'ObjectExpression')
        return [value, ...value.properties.filter((p) => p.type === 'SpreadElement').flatMap((p) => optionsOf(p.argument, seen))]
      if (value.type === 'ConditionalExpression') return [...optionsOf(value.consequent, seen), ...optionsOf(value.alternate, seen)]
      if (value.type === 'CallExpression' && calleeName(value.callee) === 'mutationOptions') return optionsOf(value.arguments[0], seen)
      if (value.type !== 'Identifier') return []
      const definition = variableOf(value)?.defs[0]
      return definition?.type === 'Variable' && definition.node.id.type === 'Identifier' ? optionsOf(definition.node.init, seen) : []
    }

    const report = (node, messageId, setter, callback) => {
      if (reported.has(node)) return
      reported.add(node)
      context.report({ node, messageId, data: { setter, callback } })
    }

    /** A reference, not a property key, member name or declaration. */
    const isReference = (node) => {
      const { parent } = node
      if (parent.type === 'Property' && parent.key === node && !parent.computed && !parent.shorthand) return false
      if (parent.type === 'MemberExpression' && parent.property === node && !parent.computed) return false
      if (parent.type === 'VariableDeclarator' && parent.id === node) return false
      return !FUNCTION.has(parent.type) || parent.body === node
    }

    /**
     * Reports every setter `fn` reaches unguarded. `guardedAtEntry`: `fn` is a helper called where the component was
     * known to be mounted, which holds until its first `await`.
     */
    function check(fn, callback, guardedAtEntry, seen) {
      const key = `${start(fn)}:${guardedAtEntry}`
      if (seen.has(key)) return
      seen.add(key)
      const visit = (node) => {
        // A named function is checked where it's called or passed on, with the guard there; an inline one is a
        // callback that runs later, so only its own guards count.
        if (node !== fn.body && (node.type === 'FunctionDeclaration' || (FUNCTION.has(node.type) && node.parent.type === 'VariableDeclarator'))) return
        if (node.type === 'Identifier' && isReference(node)) {
          const called = node.parent.type === 'CallExpression' && node.parent.callee === node ? node.parent : undefined
          for (const target of callbacksOf(node)) {
            if (target.setter) {
              if (!called) report(node, 'passed', node.name, callback)
              else if (!isGuarded(called, fn, guardedAtEntry)) report(called, 'unguarded', node.name, callback)
            } else if (target.fn !== fn) {
              check(target.fn, callback, called ? isGuarded(called, fn, guardedAtEntry) : false, seen)
            }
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
            if (property.type !== 'Property') continue
            const callback = keyName(property)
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
