import { useId, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { Plus, Trash2 } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  ApiError,
  authStateQuery,
  createWorkspace,
  dashboardsQuery,
  deleteWorkspace,
  errorsFrom,
  maxSavedQueries,
  setDefaultWorkspace,
  signalsQuery,
  updateWorkspace,
  workspacesQuery,
  type SavedQuery,
  type SavedQueryKind,
  type Workspace,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { savedQueryLink, useWorkspace } from '@/lib/workspaces'
import { useMounted } from '@/lib/use-mounted'

const kinds: { kind: SavedQueryKind; label: string }[] = [
  { kind: 'events', label: 'Events filter' },
  { kind: 'aggregates', label: 'Aggregate (select)' },
  { kind: 'traces', label: 'Traces filter' },
]

/**
 * The shared workspaces and the user's own: use one, make it the default, and (where allowed) create, edit and delete
 * them. Editors manage shared ones; everyone manages their own.
 */
export function WorkspacesPage() {
  const { data, isPending, isError } = useQuery(workspacesQuery)
  const { data: auth } = useQuery(authStateQuery)
  const { current, choose } = useWorkspace()
  const queryClient = useQueryClient()
  // 'new', a workspace id being edited, or null.
  const [editingState, setEditing] = useState<'new' | number | null>(null)
  const editing = typeof editingState === 'number' && data && !data.some((w) => w.id === editingState) ? null : editingState
  const invalidate = () => void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
  const remove = useMutation({ mutationFn: deleteWorkspace, onSettled: invalidate })
  const makeDefault = useMutation({
    mutationFn: setDefaultWorkspace,
    // A browser that switched away goes back to the new default.
    onSuccess: (_, id) => id !== null && choose(id),
    onSettled: invalidate,
  })
  const signedIn = !!auth?.enabled
  const queriesHeading = useId()

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Workspaces</h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            A workspace holds a selection of signals, dashboards and saved queries. Choose one in the sidebar to list only
            those. Shared workspaces are everyone’s; personal ones are yours alone.
          </p>
        </div>
        {editing === null && (
          <Button size="sm" onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New workspace
          </Button>
        )}
      </div>

      {editing === 'new' && <WorkspaceForm onDone={() => setEditing(null)} />}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading workspaces…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load workspaces. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No workspaces yet. Create one to group the signals and dashboards you use together.</p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Workspace</TableHead>
              <TableHead className="text-right">Signals</TableHead>
              <TableHead className="text-right">Dashboards</TableHead>
              <TableHead className="text-right">Queries</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((workspace) =>
              editing === workspace.id ? (
                <TableRow key={workspace.id}>
                  <TableCell colSpan={5}>
                    <WorkspaceForm initial={workspace} onDone={() => setEditing(null)} />
                  </TableCell>
                </TableRow>
              ) : (
                <TableRow key={workspace.id} aria-current={current?.id === workspace.id || undefined}>
                  <TableCell className="font-medium">
                    <span className="flex flex-wrap items-center gap-2">
                      {workspace.title}
                      <Badge variant="outline">{workspace.shared ? 'Shared' : 'Personal'}</Badge>
                      {workspace.isDefault && <Badge variant="secondary">Default</Badge>}
                      {current?.id === workspace.id && <Badge>In use</Badge>}
                    </span>
                  </TableCell>
                  <TableCell className="text-right tabular-nums">{workspace.signalIds.length}</TableCell>
                  <TableCell className="text-right tabular-nums">{workspace.dashboardIds.length}</TableCell>
                  <TableCell className="text-right tabular-nums">{workspace.queries.length}</TableCell>
                  <TableCell>
                    <div className="flex justify-end gap-1">
                      {current?.id !== workspace.id && (
                        <Button variant="ghost" size="sm" onClick={() => choose(workspace.id)}>
                          Use
                        </Button>
                      )}
                      {signedIn && (
                        <Button
                          variant="ghost"
                          size="sm"
                          disabled={makeDefault.isPending}
                          onClick={() => makeDefault.mutate(workspace.isDefault ? null : workspace.id)}
                        >
                          {workspace.isDefault ? 'Clear default' : 'Make default'}
                        </Button>
                      )}
                      {workspace.canEdit && editing === null && (
                        <>
                          <Button variant="ghost" size="sm" onClick={() => setEditing(workspace.id)}>
                            Edit
                          </Button>
                          <Button
                            variant="ghost"
                            size="icon-sm"
                            aria-label={`Delete ${workspace.title}`}
                            title="Delete"
                            onClick={() => {
                              const whom = workspace.shared ? ' for everyone' : ''
                              if (window.confirm(`Delete the workspace “${workspace.title}”${whom}? Its signals and dashboards stay.`))
                                remove.mutate(workspace.id)
                            }}
                          >
                            <Trash2 aria-hidden />
                          </Button>
                        </>
                      )}
                    </div>
                  </TableCell>
                </TableRow>
              ),
            )}
          </TableBody>
        </Table>
      )}
      {(remove.isError || makeDefault.isError) && (
        <p role="alert" className="text-sm text-destructive">
          {remove.isError ? 'Couldn’t delete the workspace. Try again.' : 'Couldn’t change your default workspace. Try again.'}
        </p>
      )}
      {current && current.queries.length > 0 && (
        <section aria-labelledby={queriesHeading} className="flex flex-col gap-1">
          <h2 id={queriesHeading} className="text-sm font-medium">
            Saved queries in {current.title}
          </h2>
          <ul className="flex flex-col gap-1">
            {current.queries.map((query, i) => (
              <li key={i} className="text-sm">
                <Link {...savedQueryLink(query)} className="font-medium underline-offset-4 hover:underline">
                  {query.title}
                </Link>{' '}
                <code className="text-xs text-muted-foreground">{query.query}</code>
              </li>
            ))}
          </ul>
        </section>
      )}
    </div>
  )
}

/** Create (no `initial`) or edit a workspace; the server checks the queries. */
function WorkspaceForm({ initial, onDone }: { initial?: Workspace; onDone: () => void }) {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const { data: auth } = useQuery(authStateQuery)
  const { data: signals } = useQuery(signalsQuery)
  const { data: dashboards } = useQuery(dashboardsQuery)
  const { choose } = useWorkspace()
  const editor = hasRole(auth, 'Editor')
  // With sign-in off every workspace is shared; a Viewer's are personal.
  const canChoose = !initial && !!auth?.enabled && editor
  const [title, setTitle] = useState(initial?.title ?? '')
  const [shared, setShared] = useState(initial?.shared ?? !auth?.enabled)
  const [signalIds, setSignalIds] = useState(initial?.signalIds ?? [])
  const [dashboardIds, setDashboardIds] = useState(initial?.dashboardIds ?? [])
  const [queries, setQueries] = useState<SavedQuery[]>(initial?.queries ?? [])
  // The version this edit started from: a save over a newer one is refused (409), not applied.
  const [version, setVersion] = useState(initial?.version)
  const [errors, setErrors] = useState<Record<string, string>>({})
  // Saved by someone else since this edit started: offer to start again from theirs.
  const [conflict, setConflict] = useState(false)
  const save = useMutation({
    mutationFn: () => {
      const input = { title: title.trim(), signalIds, dashboardIds, queries: queries.map((q) => ({ ...q, title: q.title.trim(), query: q.query.trim() })) }
      return initial ? updateWorkspace(initial.id, { ...input, version }) : createWorkspace({ ...input, ...(auth?.enabled && { shared }) })
    },
    onSuccess: (workspace) => {
      void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
      if (!initial) choose(workspace.id)
      if (mounted()) onDone()
    },
    onError: async (e) => {
      if (mounted()) setErrors(errorsFrom(e, 'Couldn’t save the workspace. Try again.'))
      if (e instanceof ApiError && e.status === 409) {
        await queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey })
        // An edit can start again from the current version; a create just tries again.
        if (mounted()) setConflict(!!initial)
      }
    },
  })
  // The current workspace (refetched after a conflict), replacing this edit.
  const reload = () => {
    const latest = queryClient.getQueryData(workspacesQuery.queryKey)?.find((w) => w.id === initial?.id)
    if (!latest) return onDone()
    setTitle(latest.title)
    setSignalIds(latest.signalIds)
    setDashboardIds(latest.dashboardIds)
    setQueries(latest.queries)
    setVersion(latest.version)
    setErrors({})
    setConflict(false)
  }
  // Errors with no field of their own here (a query's signals, say) are shown with the form's.
  const placed = /^(form|title|signalIds|dashboardIds|queries|queries\[\d+\]\.(title|kind|query|signalIds))$/
  const formError = [errors.form, ...Object.entries(errors).filter(([key]) => !placed.test(key)).map(([, message]) => message)].filter(Boolean).join(' ')
  const toggle = (ids: number[], value: number) => (ids.includes(value) ? ids.filter((i) => i !== value) : [...ids, value])
  const setQuery = (index: number, change: Partial<SavedQuery>) => setQueries(queries.map((q, i) => (i === index ? { ...q, ...change } : q)))

  return (
    <form
      aria-label={initial ? `Edit ${initial.title}` : 'New workspace'}
      noValidate
      className="flex max-w-3xl flex-col gap-3 rounded-md border p-4"
      onSubmit={(e) => {
        e.preventDefault()
        if (!title.trim()) return setErrors({ title: 'Enter a title.' })
        setErrors({})
        save.mutate()
      }}
    >
      <div className="flex flex-col gap-1">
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
        <FieldError id={`${id}-title-error`} message={errors.title} />
      </div>
      {canChoose ? (
        <label className="flex items-center gap-2 text-sm">
          <input type="checkbox" className="size-4 accent-primary" checked={shared} onChange={(e) => setShared(e.target.checked)} />
          Shared with everyone (otherwise only you see it)
        </label>
      ) : (
        <p className="text-sm text-muted-foreground">
          {(initial?.shared ?? shared) ? 'Shared with everyone.' : 'Personal: only you see it.'}
        </p>
      )}
      <div className="grid gap-4 sm:grid-cols-2">
        <Choices
          legend="Signals"
          items={signals?.map((s) => ({ id: s.id, title: s.title, hint: s.filter }))}
          chosen={signalIds}
          onToggle={(value) => setSignalIds(toggle(signalIds, value))}
          error={errors.signalIds}
        />
        <Choices
          legend="Dashboards"
          items={dashboards?.map((d) => ({ id: d.id, title: d.title }))}
          chosen={dashboardIds}
          onToggle={(value) => setDashboardIds(toggle(dashboardIds, value))}
          error={errors.dashboardIds}
        />
      </div>
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-sm font-medium">Saved queries</legend>
        {queries.length === 0 && <p className="text-sm text-muted-foreground">None yet. Add one here, or use Save query on the Events or Traces page.</p>}
        {queries.map((query, i) => (
          <div key={i} role="group" aria-label={`Saved query ${i + 1}`} className="flex flex-col gap-1 rounded-md border p-2">
            <div className="flex gap-2">
              <Input
                aria-label="Query title"
                value={query.title}
                onChange={(e) => setQuery(i, { title: e.target.value })}
                aria-invalid={!!errors[`queries[${i}].title`]}
                aria-describedby={errors[`queries[${i}].title`] ? `${id}-q${i}-title` : undefined}
              />
              <select
                aria-label="Kind"
                className="h-9 rounded-md border bg-background px-2 text-sm"
                value={query.kind}
                aria-describedby={errors[`queries[${i}].kind`] ? `${id}-q${i}-kind` : undefined}
                // Signals narrow event searches only, so a traces query drops them.
                onChange={(e) => setQuery(i, { kind: e.target.value as SavedQueryKind, ...(e.target.value === 'traces' && { signalIds: [] }) })}
              >
                {kinds.map((k) => (
                  <option key={k.kind} value={k.kind}>
                    {k.label}
                  </option>
                ))}
              </select>
              <Button type="button" variant="ghost" size="icon-sm" aria-label={`Remove saved query ${i + 1}`} onClick={() => setQueries(queries.filter((_, j) => j !== i))}>
                <Trash2 aria-hidden />
              </Button>
            </div>
            <Textarea
              aria-label="Query"
              value={query.query}
              onChange={(e) => setQuery(i, { query: e.target.value })}
              spellCheck={false}
              className="font-mono text-xs md:text-xs"
              aria-invalid={!!errors[`queries[${i}].query`]}
              aria-describedby={errors[`queries[${i}].query`] ? `${id}-q${i}-query` : undefined}
            />
            {query.kind !== 'traces' && !!query.signalIds?.length && (
              <p className="text-xs text-muted-foreground">
                Runs with {query.signalIds.length === 1 ? '1 signal' : `${query.signalIds.length} signals`} selected.
              </p>
            )}
            {['title', 'kind', 'query', 'signalIds'].map((field) => (
              <FieldError key={field} id={`${id}-q${i}-${field}`} message={errors[`queries[${i}].${field}`]} />
            ))}
          </div>
        ))}
        <FieldError message={errors.queries} />
        <div>
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={queries.length >= maxSavedQueries}
            onClick={() => setQueries([...queries, { title: '', kind: 'events', query: '' }])}
          >
            <Plus aria-hidden />
            Add query
          </Button>
        </div>
      </fieldset>
      {formError && (
        <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-destructive">
          {formError}
          {conflict && (
            <Button type="button" size="sm" variant="outline" onClick={reload}>
              Load the current version (discards these edits)
            </Button>
          )}
        </div>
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

function Choices({
  legend,
  items,
  chosen,
  onToggle,
  error,
}: {
  legend: string
  items: { id: number; title: string; hint?: string }[] | undefined
  chosen: number[]
  onToggle: (id: number) => void
  error?: string
}) {
  return (
    <fieldset className="flex flex-col gap-1">
      <legend className="mb-1 text-sm font-medium">
        {legend} <span className="font-normal text-muted-foreground">({chosen.length} chosen)</span>
      </legend>
      {!items ? (
        <p className="text-sm text-muted-foreground">Loading…</p>
      ) : items.length === 0 ? (
        <p className="text-sm text-muted-foreground">None yet.</p>
      ) : (
        <div className="flex max-h-56 flex-col gap-0.5 overflow-y-auto rounded-md border p-1">
          {items.map((item) => (
            <label key={item.id} className="flex cursor-pointer items-center gap-2 rounded px-1 py-1 text-sm hover:bg-muted/50" title={item.hint}>
              <input type="checkbox" className="size-4 shrink-0 accent-primary" checked={chosen.includes(item.id)} onChange={() => onToggle(item.id)} />
              <span className="truncate">{item.title}</span>
            </label>
          ))}
        </div>
      )}
      <FieldError message={error} />
    </fieldset>
  )
}

function FieldError({ id, message }: { id?: string; message?: string }) {
  return message ? (
    <p id={id} className="text-sm text-destructive">
      {message}
    </p>
  ) : null
}
