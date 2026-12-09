import { RuleTester } from 'oxlint/plugins-dev'
import { describe, it } from 'vitest'
import plugin from './telltail.js'

RuleTester.describe = describe
RuleTester.it = it

const component = (body) => `function Form({ onDone, setParentError }) {
  const mounted = useMounted()
  const [error, setError] = useState(null)
  const [, updateError] = useState(null)
  const [state, dispatch] = useReducer(reducer, null)
  ${body}
}`
const unguarded = (setter = 'setError', callback = 'onError') => ({ messageId: 'unguarded', data: { setter, callback } })
const passed = (setter = 'setError', callback = 'onError') => ({ messageId: 'passed', data: { setter, callback } })
const invalid = (body, ...errors) => ({ code: component(body), errors: errors.length > 0 ? errors : [unguarded()] })

new RuleTester({ languageOptions: { parserOptions: { lang: 'ts' } } }).run('mutation-callback-setters', plugin.rules['mutation-callback-setters'], {
  valid: [
    // Guards.
    component(`useMutation({ mutationFn, onError: (e) => { if (mounted()) setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => mounted() && setError(e) })`),
    component(`useMutation({ mutationFn, onError: (e) => (mounted() ? setError(e) : undefined) })`),
    component(`useMutation({ mutationFn, onError: (e) => (!mounted() ? undefined : setError(e)) })`),
    component(`useMutation({ mutationFn, onError: (e) => !mounted() || setError(e) })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted()) return; setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted() || !e) return; setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted()) throw e; setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted()) { log(e) } else { setError(e) } } })`),
    component(`useMutation({ mutationFn, onSettled: () => { if (mounted() && ready) setError(null) } })`),
    component(`useMutation({ mutationFn, onError: async (e) => { await reload(); if (mounted()) setError(e) } })`),
    // An await in a branch that returns never comes before the setter.
    component(`useMutation({ mutationFn, onError: async (e) => { if (!mounted()) return; if (gone) { await reload(); return } setError(e) } })`),
    // A form's parent hands it \`stillOpen()\`, which checks the parent's own \`mounted()\`.
    component(`useMutation({ mutationFn, onError: (e) => { if (!stillOpen()) return onDone(e); setError(e) } })`),
    // Setters by binding: renamed and \`useReducer\`'s dispatch, guarded.
    component(`useMutation({ mutationFn, onError: (e) => { if (mounted()) { updateError(e); dispatch({ type: 'failed' }) } } })`),
    // Not setters: globals, imports and helpers named set*, and a parent's callbacks (the parent guards its own).
    component(`useMutation({ mutationFn, onError: (e) => { setTimeout(retry, 10); setDefaultWorkspace(null) } })`),
    component(`const setFailure = (e) => { if (mounted()) setError(e) }
  useMutation({ mutationFn, onError: (e) => setFailure(e) })`),
    component(`useMutation({ mutationFn, onError: (e) => { onDone(e); setParentError(e) }, onSettled: onDone })`),
    // A local helper called where the component is known mounted, setting state before its first await.
    component(`function show(e) { setError(e) }
  useMutation({ mutationFn, onError: (e) => { if (mounted()) show(e) } })`),
    component(`const fail = useCallback((e) => { if (mounted()) setError(e) }, [])
  useMutation({ mutationFn, onError: fail })`),
    // onSuccess (and onMutate): a throw there runs onError, and mutate() swallows the rest.
    component(`useMutation({ mutationFn, onSuccess: setError, onMutate: () => setError(null) })`),
    // Callbacks passed to mutate() run only while the component is subscribed, so only while it's mounted.
    component(`mutation.mutate(input, { onError: (e) => setError(e) })`),
  ],
  invalid: [
    invalid(`useMutation({ mutationFn, onError: (e) => setError(e) })`),
    invalid(`useMutation({ mutationFn, onSettled: () => { setError(null) } })`, unguarded('setError', 'onSettled')),
    invalid(`useMutation({ mutationFn, onError: function (e) { setError(e) } })`),
    invalid(`useMutation({ mutationFn, onError(e) { setError(e) } })`),
    invalid(`useMutation({ mutationFn, 'onError': (e) => setError(e) })`),
    // Setters by binding, whatever their name.
    invalid(`useMutation({ mutationFn, onError: (e) => updateError(e) })`, unguarded('updateError')),
    invalid(`useMutation({ mutationFn, onError: () => dispatch({ type: 'failed' }) })`, unguarded('dispatch')),
    invalid(`const [, set] = React.useState(); useMutation({ mutationFn, onError: (e) => set(e) })`, unguarded('set')),
    // A setter passed on can run at any time.
    invalid(`useMutation({ mutationFn, onError: setError })`, passed()),
    invalid(`useMutation({ mutationFn, onError: (e) => { if (mounted()) format(e).then(setError) } })`, passed()),
    invalid(`useMutation({ mutationFn, onError: ready ? setError : undefined })`, passed()),
    // A shared callback, or a local helper it calls, is followed whatever its name.
    invalid(`const onError = (e) => setError(e)
  useMutation({ mutationFn, onError })
  useMutation({ mutationFn: other, onError })`),
    invalid(`function show(e) { setError(e) }
  useMutation({ mutationFn, onError: (e) => show(e) })`),
    invalid(`const setFailure = (e) => setError(e)
  useMutation({ mutationFn, onError: (e) => setFailure(e) })`),
    invalid(`const fail = useCallback((e) => setError(e), [])
  useMutation({ mutationFn, onError: fail })`),
    invalid(`useMutation({ mutationFn, onError: ((e) => setError(e)) as (e: Error) => void })`),
    // Options built outside the call.
    invalid(`const options = { mutationFn, onError: (e) => setError(e) }
  useMutation(options)`),
    invalid(`useMutation(mutationOptions({ mutationFn, onError: (e) => setError(e) }))`),
    invalid(`const base = { onError: (e) => setError(e) }
  useMutation({ ...base, mutationFn })`),
    // The component can unmount during an await, after the guard said it was there.
    invalid(`useMutation({ mutationFn, onError: async (e) => { if (!mounted()) return; await reload(); setError(e) } })`),
    invalid(`useMutation({ mutationFn, onError: async (e) => { if (mounted()) { await reload(); setError(e) } } })`),
    invalid(`useMutation({ mutationFn, onError: async (e) => { if (!mounted()) return; setError(await format(e)) } })`),
    invalid(`useMutation({ mutationFn, onError: async (e) => { if (!mounted()) return; for await (const line of lines) setError(line) } })`),
    // …including inside a helper called under a guard.
    invalid(`async function handle(e) { await reload(); setError(e) }
  useMutation({ mutationFn, onError: (e) => { if (mounted()) void handle(e) } })`),
    // A nested callback runs later than the guard around it.
    invalid(`useMutation({ mutationFn, onError: (e) => { if (mounted()) reload().then(() => setError(e)) } })`),
    // Only the guard's mounted branch is covered, and only an exact guard name counts.
    invalid(`useMutation({ mutationFn, onError: (e) => { if (mounted()) {} else setError(e) } })`),
    invalid(`useMutation({ mutationFn, onError: (e) => { if (ready) setError(e) } })`),
    invalid(`useMutation({ mutationFn, onError: (e) => { if (unmounted()) setError(e) } })`),
    invalid(`useMutation({ mutationFn, onError: (e) => { if (isUnmounted()) setError(e) } })`),
  ],
})
