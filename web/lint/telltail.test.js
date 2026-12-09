import { RuleTester } from 'oxlint/plugins-dev'
import { describe, it } from 'vitest'
import plugin from './telltail.js'

RuleTester.describe = describe
RuleTester.it = it

const component = (body) => `function Form({ onDone }) {
  const mounted = useMounted()
  const [error, setError] = useState(null)
  ${body}
}`
const unguarded = (setter = 'setError', callback = 'onError') => ({ messageId: 'unguarded', data: { setter, callback } })

new RuleTester().run('mutation-callback-setters', plugin.rules['mutation-callback-setters'], {
  valid: [
    component(`useMutation({ mutationFn, onError: (e) => { if (mounted()) setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => mounted() && setError(e) })`),
    component(`useMutation({ mutationFn, onError: (e) => (mounted() ? setError(e) : undefined) })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted()) return; setError(e) } })`),
    component(`useMutation({ mutationFn, onError: (e) => { if (!mounted() || !e) return; setError(e) } })`),
    component(`useMutation({ mutationFn, onSettled: () => { if (mounted() && ready) setError(null) } })`),
    component(`useMutation({ mutationFn, onError: async (e) => { await reload(); if (mounted()) setError(e) } })`),
    // A form's parent hands it `stillOpen()`, which checks the parent's own `mounted()`.
    component(`useMutation({ mutationFn, onError: (e) => { if (!stillOpen()) return onDone(e); setError(e) } })`),
    // A parent's callback isn't gated on this component's mount: the parent guards its own setters.
    component(`useMutation({ mutationFn, onError: (e) => onDone(e), onSettled: onDone })`),
    // onSuccess (and onMutate): a throw there runs onError, and mutate() swallows the rest.
    component(`useMutation({ mutationFn, onSuccess: () => setError(null), onMutate: () => setError(null) })`),
    // Callbacks passed to mutate() run only while the component is subscribed, so only while it's mounted.
    component(`mutation.mutate(input, { onError: (e) => setError(e) })`),
    component(`const fail = (e) => { if (mounted()) setError(e) }
  useMutation({ mutationFn, onError: fail })`),
  ],
  invalid: [
    { code: component(`useMutation({ mutationFn, onError: (e) => setError(e) })`), errors: [unguarded()] },
    { code: component(`useMutation({ mutationFn, onSettled: () => { setError(null) } })`), errors: [unguarded('setError', 'onSettled')] },
    { code: component(`useMutation({ mutationFn, onError: function (e) { setError(e) } })`), errors: [unguarded()] },
    // A shared callback, or a local helper it calls, is followed.
    {
      code: component(`const onError = (e) => setError(e)
  useMutation({ mutationFn, onError })
  useMutation({ mutationFn: other, onError })`),
      errors: [unguarded()],
    },
    {
      code: component(`function show(e) { setError(e) }
  useMutation({ mutationFn, onError: (e) => show(e) })`),
      errors: [unguarded()],
    },
    // The component can unmount during an await, after the guard said it was there.
    { code: component(`useMutation({ mutationFn, onError: async (e) => { if (!mounted()) return; await reload(); setError(e) } })`), errors: [unguarded()] },
    { code: component(`useMutation({ mutationFn, onError: async (e) => { if (mounted()) { await reload(); setError(e) } } })`), errors: [unguarded()] },
    // A nested callback runs later than the guard around it.
    { code: component(`useMutation({ mutationFn, onError: (e) => { if (mounted()) reload().then(() => setError(e)) } })`), errors: [unguarded()] },
    // Only the guard's true branch is covered.
    { code: component(`useMutation({ mutationFn, onError: (e) => { if (mounted()) {} else setError(e) } })`), errors: [unguarded()] },
    { code: component(`useMutation({ mutationFn, onError: (e) => { if (ready) setError(e) } })`), errors: [unguarded()] },
  ],
})
