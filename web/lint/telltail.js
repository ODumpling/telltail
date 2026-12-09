// Project lint rules, loaded by oxlint as a JS plugin (`.oxlintrc.json` → `jsPlugins`).

const SETTER = /^set[A-Z]/
// `mounted()` from `useMounted`, or a `stillOpen()` a parent hands its form (which checks the parent's own `mounted()`).
const GUARD = /(?:mounted|stillOpen)$/i
const LATE_CALLBACKS = new Set(['onError', 'onSettled'])
const FUNCTION = new Set(['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration'])

const isGuardCall = (node) => node?.type === 'CallExpression' && node.callee.type === 'Identifier' && GUARD.test(node.callee.name)

/** `mounted()`, or `mounted() && …`: true only while the component is mounted. */
const assertsMounted = (test) =>
  isGuardCall(test) || (test?.type === 'LogicalExpression' && test.operator === '&&' && (assertsMounted(test.left) || assertsMounted(test.right)))

/** `!mounted()`, or `!mounted() || …`: true whenever the component is gone. */
const deniesMounted = (test) =>
  (test?.type === 'UnaryExpression' && test.operator === '!' && isGuardCall(test.argument)) ||
  (test?.type === 'LogicalExpression' && test.operator === '||' && (deniesMounted(test.left) || deniesMounted(test.right)))

/** `if (!mounted()) return` (or a block that ends in `return`). */
const returnsUnlessMounted = (statement) =>
  statement.type === 'IfStatement' &&
  !statement.alternate &&
  deniesMounted(statement.test) &&
  (statement.consequent.type === 'ReturnStatement' ||
    (statement.consequent.type === 'BlockStatement' && statement.consequent.body.at(-1)?.type === 'ReturnStatement'))

const start = (node) => node.range?.[0] ?? node.start
const end = (node) => node.range?.[1] ?? node.end

/**
 * Whether `node` runs only once a guard said the component is still mounted: a guard in its own function (a nested
 * callback runs later, so the enclosing function's guard doesn't cover it), with no `await` between the two.
 */
function isGuarded(node, awaitsIn) {
  let fn
  for (let parent = node.parent; parent; parent = parent.parent) {
    if (FUNCTION.has(parent.type)) {
      fn = parent
      break
    }
  }
  if (!fn) return false
  const awaits = awaitsIn(fn)
  const holds = (guard) => !awaits.some((a) => start(a) >= end(guard) && end(a) <= start(node))
  for (let child = node, parent = node.parent; parent && child !== fn; child = parent, parent = parent.parent) {
    if (parent.type === 'IfStatement' && parent.consequent === child && assertsMounted(parent.test) && holds(parent.test)) return true
    if (parent.type === 'ConditionalExpression' && parent.consequent === child && assertsMounted(parent.test) && holds(parent.test)) return true
    if (parent.type === 'LogicalExpression' && parent.operator === '&&' && parent.right === child && assertsMounted(parent.left) && holds(parent.left))
      return true
    if (parent.type === 'BlockStatement') {
      for (const statement of parent.body) {
        if (statement === child) break
        if (returnsUnlessMounted(statement) && holds(statement)) return true
      }
    }
  }
  return false
}

const mutationCallbackSetters = {
  meta: {
    type: 'problem',
    docs: { description: 'A state setter in a `useMutation` `onError` or `onSettled` checks the component’s `mounted()` first (#311).' },
    messages: {
      unguarded:
        '`{{setter}}` runs in a `useMutation` `{{callback}}`, which can run after unmount, and a throw there is an unhandled rejection. Check the component’s own `mounted()` first (#311).',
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

    /** The `await`s in `fn` itself, not in functions nested in it. */
    function awaitsIn(fn) {
      let awaits = awaitsByFunction.get(fn)
      if (awaits) return awaits
      awaits = []
      const visit = (node) => {
        if (FUNCTION.has(node.type)) return
        if (node.type === 'AwaitExpression') awaits.push(node)
        children(node, visit)
      }
      children(fn, (child) => child === fn.body && visit(child))
      awaitsByFunction.set(fn, awaits)
      return awaits
    }

    /** The function a local name stands for, or undefined (a parameter or prop: a parent's callback, not ours to gate). */
    function resolve(identifier) {
      for (let scope = sourceCode.getScope(identifier); scope; scope = scope.upper) {
        const variable = scope.set.get(identifier.name)
        if (!variable) continue
        // A parameter's definition node is its function: only a function's own name or a variable stands for one.
        const [definition] = variable.defs
        if (definition?.type === 'FunctionName') return definition.node
        if (definition?.type === 'Variable' && FUNCTION.has(definition.node.init?.type)) return definition.node.init
        return undefined
      }
      return undefined
    }

    /** Reports every unguarded setter `fn` (or a local function it calls unguarded) can reach. */
    function check(fn, callback, seen) {
      if (seen.has(fn)) return
      seen.add(fn)
      const visit = (node) => {
        if (node.type === 'CallExpression' && node.callee.type === 'Identifier' && !isGuarded(node, awaitsIn)) {
          if (SETTER.test(node.callee.name)) {
            if (!reported.has(node)) {
              reported.add(node)
              context.report({ node, messageId: 'unguarded', data: { setter: node.callee.name, callback } })
            }
          } else {
            const local = resolve(node.callee)
            if (local) check(local, callback, seen)
          }
        }
        children(node, visit)
      }
      visit(fn.body)
    }

    return {
      CallExpression(node) {
        const { callee } = node
        const name = callee.type === 'Identifier' ? callee.name : callee.type === 'MemberExpression' ? callee.property.name : undefined
        const options = node.arguments[0]
        if (name !== 'useMutation' || options?.type !== 'ObjectExpression') return
        for (const property of options.properties) {
          if (property.type !== 'Property' || property.computed || !LATE_CALLBACKS.has(property.key.name)) continue
          const { value } = property
          const fn = FUNCTION.has(value.type) ? value : value.type === 'Identifier' ? resolve(value) : undefined
          if (fn) check(fn, property.key.name, new Set())
        }
      },
    }
  },
}

export default {
  meta: { name: 'telltail' },
  rules: { 'mutation-callback-setters': mutationCallbackSetters },
}
