import { useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { QueryEditor } from '@/components/query-editor'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  authStateQuery,
  createRollup,
  deleteRollup,
  errorsFrom,
  maxRollups,
  rebuildRollup,
  rollupsQuery,
  updateRollup,
  type Rollup,
  type RollupInput,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatBytes, formatCount, formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** How often the list is read again while a rollup is still catching up (or failing), to show how far it has got. */
const buildingRefresh = 10_000

/**
 * One opened form, with its own id (the form's `key`): a save that settles after its form was closed (or another opened)
 * leaves the form shown now alone.
 */
type Opening = { id: number; rollup: Rollup | null }

/**
 * Settings › Rollups: per-bucket counts, sums, minimums and maximums of a `select` query that long-range queries (dashboard
 * panels, the query page) read instead of every event. Everyone sees them and how far each is built; Editors create,
 * edit, rebuild and delete them.
 */
export function RollupsPage() {
  const { data, isPending, isError } = useQuery({
    ...rollupsQuery,
    refetchInterval: (query) =>
      query.state.data?.some((r) => r.status === 'pending' || r.status === 'building' || r.status === 'failing') ? buildingRefresh : false,
  })
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const mounted = useMounted()
  const openings = useRef(0)
  const [editing, setEditing] = useState<Opening | null>(null)
  // A save that failed after its form was closed: said here, as the form is gone.
  const [failedLate, setFailedLate] = useState<string | null>(null)
  const atLimit = (data?.length ?? 0) >= maxRollups
  const open = (rollup: Rollup | null) => {
    setFailedLate(null)
    setEditing({ id: ++openings.current, rollup })
  }
  const close = (from: Opening) => {
    if (mounted()) setEditing((shown) => (shown?.id === from.id ? null : shown))
  }
  const failLate = (from: Opening, message: string) => {
    if (mounted()) setFailedLate(`Couldn’t save the rollup${from.rollup ? ` ${from.rollup.name}` : ''}: ${message}`)
  }

  return (
    <section aria-labelledby="rollups-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="rollups-heading" className="text-lg font-semibold tracking-tight">
            Rollups
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            A rollup keeps a <code className="font-mono">select</code> query’s counts, sums, minimums, maximums and averages
            per time bucket. A <code className="font-mono">select</code> that it covers (its filter, plus any conditions on its
            keys; some of its <code className="font-mono">group by</code> keys; buckets of its interval or a multiple) reads its
            buckets instead of every event, and the newest events for the rest. Its buckets still count events retention has
            deleted since. Dashboard panels and query results read from one say so.
          </p>
        </div>
        {canEdit && editing === null && data && (
          <Button size="sm" disabled={atLimit} onClick={() => open(null)}>
            <Plus aria-hidden />
            New rollup
          </Button>
        )}
      </div>

      {canEdit && atLimit && editing === null && (
        <p className="text-sm text-muted-foreground">There are {maxRollups} rollups, the most there can be. Delete one to add another.</p>
      )}

      {failedLate && (
        <p role="alert" className="text-sm text-destructive">
          {failedLate}
        </p>
      )}

      {editing !== null && (
        <RollupForm
          key={editing.id}
          rollup={editing.rollup}
          onDone={() => close(editing)}
          onFailedLate={(message) => failLate(editing, message)}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading rollups…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load rollups. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No rollups yet.{canEdit ? ' Add one for the queries your long-range dashboards run.' : ''}
        </p>
      ) : (
        <Table aria-label="Rollups">
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Query</TableHead>
              <TableHead>Interval</TableHead>
              <TableHead>Kept</TableHead>
              <TableHead>Size</TableHead>
              <TableHead>Status</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((rollup) => (
              <RollupRow key={rollup.id} rollup={rollup} canEdit={canEdit} editing={editing !== null} onEdit={() => open(rollup)} />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

const kept = (days: number | null) => (days === null ? 'For good' : days === 1 ? '1 day' : `${days} days`)

function Size({ rollup }: { rollup: Rollup }) {
  if (rollup.rows === null || rollup.bytes === null) return <span className="text-muted-foreground">–</span>
  return (
    <span className="text-sm whitespace-normal">
      {formatBytes(rollup.bytes)}
      <span className="mt-1 block text-xs text-muted-foreground">{rollup.rows === 1 ? '1 row' : `${formatCount(rollup.rows)} rows`}</span>
      {rollup.large && (
        <span role="note" className="mt-1 block max-w-xs text-xs text-amber-700 dark:text-amber-400">
          Large: fewer group-by keys, a longer interval or a shorter Keep for would make it smaller.
        </span>
      )}
    </span>
  )
}

function Status({ rollup }: { rollup: Rollup }) {
  switch (rollup.status) {
    case 'error':
      return <Badge variant="destructive">Invalid</Badge>
    case 'failing':
      return (
        <span className="text-sm whitespace-normal">
          <Badge variant="destructive">Failing</Badge>
          {rollup.builtTo && <span className="mt-1 block text-xs text-muted-foreground">Built to {formatDateTime(rollup.builtTo)}</span>}
        </span>
      )
    case 'pending':
      return <span className="text-muted-foreground">Not started</span>
    case 'building':
    case 'ready':
      return (
        <span className="text-sm whitespace-normal">
          <Badge variant={rollup.status === 'ready' ? 'secondary' : 'outline'}>{rollup.status === 'ready' ? 'Ready' : 'Building'}</Badge>
          {rollup.builtTo && <span className="mt-1 block text-xs text-muted-foreground">Built to {formatDateTime(rollup.builtTo)}</span>}
        </span>
      )
  }
}

function RollupRow({ rollup, canEdit, editing, onEdit }: { rollup: Rollup; canEdit: boolean; editing: boolean; onEdit: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const invalidate = () => queryClient.invalidateQueries({ queryKey: rollupsQuery.queryKey })
  const remove = useMutation({
    mutationFn: () => deleteRollup(rollup.id),
    onMutate: () => setError(null),
    onError: (e) => {
      if (mounted()) setError(errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.')
    },
    onSettled: invalidate,
  })
  const rebuild = useMutation({
    mutationFn: () => rebuildRollup(rollup.id),
    onMutate: () => setError(null),
    onError: (e) => {
      if (mounted()) setError(errorsFrom(e, 'Couldn’t rebuild. Try again.').form ?? 'Couldn’t rebuild. Try again.')
    },
    onSettled: invalidate,
  })
  const busy = remove.isPending || rebuild.isPending

  return (
    <TableRow>
      <TableCell className="align-top">
        <span className="font-medium">{rollup.name}</span>
        {rollup.managed && (
          <Badge variant="outline" className="ml-2" title="Declared in the template directory applied at startup: a start that applies it sets this rollup back to what it declares.">
            Managed by startup templates
          </Badge>
        )}
        {rollup.description && <p className="mt-1 max-w-xs text-sm whitespace-normal text-muted-foreground">{rollup.description}</p>}
      </TableCell>
      <TableCell className="max-w-md align-top">
        <code className="font-mono text-sm break-all whitespace-normal">{rollup.query}</code>
        {rollup.error && (
          <p role="alert" className="mt-1 text-sm whitespace-normal text-destructive">
            {rollup.status === 'failing' ? `Building it failed (tried again shortly): ${rollup.error}` : rollup.error}
          </p>
        )}
      </TableCell>
      <TableCell className="align-top font-mono">{rollup.interval}</TableCell>
      <TableCell className="align-top text-muted-foreground">{kept(rollup.retainDays)}</TableCell>
      <TableCell className="align-top">
        <Size rollup={rollup} />
      </TableCell>
      <TableCell className="align-top">
        <Status rollup={rollup} />
      </TableCell>
      <TableCell className="text-right align-top">
        {canEdit && (
          <div className="flex justify-end gap-2">
            <Button variant="outline" size="xs" disabled={editing || busy} aria-label={`Edit ${rollup.name}`} onClick={onEdit}>
              Edit
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy || rollup.status === 'error'}
              aria-label={`Rebuild ${rollup.name}`}
              onClick={() => {
                if (window.confirm(`Rebuild the rollup ${rollup.name} from the events stored now? Its buckets older than the events kept are lost.`))
                  rebuild.mutate()
              }}
            >
              Rebuild
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy}
              aria-label={`Delete ${rollup.name}`}
              onClick={() => {
                if (
                  window.confirm(
                    `Delete the rollup ${rollup.name}? Queries read the events instead, and its buckets are deleted.${rollup.managed ? ' It is managed by startup templates: the next start creates it again, unless the template directory no longer declares it.' : ''}`,
                  )
                )
                  remove.mutate()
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

type FormState = { name: string; query: string; interval: string; retainDays: string; description: string }

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.name.trim()) errors.name = 'Enter a name.'
  if (!form.query.trim()) errors.query = 'Enter a select query, such as select count(*) group by @Level.'
  if (!/^\s*\d+\s*[mhd]\s*$/i.test(form.interval)) errors.interval = 'Use a whole number of minutes, hours or a day, from 1m to 1d (such as 5m or 1h).'
  const days = form.retainDays.trim()
  if (days && !/^\d+$/.test(days)) errors.retainDays = 'Enter a whole number of days, or leave it empty to keep the buckets for good.'
  return errors
}

/**
 * Creates or edits a rollup. `onDone` closes it (after a save, even one that outlived the form: the parent checks it's
 * still the form shown); `onFailedLate` reports a save that failed after the form was closed.
 */
function RollupForm({ rollup, onDone, onFailedLate }: { rollup: Rollup | null; onDone: () => void; onFailedLate: (message: string) => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: rollup?.name ?? '',
    query: rollup?.query ?? 'select count(*) group by @Level',
    interval: rollup?.interval ?? '5m',
    retainDays: rollup?.retainDays?.toString() ?? '',
    description: rollup?.description ?? '',
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: RollupInput) => (rollup ? updateRollup(rollup.id, input) : createRollup(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: rollupsQuery.queryKey })
      onDone()
    },
    onError: (error) => {
      const errors = errorsFrom(error, 'Couldn’t save the rollup. Try again.')
      if (mounted()) setErrors(errors)
      else onFailedLate(errors.form ?? Object.values(errors)[0] ?? 'Try again.')
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    const days = form.retainDays.trim()
    save.mutate({
      name: form.name.trim(),
      query: form.query.trim(),
      interval: form.interval.replace(/\s/g, '').toLowerCase(),
      retainDays: days ? Number(days) : null,
      description: form.description.trim() || null,
    })
  }

  const errorId = (name: string) => `${id}-${name}-error`
  const describedBy = (name: string, hint = false) =>
    [hint ? `${id}-${name}-hint` : null, errors[name] ? errorId(name) : null].filter(Boolean).join(' ') || undefined
  const control = (name: keyof FormState, label: string, input: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={name === 'query' ? undefined : `${id}-${name}`}>{label}</Label>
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
  const text = (name: Exclude<keyof FormState, 'query'>, placeholder: string, { mono = false, hint = false, inputMode }: { mono?: boolean; hint?: boolean; inputMode?: 'numeric' } = {}) => (
    <Input
      id={`${id}-${name}`}
      value={form[name]}
      onChange={(e) => set(name, e.target.value)}
      placeholder={placeholder}
      className={mono ? 'font-mono' : undefined}
      inputMode={inputMode}
      autoComplete="off"
      spellCheck={false}
      aria-invalid={!!errors[name]}
      aria-describedby={describedBy(name, hint)}
    />
  )

  return (
    <form aria-label={rollup ? `Edit ${rollup.name}` : 'New rollup'} onSubmit={submit} noValidate className="flex max-w-3xl flex-col gap-4 rounded-md border p-4">
      {control('name', 'Name', text('name', 'Requests by level'))}

      {control(
        'query',
        'Query',
        <QueryEditor
          label="Query"
          value={form.query}
          onChange={(query) => set('query', query)}
          onSubmit={() => undefined}
          error={null}
          invalid={!!errors.query}
          placeholder="select count(*) group by @Level"
          describedBy={describedBy('query', true)}
        />,
        <>
          A <code className="font-mono">select</code> of <code className="font-mono">count</code>,{' '}
          <code className="font-mono">sum</code>, <code className="font-mono">min</code>, <code className="font-mono">max</code> or{' '}
          <code className="font-mono">avg</code>, with an optional <code className="font-mono">where</code> and up to 7{' '}
          <code className="font-mono">group by</code> keys. Not percentiles or distinct counts, whose buckets can’t be added up.
        </>,
      )}

      <div className="flex gap-3">
        <div className="w-40">
          {control('interval', 'Interval', text('interval', '5m', { mono: true, hint: true }), 'The bucket width, 1m to 1d.')}
        </div>
        <div className="flex-1">
          {control(
            'retainDays',
            'Keep for (days, optional)',
            text('retainDays', 'For good', { hint: true, inputMode: 'numeric' }),
            'Buckets outlive the events they count: they keep answering after retention deletes those events.',
          )}
        </div>
      </div>

      {control('description', 'Description (optional)', text('description', 'For the Requests dashboard'))}

      {rollup?.managed && (
        <p role="note" className="text-sm text-amber-700 dark:text-amber-400">
          Managed by startup templates: changes made here are overwritten by the next start that applies them. Change it in the template directory instead.
        </p>
      )}

      {rollup && (
        <p className="text-sm text-muted-foreground">Changing the query or interval builds the rollup again from the events stored now.</p>
      )}

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" size="sm" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : rollup ? 'Save' : 'Create'}
        </Button>
        <Button type="button" variant="ghost" size="sm" onClick={onDone}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
