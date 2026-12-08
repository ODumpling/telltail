import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { selectClass } from '@/components/alert-channels'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  authStateQuery,
  computedFieldsQuery,
  createComputedField,
  deleteComputedField,
  errorsFrom,
  maxComputedFields,
  updateComputedField,
  type ComputedField,
  type ComputedFieldInput,
  type ComputedFieldKind,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { useMounted } from '@/lib/use-mounted'

const namePattern = /^[A-Za-z_][A-Za-z0-9_]*$/

/**
 * Settings › Computed fields: named values worked out from each event when a query reads them (`$name`). Everyone sees
 * them; Editors create, edit and delete them.
 */
export function ComputedFieldsPage() {
  const { data, isPending, isError } = useQuery(computedFieldsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [editing, setEditing] = useState<ComputedField | 'new' | null>(null)
  const atLimit = (data?.length ?? 0) >= maxComputedFields

  return (
    <section aria-labelledby="computed-fields-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="computed-fields-heading" className="text-lg font-semibold tracking-tight">
            Computed fields
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            A computed field is worked out from each event when a query reads it, so it works on events already stored.
            Use it as <code className="font-mono">$name</code> anywhere a property goes: in searches, aggregates and{' '}
            <code className="font-mono">group by</code>, live tail, signals, dashboards and alert rules.
          </p>
        </div>
        {canEdit && editing === null && data && (
          <Button size="sm" disabled={atLimit} onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New field
          </Button>
        )}
      </div>

      {canEdit && atLimit && editing === null && (
        <p className="text-sm text-muted-foreground">There are {maxComputedFields} computed fields, the most there can be. Delete one to add another.</p>
      )}

      {editing !== null && (
        <FieldForm key={editing === 'new' ? 'new' : editing.id} field={editing === 'new' ? null : editing} onDone={() => setEditing(null)} />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading computed fields…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load computed fields. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No computed fields yet.{canEdit ? ' Add one to pick a value, such as a user name, out of your messages.' : ''}
        </p>
      ) : (
        <Table aria-label="Computed fields">
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Definition</TableHead>
              <TableHead>Holds</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((field) => (
              <FieldRow key={field.id} field={field} canEdit={canEdit} editing={editing !== null} onEdit={() => setEditing(field)} />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

const typeLabels = { text: 'Text', number: 'Number', property: 'Any value' } as const

/** After a change: the fields, and every event's values of them (event details), are out of date. */
function invalidateFields(queryClient: QueryClient) {
  return Promise.all([
    queryClient.invalidateQueries({ queryKey: computedFieldsQuery.queryKey }),
    queryClient.invalidateQueries({ queryKey: ['event-computed'] }),
  ])
}

function FieldRow({ field, canEdit, editing, onEdit }: { field: ComputedField; canEdit: boolean; editing: boolean; onEdit: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const remove = useMutation({
    mutationFn: () => deleteComputedField(field.id),
    onMutate: () => {
      if (mounted()) setError(null)
    },
    onError: (e) => mounted() && setError(errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.'),
    onSettled: () => invalidateFields(queryClient),
  })

  return (
    <TableRow>
      <TableCell className="align-top">
        <code className="font-mono font-medium">${field.name}</code>
        {field.description && <p className="mt-1 max-w-xs text-sm whitespace-normal text-muted-foreground">{field.description}</p>}
      </TableCell>
      <TableCell className="max-w-md align-top">
        {field.kind === 'regex' ? (
          <span className="text-sm whitespace-normal">
            <code className="font-mono break-all">{field.pattern}</code>
            <span className="text-muted-foreground"> on </span>
            <code className="font-mono">{field.source}</code>
          </span>
        ) : (
          <code className="font-mono text-sm break-all whitespace-normal">{field.expression}</code>
        )}
        {field.error && (
          <p role="alert" className="mt-1 text-sm whitespace-normal text-destructive">
            {field.error}
          </p>
        )}
      </TableCell>
      <TableCell className="align-top text-muted-foreground">
        {field.type ? typeLabels[field.type] : <Badge variant="destructive">Invalid</Badge>}
      </TableCell>
      <TableCell className="text-right align-top">
        {canEdit && (
          <div className="flex justify-end gap-2">
            <Button variant="outline" size="xs" disabled={editing || remove.isPending} aria-label={`Edit $${field.name}`} onClick={onEdit}>
              Edit
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={remove.isPending}
              aria-label={`Delete $${field.name}`}
              onClick={() => {
                if (window.confirm(`Delete the computed field $${field.name}? Queries that use it will stop working.`)) remove.mutate()
              }}
            >
              Delete
            </Button>
          </div>
        )}
        {error && (
          <p role="alert" className="mt-1 max-w-sm text-left text-xs whitespace-normal text-destructive">
            {error}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}

type FormState = { name: string; kind: ComputedFieldKind; source: string; pattern: string; expression: string; description: string }

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  const name = form.name.trim().replace(/^\$/, '')
  if (!namePattern.test(name) || name.length > 64)
    errors.name = 'Use 1–64 letters, digits and _, not starting with a digit (such as user_id).'
  if (form.kind === 'regex') {
    if (!form.source.trim()) errors.source = 'Enter the text property the pattern reads, such as @Message.'
    if (!form.pattern) errors.pattern = 'Enter a pattern, such as user=(\\w+).'
  } else if (!form.expression.trim()) errors.expression = 'Enter an expression, such as Bytes / 1024.'
  return errors
}

function FieldForm({ field, onDone }: { field: ComputedField | null; onDone: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: field?.name ?? '',
    kind: field?.kind ?? 'regex',
    source: field?.source ?? '@Message',
    pattern: field?.pattern ?? '',
    expression: field?.expression ?? '',
    description: field?.description ?? '',
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: ComputedFieldInput) => (field ? updateComputedField(field.id, input) : createComputedField(input)),
    onSuccess: () => {
      void invalidateFields(queryClient)
      if (mounted()) onDone()
    },
    onError: (error) => mounted() && setErrors(errorsFrom(error, 'Couldn’t save the field. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    save.mutate({
      name: form.name.trim().replace(/^\$/, ''),
      kind: form.kind,
      ...(form.kind === 'regex' ? { source: form.source.trim(), pattern: form.pattern } : { expression: form.expression.trim() }),
      description: form.description.trim() || null,
    })
  }

  const errorId = (name: string) => `${id}-${name}-error`
  const describedBy = (name: string, hint = false) =>
    [hint ? `${id}-${name}-hint` : null, errors[name] ? errorId(name) : null].filter(Boolean).join(' ') || undefined
  const control = (name: keyof FormState, label: string, input: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {input}
      {hint && (
        <p id={`${id}-${name}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {errors[name] && (
        <p id={errorId(name)} className="text-sm text-destructive">
          {errors[name]}
        </p>
      )}
    </div>
  )
  const text = (name: keyof FormState, placeholder: string, mono = true, hint = false) => (
    <Input
      id={`${id}-${name}`}
      value={form[name]}
      onChange={(e) => set(name, e.target.value)}
      placeholder={placeholder}
      className={mono ? 'font-mono' : undefined}
      autoComplete="off"
      spellCheck={false}
      aria-invalid={!!errors[name]}
      aria-describedby={describedBy(name, hint)}
    />
  )

  return (
    <form
      aria-label={field ? `Edit $${field.name}` : 'New computed field'}
      onSubmit={submit}
      noValidate
      className="flex max-w-3xl flex-col gap-4 rounded-md border p-4"
    >
      <div className="flex gap-3">
        <div className="flex-1">
          {control(
            'name',
            'Name',
            text('name', 'user', true, true),
            <>
              Used as <code className="font-mono">${form.name.trim().replace(/^\$/, '') || 'name'}</code> in queries. Names ignore case.
            </>,
          )}
        </div>
        {control(
          'kind',
          'Kind',
          <select
            id={`${id}-kind`}
            value={form.kind}
            onChange={(e) => set('kind', e.target.value as ComputedFieldKind)}
            className={`${selectClass} min-w-48`}
            aria-describedby={describedBy('kind')}
          >
            <option value="regex">Regular expression</option>
            <option value="expression">Expression</option>
          </select>,
        )}
      </div>

      {form.kind === 'regex' ? (
        <div className="flex gap-3">
          <div className="w-48">{control('source', 'Read from', text('source', '@Message'))}</div>
          <div className="flex-1">
            {control(
              'pattern',
              'Pattern',
              text('pattern', 'user=(\\w+)', true, true),
              <>
                The field is the first capturing group <code className="font-mono">(…)</code> of the first match, or the whole
                match without one; no value when it doesn’t match.
              </>,
            )}
          </div>
        </div>
      ) : (
        control(
          'expression',
          'Expression',
          text('expression', 'Bytes / 1024', true, true),
          <>
            A property (<code className="font-mono">Http.Route</code>) or a number or text expression, such as{' '}
            <code className="font-mono">if StatusCode &gt;= 500 then &apos;error&apos; else &apos;ok&apos;</code>. It can’t use
            another computed field.
          </>,
        )
      )}

      {control('description', 'Description (optional)', text('description', 'Who made the request', false))}

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" size="sm" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : field ? 'Save' : 'Create'}
        </Button>
        <Button type="button" variant="ghost" size="sm" onClick={onDone}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
