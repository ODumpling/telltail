import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, RotateCcw, Trash2 } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  apiKeysQuery,
  errorsFrom,
  redactionQuery,
  saveApiKeyRedaction,
  saveRedaction,
  type ApiKey,
  type RedactionAction,
  type RedactionRule,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

const defaultScope = 'defaults'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

export function RedactionPage() {
  const id = useId()
  const redaction = useQuery(redactionQuery)
  const keys = useQuery(apiKeysQuery)
  const [scope, setScope] = useState(defaultScope)
  const activeKeys = (keys.data ?? []).filter((k) => !k.revokedAt)
  const key = activeKeys.find((k) => String(k.id) === scope)

  return (
    <section aria-labelledby="redaction-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="redaction-heading" className="text-lg font-semibold tracking-tight">
          Redaction
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Properties whose name matches a rule are masked or dropped when events and spans arrive, before they are stored,
          including keys nested in a property’s value. A masked or dropped value is also removed from the message and
          exception. Names are matched case-insensitively; <code className="font-mono">*</code> matches any run of
          characters and <code className="font-mono">?</code> one character.
        </p>
      </div>

      <div className="flex max-w-xl flex-col gap-2">
        <Label htmlFor={`${id}-scope`}>Rules for</Label>
        <select id={`${id}-scope`} value={scope} onChange={(e) => setScope(e.target.value)} className={selectClass}>
          <option value={defaultScope}>All ingest (default rules)</option>
          {activeKeys.map((k) => (
            <option key={k.id} value={String(k.id)}>
              API key: {k.title}
            </option>
          ))}
        </select>
        <p className="text-sm text-muted-foreground">
          {key
            ? 'Rules for events sent with this key. They override the default rules for the names they match; Keep exempts a name from them.'
            : 'Applied to everything ingested, with or without a key.'}
        </p>
      </div>

      {redaction.isPending ? (
        <p className="text-sm text-muted-foreground">Loading redaction rules…</p>
      ) : redaction.isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load redaction rules. Check that the server is running, then reload.
        </p>
      ) : key ? (
        <RulesForm key={`key-${key.id}`} rules={key.redactionRules} keyRules apiKey={key} />
      ) : (
        <RulesForm key={defaultScope} rules={redaction.data.rules} builtIn={redaction.data.defaults} />
      )}
    </section>
  )
}

function RulesForm({
  rules: saved,
  builtIn,
  keyRules = false,
  apiKey,
}: {
  rules: RedactionRule[]
  builtIn?: RedactionRule[]
  keyRules?: boolean
  apiKey?: ApiKey
}) {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const [rules, setRules] = useState(saved)
  const [errors, setErrors] = useState<Record<string, string>>({})

  const save = useMutation({
    mutationFn: async (next: RedactionRule[]) => {
      if (apiKey) {
        await saveApiKeyRedaction(apiKey.id, next)
        await queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey })
      } else {
        queryClient.setQueryData(redactionQuery.queryKey, await saveRedaction(next))
      }
    },
    onSuccess: () => setErrors({}),
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t save. Try again.'))
    },
  })

  function update(next: RedactionRule[]) {
    setRules(next)
    save.reset()
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = rules.map((r) => ({ ...r, pattern: r.pattern.trim() }))
    const local: Record<string, string> = {}
    next.forEach((r, i) => {
      if (!r.pattern) local[`rules[${i}]`] = 'Enter a property name or glob.'
    })
    setErrors(local)
    if (Object.keys(local).length === 0) save.mutate(next)
  }

  const actions: RedactionAction[] = keyRules ? ['mask', 'drop', 'keep'] : ['mask', 'drop']

  return (
    <form aria-label="Redaction rules" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      {rules.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          {keyRules ? 'No rules of its own: the default rules apply.' : 'No rules: nothing is redacted.'}
        </p>
      ) : (
        <ul className="flex flex-col gap-2">
          {rules.map((rule, i) => {
            const error = errors[`rules[${i}]`]
            return (
              <li key={i} className="flex flex-col gap-1">
                <div className="flex items-center gap-2">
                  <Input
                    aria-label={`Pattern ${i + 1}`}
                    value={rule.pattern}
                    onChange={(e) => update(rules.map((r, j) => (j === i ? { ...r, pattern: e.target.value } : r)))}
                    placeholder="*password*"
                    className="flex-1 font-mono"
                    aria-invalid={!!error}
                    aria-describedby={error ? `${id}-rule-${i}-error` : undefined}
                  />
                  <select
                    aria-label={`Action ${i + 1}`}
                    value={rule.action}
                    onChange={(e) =>
                      update(rules.map((r, j) => (j === i ? { ...r, action: e.target.value as RedactionAction } : r)))
                    }
                    className={selectClass}
                  >
                    {actions.map((action) => (
                      <option key={action} value={action}>
                        {action === 'mask' ? 'Mask' : action === 'drop' ? 'Drop' : 'Keep'}
                      </option>
                    ))}
                  </select>
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon"
                    aria-label={`Remove rule ${i + 1}`}
                    onClick={() => update(rules.filter((_, j) => j !== i))}
                  >
                    <Trash2 aria-hidden />
                  </Button>
                </div>
                {error && (
                  <p id={`${id}-rule-${i}-error`} className="text-sm text-destructive">
                    {error}
                  </p>
                )}
              </li>
            )
          })}
        </ul>
      )}

      <div className="flex flex-wrap gap-2">
        <Button type="button" variant="outline" size="sm" onClick={() => update([...rules, { pattern: '', action: 'mask' }])}>
          <Plus aria-hidden />
          Add rule
        </Button>
        {builtIn && (
          <Button type="button" variant="outline" size="sm" onClick={() => update(builtIn)}>
            <RotateCcw aria-hidden />
            Restore defaults
          </Button>
        )}
      </div>

      {(errors.form ?? errors.rules) && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form ?? errors.rules}
        </p>
      )}

      <div className="flex items-center gap-3">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        {save.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved. New events use these rules; stored events are not changed.
          </p>
        )}
      </div>
    </form>
  )
}
