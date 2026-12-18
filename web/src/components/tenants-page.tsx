import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { ConsoleForm, CredentialsFields, TextField } from '@/components/console-forms'
import {
  addTenantAdmin,
  authStateQuery,
  changeTenant,
  createTenant,
  deleteTenant,
  renameTenant,
  tenantsQuery,
  type Tenant,
} from '@/lib/api'
import { checkCredentials, errorsOf, reasonOf, type FieldErrors } from '@/lib/console'
import { formatBytes, formatCount, formatDateTime, timeAgo } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

type Panel = { kind: 'create' } | { kind: 'rename' | 'admin' | 'delete'; tenant: Tenant }

/** A request a form asks for, and what the page says once it is done. */
type Action = { run: () => Promise<unknown>; done: string }

/** What every form gets: what the server said of the last try, whether it runs, and how to send or close it. */
type FormProps = { errors: FieldErrors; pending: boolean; onSubmit: (action: Action) => void; onCancel: () => void }

/** The super-admins' first page: every tenant's state and numbers, never its events. */
export function TenantsPage() {
  const { data, isPending, isError } = useQuery(tenantsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const queryClient = useQueryClient()
  const mounted = useMounted()
  const [panel, setPanel] = useState<Panel | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  // The page sends what its forms ask for, one at a time: none opens or closes meanwhile.
  const action = useMutation({
    mutationFn: ({ run }: Action) => run(),
    onSuccess: (_, { done }) => {
      if (!mounted()) return
      setPanel(null)
      setNotice(done)
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: tenantsQuery.queryKey }),
  })
  const show = (next: Panel | null) => {
    action.reset()
    setNotice(null)
    setPanel(next)
  }
  const form: FormProps = {
    errors: errorsOf(action.error),
    pending: action.isPending,
    onSubmit: (request) => action.mutate(request),
    onCancel: () => show(null),
  }
  const full = data !== undefined && data.limit !== null && data.tenants.length >= data.limit

  return (
    <section aria-labelledby="tenants-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 id="tenants-heading" className="text-xl font-semibold tracking-tight">
            Tenants
          </h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Each tenant is a TellTail of its own: users, API keys, signals, dashboards, alerts, retention and events. You
            see how they are doing here, not what they log.
          </p>
        </div>
        {panel?.kind !== 'create' && (
          <Button size="sm" disabled={action.isPending || full} onClick={() => show({ kind: 'create' })}>
            <Plus aria-hidden />
            Add tenant
          </Button>
        )}
      </div>

      {full && (
        <p className="text-sm text-muted-foreground">
          This server takes at most {formatCount(data.limit!)} {data.limit === 1 ? 'tenant' : 'tenants'} (
          <code className="font-mono">Tenants:MaxTenants</code>).
        </p>
      )}

      {notice && (
        <p role="status" className="text-sm">
          {notice}
        </p>
      )}

      {panel?.kind === 'create' && <CreateForm baseDomain={auth?.console?.baseDomain ?? ''} {...form} />}
      {panel?.kind === 'rename' && <RenameForm key={panel.tenant.slug} tenant={panel.tenant} {...form} />}
      {panel?.kind === 'admin' && <AddAdminForm key={panel.tenant.slug} tenant={panel.tenant} {...form} />}
      {panel?.kind === 'delete' && <DeleteForm key={panel.tenant.slug} tenant={panel.tenant} {...form} />}

      {isError && data && (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t refresh the list: it may be out of date. Check that the server is running.
        </p>
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading tenants…</p>
      ) : isError && !data ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load tenants. Check that the server is running, then reload.
        </p>
      ) : data.tenants.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No tenants yet. The server’s own users and events aren’t one: they are where they always were.
        </p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Tenant</TableHead>
              <TableHead>Status</TableHead>
              <TableHead className="text-right">Users</TableHead>
              <TableHead className="text-right">Events</TableHead>
              <TableHead className="text-right">Storage</TableHead>
              <TableHead className="text-right" title="Over the last 5 minutes">
                Events/min
              </TableHead>
              <TableHead>Last event</TableHead>
              <TableHead className="text-right" title="What it logged as an error since it last started on the node that answered">
                Errors
              </TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.tenants.map((tenant) => (
              <TenantRow key={tenant.slug} tenant={tenant} busy={action.isPending} onOpen={(kind) => show({ kind, tenant })} />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

/** The host name label a tenant's name suggests: `Acme Corp.` → `acme-corp`. */
const slugFrom = (name: string) =>
  name
    .normalize('NFKD')
    .replace(/\p{M}/gu, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .slice(0, 32)
    .replace(/^-|-$/g, '')

function CreateForm({ baseDomain, errors, pending, onSubmit, onCancel }: FormProps & { baseDomain: string }) {
  const [name, setName] = useState('')
  const [typedSlug, setTypedSlug] = useState<string | null>(null)
  const [admin, setAdmin] = useState({ userName: '', password: '' })
  const [missing, setMissing] = useState<FieldErrors>({})
  const slug = typedSlug ?? slugFrom(name)
  const shown = { ...errors, ...missing }

  const submit = () => {
    const next = checkCredentials(admin)
    if (!slug.trim()) next.slug = 'Enter the first part of its address.'
    setMissing(next)
    if (Object.keys(next).length > 0) return
    const request = { slug: slug.trim(), name: name.trim() || slug.trim(), admin: { ...admin, userName: admin.userName.trim() } }
    onSubmit({
      run: () => createTenant(request),
      done: `${request.name} is ready: ${request.admin.userName} can sign in at ${request.slug}.${baseDomain}.`,
    })
  }

  return (
    <ConsoleForm
      label="Add tenant"
      submit="Add tenant"
      pending={pending}
      pendingLabel="Creating its stores…"
      error={shown.form}
      onSubmit={submit}
      onCancel={onCancel}
    >
      <TextField label="Name" value={name} onChange={(e) => setName(e.target.value)} maxLength={200} placeholder="Acme" autoFocus error={shown.name} />
      <TextField
        label="Address"
        value={slug}
        onChange={(e) => setTypedSlug(e.target.value)}
        maxLength={32}
        autoComplete="off"
        spellCheck={false}
        suffix={baseDomain && `.${baseDomain}`}
        hint="Its users sign in and its programs send events here. It can’t be changed later."
        error={shown.slug}
      />
      <CredentialsFields
        userNameLabel="First Admin’s user name"
        {...admin}
        errors={shown}
        onChange={(changes) => setAdmin((current) => ({ ...current, ...changes }))}
      />
    </ConsoleForm>
  )
}

function RenameForm({ tenant, errors, pending, onSubmit, onCancel }: FormProps & { tenant: Tenant }) {
  const [name, setName] = useState(tenant.name)
  const [missing, setMissing] = useState<string>()
  const submit = () => {
    setMissing(name.trim() ? undefined : 'Enter a name.')
    if (name.trim()) onSubmit({ run: () => renameTenant(tenant.slug, name.trim()), done: `${tenant.name} is now ${name.trim()}.` })
  }
  return (
    <ConsoleForm
      label={`Rename ${tenant.name}`}
      submit="Rename"
      pending={pending}
      pendingLabel="Saving…"
      error={errors.form}
      onSubmit={submit}
      onCancel={onCancel}
    >
      <TextField
        label={`New name for ${tenant.name}`}
        value={name}
        onChange={(e) => setName(e.target.value)}
        maxLength={200}
        autoFocus
        hint="Its address stays the same."
        error={missing ?? errors.name}
      />
    </ConsoleForm>
  )
}

function AddAdminForm({ tenant, errors, pending, onSubmit, onCancel }: FormProps & { tenant: Tenant }) {
  const [admin, setAdmin] = useState({ userName: '', password: '' })
  const [missing, setMissing] = useState<FieldErrors>({})
  const shown = { ...errors, ...missing }
  const submit = () => {
    const next = checkCredentials(admin)
    setMissing(next)
    if (Object.keys(next).length > 0) return
    const request = { ...admin, userName: admin.userName.trim() }
    onSubmit({ run: () => addTenantAdmin(tenant.slug, request), done: `Added ${request.userName} as an Admin of ${tenant.name}.` })
  }
  return (
    <ConsoleForm
      label={`Add an Admin to ${tenant.name}`}
      submit="Add Admin"
      pending={pending}
      pendingLabel="Adding…"
      error={shown.form}
      onSubmit={submit}
      onCancel={onCancel}
    >
      <p className="text-sm text-muted-foreground">
        For a tenant whose Admins can’t sign in any more. An Admin reads everything the tenant has, so its own audit log
        says that you added one, and so does the one here.
      </p>
      <CredentialsFields {...admin} autoFocus errors={shown} onChange={(changes) => setAdmin((current) => ({ ...current, ...changes }))} />
    </ConsoleForm>
  )
}

function DeleteForm({ tenant, errors, pending, onSubmit, onCancel }: FormProps & { tenant: Tenant }) {
  const [typed, setTyped] = useState('')
  const [wrong, setWrong] = useState(false)
  const submit = () => {
    const confirmed = typed.trim() === tenant.slug
    setWrong(!confirmed)
    if (confirmed) onSubmit({ run: () => deleteTenant(tenant.slug), done: `Deleted ${tenant.name} with all of its data.` })
  }
  return (
    <ConsoleForm
      label={`Delete ${tenant.name}`}
      submit="Delete tenant"
      destructive
      pending={pending}
      pendingLabel="Deleting…"
      error={errors.form ?? errors.confirm}
      onSubmit={submit}
      onCancel={onCancel}
    >
      <p className="text-sm">
        This deletes <strong>{tenant.name}</strong> with its events, users, API keys, dashboards and alerts. It can’t be
        undone.
      </p>
      <p className="text-sm text-muted-foreground">
        Settings for it in the server’s configuration (<code>Tenants:Settings:{tenant.slug}</code>) stay: a new tenant of
        this name would get them, its single sign-on included.
      </p>
      <TextField
        label={`Type ${tenant.slug} to confirm`}
        value={typed}
        onChange={(e) => setTyped(e.target.value)}
        autoComplete="off"
        spellCheck={false}
        autoFocus
        error={wrong ? `Type ${tenant.slug} to confirm.` : undefined}
      />
    </ConsoleForm>
  )
}

function statusOf({ state, status }: Tenant): { label: string; variant: 'secondary' | 'outline' | 'destructive' } {
  if (status === 'failed') return { label: 'Failed', variant: 'destructive' }
  if (state === 'provisioning') return { label: 'Being created', variant: 'outline' }
  if (state === 'adopting') return { label: 'Being adopted', variant: 'outline' }
  if (state === 'deleting') return { label: 'Being deleted', variant: 'outline' }
  if (state === 'disabled') return { label: 'Disabled', variant: 'outline' }
  if (status === 'running') return { label: 'Running', variant: 'secondary' }
  return { label: status === 'starting' ? 'Starting' : 'Stopped', variant: 'outline' }
}

/** What to do about a tenant whose creation, adoption or removal didn’t finish. */
function leftOver(state: Tenant['state']): string | null {
  if (state === 'provisioning') return 'its creation was cut off: delete it'
  if (state === 'adopting') return 'its adoption was cut off: run the same tenants adopt command on the server again'
  if (state === 'deleting') return 'delete it again'
  return null
}

function TenantRow({
  tenant,
  busy,
  onOpen,
}: {
  tenant: Tenant
  /** A form's request runs: nothing else starts meanwhile. */
  busy: boolean
  onOpen: (kind: 'rename' | 'admin' | 'delete') => void
}) {
  const queryClient = useQueryClient()
  const change = useMutation({
    mutationFn: (action: 'disable' | 'enable') => changeTenant(tenant.slug, action),
    onSettled: () => queryClient.invalidateQueries({ queryKey: tenantsQuery.queryKey }),
  })
  const { overview } = tenant
  const status = statusOf(tenant)
  const waiting = busy || change.isPending
  const left = leftOver(tenant.state)
  const number = 'text-right tabular-nums'

  return (
    <TableRow className={tenant.state === 'active' ? undefined : 'text-muted-foreground'}>
      <TableCell>
        <div className="font-medium">{tenant.name}</div>
        {tenant.state === 'active' ? (
          <a href={tenant.url} target="_blank" rel="noreferrer" className="text-xs underline-offset-4 hover:underline">
            {new URL(tenant.url).host}
          </a>
        ) : (
          <span className="text-xs">{new URL(tenant.url).host}</span>
        )}
      </TableCell>
      <TableCell className="max-w-xs whitespace-normal">
        <Badge variant={status.variant} title={`Since ${formatDateTime(tenant.stateChangedAt)}`}>
          {status.label}
        </Badge>
        {tenant.error && <p className="mt-1 text-xs text-destructive">{tenant.error}</p>}
        {tenant.nextAttemptAt && <p className="mt-1 text-xs">Tried again at {formatDateTime(tenant.nextAttemptAt)}.</p>}
        {left && !busy && (
          <p className="mt-1 text-xs">
            If it stays like this, {left}.
          </p>
        )}
      </TableCell>
      <TableCell className={number}>{overview ? formatCount(overview.users) : '—'}</TableCell>
      <TableCell className={number}>{overview ? formatCount(overview.events) : '—'}</TableCell>
      <TableCell className={number} title={`${tenant.storageProvider} and ${tenant.metadataProvider}`}>
        {overview ? formatBytes(overview.storageBytes) : '—'}
      </TableCell>
      <TableCell className={number}>
        {overview ? overview.eventsPerMinute.toLocaleString(undefined, { maximumFractionDigits: 1 }) : '—'}
      </TableCell>
      <TableCell className="text-xs tabular-nums">
        {overview?.lastEventAt ? (
          <time dateTime={overview.lastEventAt} title={formatDateTime(overview.lastEventAt)}>
            {timeAgo(overview.lastEventAt)}
          </time>
        ) : overview ? (
          'Never'
        ) : (
          '—'
        )}
      </TableCell>
      <TableCell className={number} title={tenant.lastErrorAt ? `Last at ${formatDateTime(tenant.lastErrorAt)}` : undefined}>
        {formatCount(tenant.errors)}
      </TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          {!left && (
            <Button variant="outline" size="xs" disabled={waiting} aria-label={`Rename ${tenant.name}`} onClick={() => onOpen('rename')}>
              Rename
            </Button>
          )}
          {tenant.state === 'active' && (
            <>
              <Button
                variant="outline"
                size="xs"
                disabled={waiting || tenant.status !== 'running'}
                aria-label={`Add an Admin to ${tenant.name}`}
                onClick={() => onOpen('admin')}
              >
                Add Admin
              </Button>
              <Button
                variant="outline"
                size="xs"
                disabled={waiting}
                aria-label={`Disable ${tenant.name}`}
                onClick={() => {
                  if (
                    window.confirm(
                      `Disable “${tenant.name}”? Nobody can sign in to it, the events sent to it are refused, and its alerts and reports stop. Its data stays.`,
                    )
                  )
                    change.mutate('disable')
                }}
              >
                {change.isPending ? 'Disabling…' : 'Disable'}
              </Button>
            </>
          )}
          {tenant.state === 'disabled' && (
            <Button variant="outline" size="xs" disabled={waiting} aria-label={`Enable ${tenant.name}`} onClick={() => change.mutate('enable')}>
              {change.isPending ? 'Enabling…' : 'Enable'}
            </Button>
          )}
          {tenant.state !== 'active' && (
            <Button variant="outline" size="xs" disabled={waiting} aria-label={`Delete ${tenant.name}`} onClick={() => onOpen('delete')}>
              Delete
            </Button>
          )}
        </div>
        {change.isError && (
          <p role="alert" className="mt-1 text-xs whitespace-normal text-destructive">
            {reasonOf(change.error)}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}
