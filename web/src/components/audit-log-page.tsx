import { useId, useState, type FormEvent } from 'react'
import { useInfiniteQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { auditInfiniteQuery, consoleAuditQuery, type AuditEntry, type AuditFilter, type AuditOutcome, type AuditPage } from '@/lib/api'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** Filter choices: areas first, then single actions. */
const actionFilters: readonly { value: string; label: string }[] = [
  { value: 'auth', label: 'Sign-ins and setup' },
  { value: 'user', label: 'User changes' },
  { value: 'access_policy', label: 'Access policies' },
  { value: 'apikey', label: 'API key changes' },
  { value: 'access_token', label: 'Access tokens' },
  { value: 'ingest_filter', label: 'Ingest filters' },
  { value: 'pipeline', label: 'Parsing pipelines' },
  { value: 'lookup_table', label: 'Lookup tables' },
  { value: 'retention', label: 'Retention' },
  { value: 'alert', label: 'Alert rule changes' },
  { value: 'channel', label: 'Notification channel changes' },
  { value: 'forwarding', label: 'Event forwarding' },
  { value: 'storage', label: 'Storage migration' },
  { value: 'event', label: 'Pinned events' },
]

const actionLabels: Record<string, string> = {
  'auth.setup': 'First-run setup',
  'auth.login': 'Sign-in',
  'auth.logout': 'Sign-out',
  'user.create': 'User created',
  'user.role_change': 'Role changed',
  'user.disable': 'User disabled',
  'user.enable': 'User enabled',
  'user.password_reset': 'Password reset',
  'user.delete': 'User deleted',
  'user.link': 'Single sign-on linked',
  'user.groups_change': 'Groups changed',
  'access_policy.create': 'Access policy created',
  'access_policy.update': 'Access policy changed',
  'access_policy.delete': 'Access policy deleted',
  'apikey.create': 'API key created',
  'apikey.revoke': 'API key revoked',
  'access_token.create': 'Access token created',
  'access_token.revoke': 'Access token revoked',
  'apikey.ingest_filter_update': 'API key ingest filters changed',
  'ingest_filter.update': 'Ingest filters changed',
  'apikey.pipeline_update': 'API key pipeline changed',
  'apikey.browser_update': 'API key browser settings changed',
  'pipeline.update': 'Parsing pipeline changed',
  'lookup_table.create': 'Lookup table uploaded',
  'lookup_table.update': 'Lookup table replaced',
  'lookup_table.delete': 'Lookup table deleted',
  'retention.update': 'Retention changed',
  'retention.run': 'Retention run',
  'alert.create': 'Alert rule created',
  'alert.update': 'Alert rule changed',
  'alert.mute': 'Alert rule muted',
  'alert.unmute': 'Alert rule unmuted',
  'alert.group_mute': 'Alert group muted',
  'alert.group_unmute': 'Alert group unmuted',
  'alert.group_delete': 'Alert group removed',
  'alert.delete': 'Alert rule deleted',
  'alert.test': 'Alert test sent',
  'channel.create': 'Channel created',
  'channel.update': 'Channel changed',
  'channel.delete': 'Channel deleted',
  'channel.test': 'Channel test sent',
  'forwarding.create': 'Forwarding output created',
  'forwarding.update': 'Forwarding output changed',
  'forwarding.delete': 'Forwarding output deleted',
  'forwarding.test': 'Forwarding test sent',
  'storage.migration_test': 'ClickHouse connection tested',
  'storage.migration_start': 'Migration started',
  'storage.migration_pause': 'Migration paused',
  'storage.migration_resume': 'Migration resumed',
  'storage.cutover': 'Cut over to ClickHouse',
  'event.pin': 'Event pinned',
  'event.unpin': 'Event unpinned',
  'error_group.status': 'Error group status changed',
  'query_history.clear': 'Query history cleared',
}

/** What super-admins do: in their console's log, and what they did to a tenant in that tenant's too. */
const superAdminActionLabels: Record<string, string> = {
  'super_admin.login': 'Sign-in',
  'super_admin.logout': 'Sign-out',
  'super_admin.create': 'Super-admin added',
  'super_admin.delete': 'Super-admin removed',
  'super_admin.password_reset': 'Super-admin password set',
  'super_admin_token.create': 'Access token created',
  'super_admin_token.revoke': 'Access token revoked',
  'tenant.create': 'Tenant created',
  'tenant.adopt': 'Install adopted as a tenant',
  'tenant.migrate': 'Tenant data moved',
  'tenant.rename': 'Tenant renamed',
  'tenant.disable': 'Tenant disabled',
  'tenant.enable': 'Tenant enabled',
  'tenant.delete': 'Tenant deleted',
  'tenant.admin_create': 'Admin added to a tenant',
}

const actorKinds: Record<AuditEntry['actor']['type'], string | null> = {
  user: null,
  apiKey: 'API key',
  system: 'System',
  anonymous: 'Not signed in',
}

export function AuditLogPage() {
  const id = useId()
  const [filter, setFilter] = useState<AuditFilter>({})
  const [actor, setActor] = useState('')
  const [target, setTarget] = useState('')
  const query = useInfiniteQuery(auditInfiniteQuery(filter))
  const filtered = Object.values(filter).some(Boolean)

  function submit(event: FormEvent) {
    event.preventDefault()
    setFilter((current) => ({ ...current, actor: actor.trim() || undefined, target: target.trim() || undefined }))
  }

  return (
    <section aria-labelledby="audit-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="audit-heading" className="text-lg font-semibold tracking-tight">
          Audit log
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Sign-ins, user and role changes, API key, alert rule, channel and settings changes: who, what, when and from where. Entries
          can’t be edited; old ones are removed as set under Retention.
        </p>
      </div>

      <form aria-label="Filter audit log" onSubmit={submit} className="flex flex-wrap items-end gap-3">
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-action`}>Action</Label>
          <select
            id={`${id}-action`}
            className={selectClass}
            value={filter.action ?? ''}
            onChange={(e) => setFilter((current) => ({ ...current, action: e.target.value || undefined }))}
          >
            <option value="">All actions</option>
            <optgroup label="Areas">
              {actionFilters.map(({ value, label }) => (
                <option key={value} value={value}>
                  {label}
                </option>
              ))}
            </optgroup>
            <optgroup label="Actions">
              {Object.entries(actionLabels).map(([value, label]) => (
                <option key={value} value={value}>
                  {label}
                </option>
              ))}
            </optgroup>
          </select>
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-outcome`}>Result</Label>
          <select
            id={`${id}-outcome`}
            className={selectClass}
            value={filter.outcome ?? ''}
            onChange={(e) => setFilter((current) => ({ ...current, outcome: (e.target.value || undefined) as AuditOutcome | undefined }))}
          >
            <option value="">Any result</option>
            <option value="success">Succeeded</option>
            <option value="failure">Failed</option>
          </select>
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-actor`}>By</Label>
          <Input id={`${id}-actor`} value={actor} onChange={(e) => setActor(e.target.value)} placeholder="User name" className="w-44" />
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-target`}>Target</Label>
          <Input id={`${id}-target`} value={target} onChange={(e) => setTarget(e.target.value)} placeholder="User or key" className="w-44" />
        </div>
        <Button type="submit" variant="outline">
          Filter
        </Button>
      </form>

      <AuditEntries query={query} empty={filtered ? 'No entries match these filters.' : 'Nothing recorded yet.'} />
    </section>
  )
}

/** The super-admins' console › Audit log: what super-admins did, and who tried to sign in as one. */
export function ConsoleAuditPage() {
  const query = useInfiniteQuery(consoleAuditQuery)
  return (
    <section aria-labelledby="audit-heading" className="flex flex-col gap-4">
      <div>
        <h1 id="audit-heading" className="text-xl font-semibold tracking-tight">
          Audit log
        </h1>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          What super-admins did here and on the server, and every try to sign in as one, for a year. What happens inside a
          tenant is in its own audit log.
        </p>
      </div>
      <AuditEntries query={query} empty="Nothing recorded yet." />
    </section>
  )
}

/** The entries read so far, with a button for older ones. */
function AuditEntries({ query, empty }: { query: UseInfiniteQueryResult<InfiniteData<AuditPage>>; empty: string }) {
  const entries = query.data?.pages.flatMap((page) => page.entries) ?? []
  if (query.isPending) return <p className="text-sm text-muted-foreground">Loading the audit log…</p>
  if (query.isError)
    return (
      <p role="alert" className="text-sm text-destructive">
        Couldn’t load the audit log. Check that the server is running, then reload.
      </p>
    )
  if (entries.length === 0) return <p className="text-sm text-muted-foreground">{empty}</p>
  return (
    <>
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Time</TableHead>
            <TableHead>By</TableHead>
            <TableHead>Action</TableHead>
            <TableHead>Target</TableHead>
            <TableHead>Result</TableHead>
            <TableHead>Details</TableHead>
            <TableHead>From</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {entries.map((entry) => (
            <AuditRow key={entry.id} entry={entry} />
          ))}
        </TableBody>
      </Table>
      {query.hasNextPage && (
        <Button variant="outline" className="self-start" onClick={() => void query.fetchNextPage()} disabled={query.isFetchingNextPage}>
          {query.isFetchingNextPage ? 'Loading…' : 'Load older entries'}
        </Button>
      )}
    </>
  )
}

function AuditRow({ entry }: { entry: AuditEntry }) {
  const kind = actorKinds[entry.actor.type]
  return (
    <TableRow>
      <TableCell className="whitespace-nowrap tabular-nums">
        <time dateTime={entry.timestamp}>{new Date(entry.timestamp).toLocaleString()}</time>
      </TableCell>
      <TableCell>
        {entry.actor.name ?? '—'}
        {kind && <span className="ml-1 text-muted-foreground">({kind})</span>}
      </TableCell>
      <TableCell title={entry.action}>{actionLabels[entry.action] ?? superAdminActionLabels[entry.action] ?? entry.action}</TableCell>
      <TableCell>{entry.target?.name ?? entry.target?.id ?? '—'}</TableCell>
      <TableCell>{entry.outcome === 'failure' ? <Badge variant="destructive">Failed</Badge> : 'OK'}</TableCell>
      <TableCell className="max-w-sm whitespace-normal">{entry.details ?? ''}</TableCell>
      <TableCell className="whitespace-nowrap tabular-nums" title={entry.userAgent ?? undefined}>
        {entry.ipAddress ?? '—'}
      </TableCell>
    </TableRow>
  )
}
