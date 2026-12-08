import { useId, useState, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { Pencil, Plus, Trash2 } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Textarea } from '@/components/ui/textarea'
import {
  addToWorkspace,
  authStateQuery,
  createSignal,
  deleteSignal,
  errorsFrom,
  signalsQuery,
  updateSignal,
  workspacesQuery,
  type Signal,
  type Workspace,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { arrangeSignals, describeSignals, groupNames, maxSelectedSignals } from '@/lib/signals'
import { savedQueryLink, useWorkspace } from '@/lib/workspaces'
import { useMounted } from '@/lib/use-mounted'

/**
 * Saved, shared filters beside the Events list, ungrouped ones first, then under each group's heading. Checking several
 * narrows the list (and the filter box) to events matching any checked signal of each group and every checked ungrouped
 * one, up to {@link maxSelectedSignals}; a status line says how they combine. Editors create, edit and delete them; a
 * new one starts from the current filter. In a workspace, only its signals are listed (and any selected), then its
 * saved queries; a new signal joins the workspace when the user may change it.
 */
export function SignalsSidebar({
  className,
  selected,
  onToggle,
  currentFilter,
}: {
  className?: string
  selected: number[]
  onToggle: (id: number) => void
  currentFilter: string
}) {
  const mounted = useMounted()
  const { data: all, isPending, isError } = useQuery(signalsQuery)
  const { current: workspace, choose } = useWorkspace()
  const signals = workspace && all ? all.filter((s) => workspace.signalIds.includes(s.id) || selected.includes(s.id)) : all
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  // 'new', a signal id being edited, or null.
  const [editingState, setEditing] = useState<'new' | number | null>(null)
  // A signal deleted meanwhile (by someone else) is no longer being edited.
  const editing = typeof editingState === 'number' && signals && !signals.some((s) => s.id === editingState) ? null : editingState
  const full = selected.length >= maxSelectedSignals
  const queryClient = useQueryClient()
  const remove = useMutation({
    mutationFn: (id: number) => deleteSignal(id),
    // A signal an alert rule uses is refused (409) with the rules' names.
    onError: (e) => mounted() && setRemoveError(errorsFrom(e, 'Couldn’t delete the signal. Try again.').form ?? 'Couldn’t delete the signal. Try again.'),
    onMutate: () => {
      if (mounted()) setRemoveError(null)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: signalsQuery.queryKey })
      // Workspaces drop a deleted signal.
      void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
    },
  })
  const [removeError, setRemoveError] = useState<string | null>(null)
  const savedQueriesHeading = useId()
  const combination = all ? describeSignals(all.filter((s) => selected.includes(s.id))) : undefined
  const arranged = signals ? arrangeSignals(signals) : undefined
  const groups = all ? groupNames(all) : []
  const item = (signal: Signal) =>
    editing === signal.id ? (
      <li key={signal.id}>
        <SignalForm initial={signal} workspace={null} groups={groups} onDone={() => setEditing(null)} />
      </li>
    ) : (
      <SignalItem
        key={signal.id}
        signal={signal}
        checked={selected.includes(signal.id)}
        disabled={full && !selected.includes(signal.id)}
        canEdit={canEdit && editing === null}
        onToggle={() => onToggle(signal.id)}
        onEdit={() => setEditing(signal.id)}
        onDelete={() => {
          if (window.confirm(`Delete the signal “${signal.title}” for everyone?`)) remove.mutate(signal.id)
        }}
      />
    )

  return (
    <aside aria-labelledby="signals-heading" className={`flex w-56 shrink-0 flex-col gap-2 overflow-y-auto ${className ?? ''}`}>
      <div className="flex h-8 items-center justify-between">
        <h2 id="signals-heading" className="text-sm font-medium">
          Signals
        </h2>
        {canEdit && editing === null && (
          <Button variant="ghost" size="icon-sm" aria-label="New signal" title="New signal" onClick={() => setEditing('new')}>
            <Plus aria-hidden />
          </Button>
        )}
      </div>
      {selected.length > maxSelectedSignals ? (
        <p role="alert" className="text-sm text-destructive">
          {selected.length} signals are selected; at most {maxSelectedSignals} combine into one search. Clear some to search again.
        </p>
      ) : (
        full && (
          <p role="status" className="text-sm text-muted-foreground">
            {maxSelectedSignals} signals selected, the most one search combines. Clear one to choose another.
          </p>
        )
      )}
      {combination && (
        <p
          aria-live="polite"
          className="text-xs break-words text-muted-foreground"
          title="Checked signals in one group: any of them; the groups: all of them"
        >
          <span className="sr-only">Selected signals: </span>
          {combination}
        </p>
      )}
      {editing === 'new' && (
        <SignalForm initial={{ title: '', filter: currentFilter, group: null }} workspace={workspace} groups={groups} onDone={() => setEditing(null)} />
      )}
      {workspace && all && (
        <p role="status" className="text-xs text-muted-foreground">
          {workspace.title}: {workspace.signalIds.length} of {all.length} signals.{' '}
          <Button variant="link" size="sm" className="h-auto p-0 text-xs" onClick={() => choose(null)}>
            Show all
          </Button>
        </p>
      )}
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading signals…</p>
      ) : isError ? (
        <p className="text-sm text-destructive">Couldn’t load signals.</p>
      ) : signals!.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          {workspace ? 'This workspace has no signals.' : `No signals yet.${canEdit ? ' Save a filter as a signal to reuse it.' : ''}`}
        </p>
      ) : (
        <>
          {arranged!.ungrouped.length > 0 && <ul className="flex flex-col gap-0.5">{arranged!.ungrouped.map(item)}</ul>}
          {arranged!.groups.map((group) => (
            <SignalGroupList key={group.key} name={group.name}>
              {group.signals.map(item)}
            </SignalGroupList>
          ))}
        </>
      )}
      {removeError && (
        <p role="alert" className="text-sm text-destructive">
          {removeError}
        </p>
      )}
      {workspace && workspace.queries.length > 0 && (
        <section aria-labelledby={savedQueriesHeading} className="mt-2 flex flex-col gap-1">
          <h2 id={savedQueriesHeading} className="text-sm font-medium">
            Saved queries
          </h2>
          <ul className="flex flex-col gap-0.5">
            {workspace.queries.map((query, i) => (
              <li key={i}>
                <Link
                  {...savedQueryLink(query)}
                  title={query.query}
                  className="block truncate rounded-md px-2 py-1.5 text-sm hover:bg-muted/50"
                >
                  {query.title}
                  {query.kind === 'traces' && <span className="text-muted-foreground"> (traces)</span>}
                </Link>
              </li>
            ))}
          </ul>
        </section>
      )}
    </aside>
  )
}

/** A group's heading and its signals (any of them match when several are checked). */
function SignalGroupList({ name, children }: { name: string; children: ReactNode }) {
  const id = useId()
  return (
    <section aria-labelledby={id} className="flex flex-col gap-0.5">
      <h3 id={id} className="truncate px-2 pt-1 text-xs font-medium text-muted-foreground" title={`${name}: checked signals in this group match any of them`}>
        {name}
      </h3>
      <ul className="flex flex-col gap-0.5">{children}</ul>
    </section>
  )
}

function SignalItem({
  signal,
  checked,
  disabled,
  canEdit,
  onToggle,
  onEdit,
  onDelete,
}: {
  signal: Signal
  checked: boolean
  disabled: boolean
  canEdit: boolean
  onToggle: () => void
  onEdit: () => void
  onDelete: () => void
}) {
  const id = useId()
  return (
    <li className={`group flex items-center gap-1 rounded-md pr-1 hover:bg-muted/50 ${checked ? 'bg-muted' : ''}`}>
      <label
        htmlFor={id}
        className={`flex min-w-0 flex-1 items-center gap-2 px-2 py-1.5 text-sm ${disabled ? 'cursor-not-allowed text-muted-foreground' : 'cursor-pointer'}`}
        title={signal.filter}
      >
        <input id={id} type="checkbox" className="size-4 shrink-0 accent-primary" checked={checked} disabled={disabled} onChange={onToggle} />
        <span className="truncate">{signal.title}</span>
      </label>
      {canEdit && (
        <>
          <Button variant="ghost" size="icon-xs" aria-label={`Edit ${signal.title}`} title="Edit" onClick={onEdit}>
            <Pencil aria-hidden />
          </Button>
          <Button variant="ghost" size="icon-xs" aria-label={`Delete ${signal.title}`} title="Delete" onClick={onDelete}>
            <Trash2 aria-hidden />
          </Button>
        </>
      )}
    </li>
  )
}

/**
 * Create (no `id`) or edit a signal; the server checks the filter. A new one joins `workspace` if the user may change
 * it. `groups`: existing group names, suggested for the Group field.
 */
function SignalForm({
  initial,
  workspace,
  groups,
  onDone,
}: {
  initial: Pick<Signal, 'title' | 'filter' | 'group'> & { id?: number }
  workspace: Workspace | null
  groups: string[]
  onDone: () => void
}) {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const [title, setTitle] = useState(initial.title)
  const [filter, setFilter] = useState(initial.filter)
  const [group, setGroup] = useState(initial.group ?? '')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const save = useMutation({
    mutationFn: async () => {
      const input = { title: title.trim(), filter: filter.trim(), group: group.trim() || null }
      if (initial.id !== undefined) return updateSignal(initial.id, input)
      const signal = await createSignal(input)
      if (workspace?.canEdit) {
        // Best effort: the signal exists either way.
        await addToWorkspace(workspace.id, { signalIds: [signal.id] }).catch(() => undefined)
        void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
      }
      return signal
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: signalsQuery.queryKey })
      if (mounted()) onDone()
    },
    onError: (e) => mounted() && setErrors(errorsFrom(e, 'Couldn’t save the signal. Try again.')),
  })

  return (
    <form
      aria-label={initial.id === undefined ? 'New signal' : `Edit ${initial.title}`}
      noValidate
      className="flex flex-col gap-2 rounded-md border p-2"
      onSubmit={(e) => {
        e.preventDefault()
        const missing = { ...(!title.trim() && { title: 'Enter a title.' }), ...(!filter.trim() && { filter: 'Enter a filter.' }) }
        setErrors(missing)
        if (Object.keys(missing).length === 0) save.mutate()
      }}
    >
      <Label htmlFor={`${id}-title`}>Title</Label>
      <Input
        id={`${id}-title`}
        value={title}
        onChange={(e) => setTitle(e.target.value)}
        autoComplete="off"
        autoFocus
        aria-invalid={!!errors.title}
        aria-describedby={errors.title ? `${id}-title-error` : undefined}
      />
      {errors.title && (
        <p id={`${id}-title-error`} className="text-sm text-destructive">
          {errors.title}
        </p>
      )}
      <Label htmlFor={`${id}-group`}>Group</Label>
      <Input
        id={`${id}-group`}
        value={group}
        onChange={(e) => setGroup(e.target.value)}
        list={`${id}-groups`}
        autoComplete="off"
        placeholder="None"
        aria-invalid={!!errors.group}
        aria-describedby={errors.group ? `${id}-group-error` : `${id}-group-hint`}
      />
      <datalist id={`${id}-groups`}>
        {groups.map((name) => (
          <option key={name} value={name} />
        ))}
      </datalist>
      {errors.group ? (
        <p id={`${id}-group-error`} className="text-sm text-destructive">
          {errors.group}
        </p>
      ) : (
        <p id={`${id}-group-hint`} className="text-xs text-muted-foreground">
          Signals checked in one group match any of them.
        </p>
      )}
      <Label htmlFor={`${id}-filter`}>Filter</Label>
      <Textarea
        id={`${id}-filter`}
        value={filter}
        onChange={(e) => setFilter(e.target.value)}
        spellCheck={false}
        className="font-mono text-xs md:text-xs"
        placeholder="@Level = 'Error'"
        aria-invalid={!!errors.filter}
        aria-describedby={errors.filter ? `${id}-filter-error` : undefined}
      />
      {errors.filter && (
        <p id={`${id}-filter-error`} className="text-sm text-destructive">
          {errors.filter}
        </p>
      )}
      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      <div className="flex gap-2">
        <Button type="submit" size="sm" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        <Button type="button" size="sm" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
