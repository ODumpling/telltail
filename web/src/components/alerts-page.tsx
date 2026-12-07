import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import { ChannelsSection, selectClass } from '@/components/alert-channels'
import { SignalChecklist } from '@/components/signal-picker'
import {
  alertGroupsQuery,
  alertHistoryQuery,
  alertOperators,
  alertsQuery,
  authStateQuery,
  channelKindLabel as kindLabel,
  channelsQuery,
  createAlert,
  deleteAlert,
  deleteAlertGroup,
  errorsFrom,
  setAlertGroupMuted,
  setAlertMuted,
  signalsQuery,
  testAlert,
  updateAlert,
  type AlertGroup,
  type AlertHistoryEntry,
  type AlertOperator,
  type AlertRuleKind,
  type AlertRule,
  type AlertRuleInput,
  type Channel,
  type Signal,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { describeSignals } from '@/lib/signals'

const durationPattern = /^\d{1,6}\s*[smhd]$/i

const formatTime = (iso: string | null) => (iso ? new Date(iso).toLocaleString() : '—')

const formatValue = (value: number | null) => (value === null ? '—' : value.toLocaleString(undefined, { maximumFractionDigits: 3 }))

/** Short, human-readable condition: `> 3 in 1m`, or `New or regressed error groups in api, prod`. */
const conditionText = (rule: AlertRule) =>
  rule.kind === 'errorGroups'
    ? `New or regressed error groups${errorGroupScope(rule)}`
    : `${rule.operator} ${rule.threshold.toLocaleString()} in ${rule.window}`

/** ` in service api, environment prod`, or nothing for an error-group rule without filters. */
const errorGroupScope = (rule: Pick<AlertRule, 'service' | 'environment'>) => {
  const parts = [rule.service ? `service ${rule.service}` : null, rule.environment ? `environment ${rule.environment}` : null].filter(Boolean)
  return parts.length > 0 ? ` in ${parts.join(', ')}` : ''
}

export function AlertsPage() {
  const { data, isPending, isError } = useQuery(alertsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [editing, setEditing] = useState<AlertRule | 'new' | null>(null)
  const [selectedId, setSelectedId] = useState<number | null>(null)
  const selected = data?.find((rule) => rule.id === selectedId) ?? null

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Alerts</h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Each rule counts matching events (or computes one aggregate) over a recent window, on a schedule, and
            notifies its channels when the condition starts and stops being met, or tells them about new and regressed
            error groups.
          </p>
        </div>
        {canEdit && editing === null && (
          <Button size="sm" onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New rule
          </Button>
        )}
      </div>

      {editing !== null && (
        <RuleForm
          key={editing === 'new' ? 'new' : editing.id}
          rule={editing === 'new' ? null : editing}
          onDone={(saved) => {
            setEditing(null)
            if (saved) setSelectedId(saved.id)
          }}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading alert rules…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load alert rules. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No alert rules yet.{canEdit ? ' Add one to be notified when errors spike.' : ''}
        </p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Rule</TableHead>
              <TableHead>Condition</TableHead>
              <TableHead>Status</TableHead>
              <TableHead className="text-right">Last value</TableHead>
              <TableHead>Last evaluated</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((rule) => (
              <RuleRow
                key={rule.id}
                rule={rule}
                canEdit={canEdit}
                selected={rule.id === selectedId}
                onSelect={() => setSelectedId(rule.id === selectedId ? null : rule.id)}
                onEdit={() => setEditing(rule)}
              />
            ))}
          </TableBody>
        </Table>
      )}

      {selected && <RuleDetails key={selected.id} rule={selected} canEdit={canEdit} />}

      <ChannelsSection canEdit={canEdit} />
    </div>
  )
}

function StatusBadges({ rule }: { rule: AlertRule }) {
  return (
    <div className="flex flex-wrap gap-1">
      {rule.state.status === 'firing' ? (
        <Badge variant="destructive">Firing</Badge>
      ) : rule.state.lastEvaluatedAt ? (
        <Badge variant="secondary">OK</Badge>
      ) : (
        <Badge variant="outline">Pending</Badge>
      )}
      {rule.state.groups && (
        <Badge variant="outline">
          {rule.state.groups.firing > 0
            ? `${rule.state.groups.firing} of ${rule.state.groups.count} groups firing`
            : `${rule.state.groups.count} ${rule.state.groups.count === 1 ? 'group' : 'groups'}`}
        </Badge>
      )}
      {rule.state.groups?.capped && <Badge variant="outline">Too many groups</Badge>}
      {rule.state.lastError && <Badge variant="outline">Query error</Badge>}
      {rule.state.notificationError && <Badge variant="outline">Notifications failing</Badge>}
      {rule.muted && <Badge variant="outline">Muted</Badge>}
    </div>
  )
}

function RuleRow({
  rule,
  canEdit,
  selected,
  onSelect,
  onEdit,
}: {
  rule: AlertRule
  canEdit: boolean
  selected: boolean
  onSelect: () => void
  onEdit: () => void
}) {
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const refresh = () => queryClient.invalidateQueries({ queryKey: alertsQuery.queryKey })
  const onError = (e: Error) => setMessage({ text: errorsFrom(e, 'Couldn’t save. Try again.').form ?? 'Couldn’t save. Try again.', error: true })

  const mute = useMutation({
    mutationFn: () => setAlertMuted(rule.id, !rule.muted),
    onMutate: () => setMessage(null),
    onError,
    onSettled: refresh,
  })
  const remove = useMutation({ mutationFn: () => deleteAlert(rule.id), onMutate: () => setMessage(null), onError, onSettled: refresh })
  const test = useMutation({
    mutationFn: () => testAlert(rule.id),
    onMutate: () => setMessage(null),
    onSuccess: (entry) =>
      setMessage(
        entry.delivery === 'sent'
          ? { text: 'Test notification sent.', error: false }
          : { text: `Test failed: ${entry.detail ?? 'no notifier is set up.'}`, error: true },
      ),
    onError: (e) => setMessage({ text: Object.values(errorsFrom(e, 'Couldn’t send a test. Try again.'))[0], error: true }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: alertHistoryQuery(rule.id).queryKey }),
  })
  const busy = mute.isPending || remove.isPending || test.isPending

  return (
    <TableRow data-state={selected ? 'selected' : undefined}>
      <TableCell className="font-medium">
        <button
          type="button"
          className="text-left underline-offset-4 hover:underline focus-visible:underline focus-visible:outline-none"
          aria-expanded={selected}
          onClick={onSelect}
        >
          {rule.title}
        </button>
        <div className="max-w-xs truncate font-mono text-xs font-normal text-muted-foreground" title={rule.query}>
          {rule.query || 'all events'}
        </div>
      </TableCell>
      <TableCell className="font-mono text-xs whitespace-nowrap">{conditionText(rule)}</TableCell>
      <TableCell>
        <StatusBadges rule={rule} />
      </TableCell>
      <TableCell className="text-right tabular-nums">{formatValue(rule.state.lastValue)}</TableCell>
      <TableCell className="whitespace-nowrap text-muted-foreground">{formatTime(rule.state.lastEvaluatedAt)}</TableCell>
      <TableCell className="text-right">
        {canEdit && (
          <div className="flex justify-end gap-2">
            <Button variant="outline" size="xs" disabled={busy} aria-label={`Edit ${rule.title}`} onClick={onEdit}>
              Edit
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy || rule.channelIds.length === 0}
              aria-label={`Send test for ${rule.title}`}
              title={rule.channelIds.length > 0 ? undefined : 'Choose a channel first'}
              onClick={() => test.mutate()}
            >
              {test.isPending ? 'Sending…' : 'Test'}
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy}
              aria-label={`${rule.muted ? 'Unmute' : 'Mute'} ${rule.title}`}
              onClick={() => mute.mutate()}
            >
              {rule.muted ? 'Unmute' : 'Mute'}
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy}
              aria-label={`Delete ${rule.title}`}
              onClick={() => {
                if (window.confirm(`Delete “${rule.title}” and its history? This can’t be undone.`)) remove.mutate()
              }}
            >
              Delete
            </Button>
          </div>
        )}
        {message && (
          <p role={message.error ? 'alert' : 'status'} className={`mt-1 text-xs ${message.error ? 'text-destructive' : 'text-muted-foreground'}`}>
            {message.text}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}

const kindLabels: Record<AlertHistoryEntry['kind'], string> = {
  fired: 'Fired',
  reminder: 'Still firing',
  resolved: 'Resolved',
  error: 'Query error',
  test: 'Test',
  capped: 'Too many groups',
  removed: 'Group removed',
}

const deliveryLabels: Record<AlertHistoryEntry['delivery'], string> = {
  none: '—',
  sent: 'Sent',
  failed: 'Failed',
  muted: 'Muted',
  suppressed: 'Suppressed',
}

/** The rule's channels by name, in the order of the channel list. */
const channelNames = (rule: AlertRule, channels: Channel[] | undefined) =>
  (channels ?? []).filter((c) => rule.channelIds.includes(c.id)).map((c) => `${c.name} (${kindLabel(c.kind)})`)

/** How the rule's signals narrow its query, in words; undefined if it has none. */
const signalsText = (rule: AlertRule, signals: Signal[] | undefined) =>
  rule.signalIds.length === 0
    ? undefined
    : (signals && describeSignals(signals.filter((s) => rule.signalIds.includes(s.id)))) ?? `${rule.signalIds.length} signals`

function RuleDetails({ rule, canEdit }: { rule: AlertRule; canEdit: boolean }) {
  const grouped = !!rule.state.groups
  // The history of one group, or of the whole rule. Kept with its name, so it stays listed after the group is dropped.
  const [groupFilter, setGroupFilter] = useState<{ id: string; name: string } | null>(null)
  const { data, isPending, isError } = useQuery(alertHistoryQuery(rule.id, groupFilter?.id))
  const { data: allHistory } = useQuery(alertHistoryQuery(rule.id))
  const { data: groups } = useQuery({ ...alertGroupsQuery(rule.id), enabled: grouped })
  const { data: channels } = useQuery(channelsQuery)
  const { data: signals } = useQuery(signalsQuery)
  const state = rule.state
  const notifies = channelNames(rule, channels)
  const narrowedBy = signalsText(rule, signals)
  // The groups to narrow the history to: the current ones, those in the history (dropped since), and the one chosen.
  const groupOptions = new Map<string, string>()
  for (const g of grouped ? (groups ?? []) : []) groupOptions.set(g.id, g.name)
  for (const e of allHistory ?? []) if (e.groupId && !groupOptions.has(e.groupId)) groupOptions.set(e.groupId, e.groupName ?? e.groupId)
  if (groupFilter && !groupOptions.has(groupFilter.id)) groupOptions.set(groupFilter.id, groupFilter.name)
  const showGroups = (data ?? []).some((e) => e.groupName != null)

  return (
    <section aria-labelledby="alert-details-heading" className="flex flex-col gap-3 rounded-md border p-4">
      <h2 id="alert-details-heading" className="text-base font-semibold tracking-tight">
        {rule.title}
      </h2>
      <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1 text-sm">
        {rule.kind === 'errorGroups' ? (
          <>
            <dt className="text-muted-foreground">Watches</dt>
            <dd>
              {conditionText(rule)}, checked every {rule.interval}. Each group fires once when it is new and again when it
              regresses; ignored groups never.
            </dd>
          </>
        ) : (
          <>
            <dt className="text-muted-foreground">Query</dt>
            <dd className="font-mono text-xs leading-5 break-all">{rule.query || 'all events'}</dd>
            {narrowedBy && (
              <>
                <dt className="text-muted-foreground">Signals</dt>
                <dd>{narrowedBy}</dd>
              </>
            )}
            <dt className="text-muted-foreground">Condition</dt>
            <dd>
              {conditionText(rule)}, checked every {rule.interval}
            </dd>
            <dt className="text-muted-foreground">Suppression</dt>
            <dd>{rule.suppressFor === '0s' ? 'Notify once per firing' : `At most one firing notification per ${rule.suppressFor}`}</dd>
          </>
        )}
        <dt className="text-muted-foreground">Notifies</dt>
        <dd>{notifies.length > 0 ? notifies.join(', ') : 'No channels: state is tracked here only'}</dd>
        {state.firingSince && (
          <>
            <dt className="text-muted-foreground">Firing since</dt>
            <dd>{formatTime(state.firingSince)}</dd>
          </>
        )}
        <dt className="text-muted-foreground">Last notified</dt>
        <dd>{formatTime(state.lastNotifiedAt)}</dd>
        {state.lastError && (
          <>
            <dt className="text-muted-foreground">Last error</dt>
            <dd className="text-destructive">{state.lastError}</dd>
          </>
        )}
        {state.notificationError && (
          <>
            <dt className="text-muted-foreground">Notification error</dt>
            <dd className="text-destructive">{state.notificationError}</dd>
          </>
        )}
      </dl>

      {grouped && <GroupsSection rule={rule} canEdit={canEdit} />}

      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">History</h3>
        {groupOptions.size > 0 && (
          <select
            aria-label="Show history of"
            value={groupFilter?.id ?? ''}
            onChange={(e) =>
              setGroupFilter(e.target.value ? { id: e.target.value, name: groupOptions.get(e.target.value) ?? e.target.value } : null)
            }
            className={`${selectClass} w-64`}
          >
            <option value="">All groups</option>
            {[...groupOptions].map(([id, name]) => (
              <option key={id} value={id}>
                {name}
              </option>
            ))}
          </select>
        )}
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading history…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the history.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">Nothing yet. Fires, resolves, errors and tests show up here.</p>
      ) : (
        <Table aria-label={`History of ${rule.title}`}>
          <TableHeader>
            <TableRow>
              <TableHead>Time</TableHead>
              <TableHead>Event</TableHead>
              {showGroups && <TableHead>Group</TableHead>}
              <TableHead className="text-right">Value</TableHead>
              <TableHead>Notification</TableHead>
              <TableHead>Detail</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((entry) => (
              <TableRow key={entry.id}>
                <TableCell className="whitespace-nowrap">{formatTime(entry.at)}</TableCell>
                <TableCell>{kindLabels[entry.kind]}</TableCell>
                {showGroups && <TableCell className="max-w-xs text-xs break-all">{entry.groupName ?? '—'}</TableCell>}
                <TableCell className="text-right tabular-nums">{formatValue(entry.value)}</TableCell>
                <TableCell className={entry.delivery === 'failed' ? 'text-destructive' : undefined}>
                  {deliveryLabels[entry.delivery]}
                </TableCell>
                <TableCell className="max-w-md text-xs whitespace-normal text-muted-foreground">{entry.detail}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

/** A grouped rule's groups, each with its own state; Editors mute, unmute and remove them one by one. */
function GroupsSection({ rule, canEdit }: { rule: AlertRule; canEdit: boolean }) {
  const { data, isPending, isError } = useQuery(alertGroupsQuery(rule.id))

  return (
    <>
      <h3 className="text-sm font-semibold">Groups</h3>
      {rule.state.groups?.capped && (
        <p role="status" className="text-sm text-muted-foreground">
          The query returned more groups than are evaluated per rule: only the ones furthest past the threshold are
          tracked and notified. Narrow the query or group by fewer values.
        </p>
      )}
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading groups…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the groups.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No groups yet. They show up once an evaluation returns some.</p>
      ) : (
        <Table aria-label={`Groups of ${rule.title}`}>
          <TableHeader>
            <TableRow>
              <TableHead>Group</TableHead>
              <TableHead>Status</TableHead>
              <TableHead className="text-right">Last value</TableHead>
              <TableHead>Firing since</TableHead>
              <TableHead>Last seen</TableHead>
              {canEdit && (
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((group) => (
              <GroupRow key={group.id} rule={rule} group={group} canEdit={canEdit} />
            ))}
          </TableBody>
        </Table>
      )}
    </>
  )
}

function GroupRow({ rule, group, canEdit }: { rule: AlertRule; group: AlertGroup; canEdit: boolean }) {
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const mute = useMutation({
    mutationFn: () => setAlertGroupMuted(rule.id, group.id, !group.muted),
    onMutate: () => setError(null),
    onError: (e) => setError(errorsFrom(e, 'Couldn’t save. Try again.').form ?? 'Couldn’t save. Try again.'),
    onSettled: () => queryClient.invalidateQueries({ queryKey: alertGroupsQuery(rule.id).queryKey }),
  })
  const remove = useMutation({
    mutationFn: () => deleteAlertGroup(rule.id, group.id),
    onMutate: () => setError(null),
    onError: (e) => setError(errorsFrom(e, 'Couldn’t remove. Try again.').form ?? 'Couldn’t remove. Try again.'),
    // The rule's state and history change with it.
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['alerts'] }),
  })

  return (
    <TableRow>
      <TableCell className="max-w-xs font-mono text-xs break-all">{group.name}</TableCell>
      <TableCell>
        <div className="flex flex-wrap gap-1">
          {group.status === 'firing' ? <Badge variant="destructive">Firing</Badge> : <Badge variant="secondary">OK</Badge>}
          {group.muted && <Badge variant="outline">Muted</Badge>}
        </div>
      </TableCell>
      <TableCell className="text-right tabular-nums">{formatValue(group.lastValue)}</TableCell>
      <TableCell className="whitespace-nowrap">{formatTime(group.firingSince)}</TableCell>
      <TableCell className="whitespace-nowrap text-muted-foreground">{formatTime(group.lastSeenAt)}</TableCell>
      {canEdit && (
        <TableCell className="text-right">
          <div className="flex justify-end gap-1">
            <Button
              variant="outline"
              size="xs"
              disabled={mute.isPending || remove.isPending}
              aria-label={`${group.muted ? 'Unmute' : 'Mute'} ${group.name}`}
              onClick={() => mute.mutate()}
            >
              {group.muted ? 'Unmute' : 'Mute'}
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={mute.isPending || remove.isPending}
              aria-label={`Remove ${group.name}`}
              onClick={() => {
                if (
                  window.confirm(
                    `Remove “${group.name}”? Its state and mute are forgotten and no resolve is sent; it comes back as a new group if the query returns it again.`,
                  )
                )
                  remove.mutate()
              }}
            >
              Remove
            </Button>
          </div>
          {error && (
            <p role="alert" className="mt-1 text-xs text-destructive">
              {error}
            </p>
          )}
        </TableCell>
      )}
    </TableRow>
  )
}

type FormState = {
  title: string
  kind: AlertRuleKind
  service: string
  environment: string
  query: string
  operator: AlertOperator
  threshold: string
  window: string
  interval: string
  suppressFor: string
  muted: boolean
  channelIds: number[]
  signalIds: number[]
}

const toForm = (rule: AlertRule | null): FormState => ({
  title: rule?.title ?? '',
  kind: rule?.kind ?? 'query',
  service: rule?.service ?? '',
  environment: rule?.environment ?? '',
  query: rule?.query ?? "@Level = 'Error'",
  operator: rule?.operator ?? '>',
  threshold: rule ? String(rule.threshold) : '10',
  window: rule?.window ?? '5m',
  interval: rule?.interval ?? '1m',
  suppressFor: rule?.suppressFor ?? '30m',
  muted: rule?.muted ?? false,
  channelIds: rule?.channelIds ?? [],
  signalIds: rule?.signalIds ?? [],
})

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.title.trim()) errors.title = 'Enter a title.'
  // An error-group rule has no condition, window or suppression: only its interval is checked.
  const errorGroups = form.kind === 'errorGroups'
  if (!errorGroups && (form.threshold.trim() === '' || !Number.isFinite(Number(form.threshold)))) errors.threshold = 'Enter a number.'
  for (const field of errorGroups ? (['interval'] as const) : (['window', 'interval', 'suppressFor'] as const)) {
    if (!durationPattern.test(form[field].trim())) errors[field] = 'Enter a duration such as 30s, 5m, 1h or 1d.'
  }
  return errors
}

function RuleForm({ rule, onDone }: { rule: AlertRule | null; onDone: (saved: AlertRule | null) => void }) {
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState(() => toForm(rule))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))
  const { data: channels } = useQuery(channelsQuery)
  const { data: signals, isError: signalsFailed, isFetching: signalsFetching } = useQuery(signalsQuery)
  const toggleChannel = (channelId: number, on: boolean) =>
    setForm((f) => ({ ...f, channelIds: on ? [...f.channelIds, channelId] : f.channelIds.filter((c) => c !== channelId) }))
  // Chosen signals the list no longer has (deleted meanwhile; they can't be checked or unchecked). Never dropped
  // silently (the rule would save broader than chosen): the user removes them first, and the server refuses them too.
  // Judged only on a list fetched successfully since it changed: a stale cached list may lack a signal added since.
  const missingSignals = signals && !signalsFetching && !signalsFailed ? form.signalIds.filter((s) => !signals.some((known) => known.id === s)) : []
  const removeMissingSignals = () => {
    setForm((f) => ({ ...f, signalIds: f.signalIds.filter((s) => !missingSignals.includes(s)) }))
    setErrors((e) => Object.fromEntries(Object.entries(e).filter(([key]) => key !== 'signalIds')))
  }

  const save = useMutation({
    mutationFn: (input: AlertRuleInput) => (rule ? updateAlert(rule.id, input) : createAlert(input)),
    onSuccess: (saved) => {
      void queryClient.invalidateQueries({ queryKey: alertsQuery.queryKey })
      onDone(saved)
    },
    onError: (error) => {
      const next = errorsFrom(error, 'Couldn’t save the rule. Try again.')
      setErrors(next)
      // A chosen signal was deleted meanwhile: reload the list, so the form shows which chosen ones are gone.
      if (next.signalIds) void queryClient.invalidateQueries({ queryKey: signalsQuery.queryKey })
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    if (missingSignals.length > 0 && form.kind !== 'errorGroups') next.signalIds = 'Remove the chosen signals that no longer exist, or the rule would match more than chosen.'
    setErrors(next)
    if (Object.keys(next).length > 0) return
    save.mutate({
      title: form.title.trim(),
      query: form.query.trim(),
      operator: form.operator,
      threshold: Number(form.threshold),
      window: form.window.trim(),
      interval: form.interval.trim(),
      suppressFor: form.suppressFor.trim(),
      muted: form.muted,
      channelIds: form.channelIds,
      // An error-group rule takes no signals (the server refuses them).
      signalIds: form.kind === 'errorGroups' ? [] : form.signalIds,
      kind: form.kind,
      service: form.kind === 'errorGroups' ? form.service.trim() || null : null,
      environment: form.kind === 'errorGroups' ? form.environment.trim() || null : null,
    })
  }

  const errorId = (field: string) => `${id}-${field}-error`
  const describedBy = (field: string, hint = false) =>
    [hint ? `${id}-${field}-hint` : null, errors[field] ? errorId(field) : null].filter(Boolean).join(' ') || undefined
  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={errorId(field)} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null
  const field = (name: keyof FormState, label: string, control: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {control}
      {hint && (
        <p id={`${id}-${name}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {fieldError(name)}
    </div>
  )
  const durationInput = (name: 'window' | 'interval' | 'suppressFor') => (
    <Input
      id={`${id}-${name}`}
      value={form[name]}
      onChange={(e) => set(name, e.target.value)}
      className="w-28 font-mono"
      autoComplete="off"
      aria-invalid={!!errors[name]}
      aria-describedby={describedBy(name, true)}
    />
  )

  return (
    <form
      aria-label={rule ? `Edit ${rule.title}` : 'New alert rule'}
      onSubmit={submit}
      noValidate
      className="flex max-w-2xl flex-col gap-4 rounded-md border p-4"
    >
      {field(
        'title',
        'Title',
        <Input
          id={`${id}-title`}
          value={form.title}
          onChange={(e) => set('title', e.target.value)}
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.title}
          aria-describedby={describedBy('title')}
        />,
      )}

      {field(
        'kind',
        'Fires on',
        <select
          id={`${id}-kind`}
          value={form.kind}
          onChange={(e) => set('kind', e.target.value as AlertRuleKind)}
          className={`${selectClass} w-fit`}
          aria-describedby={describedBy('kind', true)}
        >
          <option value="query">A query’s value</option>
          <option value="errorGroups">New or regressed error groups</option>
        </select>,
        form.kind === 'errorGroups'
          ? 'Fires once for each error group that appears, and again when a resolved one comes back; ignored groups never fire. Each notification lists the groups with links to them.'
          : 'Evaluates a query over a recent window and fires while its value meets the condition.',
      )}

      {form.kind === 'errorGroups' ? (
        <div className="flex flex-wrap gap-6">
          {field(
            'service',
            'Service',
            <Input
              id={`${id}-service`}
              value={form.service}
              onChange={(e) => set('service', e.target.value)}
              className="w-56"
              autoComplete="off"
              aria-invalid={!!errors.service}
              aria-describedby={describedBy('service', true)}
            />,
            'Optional: only groups seen in this service.',
          )}
          {field(
            'environment',
            'Environment',
            <Input
              id={`${id}-environment`}
              value={form.environment}
              onChange={(e) => set('environment', e.target.value)}
              className="w-56"
              autoComplete="off"
              aria-invalid={!!errors.environment}
              aria-describedby={describedBy('environment', true)}
            />,
            'Optional: only groups seen in this environment.',
          )}
        </div>
      ) : (
        <>
        {field(
          'query',
          'Query',
          <Textarea
            id={`${id}-query`}
            value={form.query}
            onChange={(e) => set('query', e.target.value)}
            spellCheck={false}
            className="min-h-10 font-mono"
            aria-invalid={!!errors.query}
            aria-describedby={describedBy('query', true)}
          />,
          <>
            A filter counts the events it matches (<code className="font-mono">@Level = 'Error'</code>). For another
            number, use one aggregate (<code className="font-mono">select avg(Elapsed) where @Service = 'api'</code>).
            Add <code className="font-mono">group by @Service</code> to check each service on its own: each group fires,
            resolves and notifies separately, and at most a server-set number of groups (100 by default) is checked, those
            furthest past the threshold first.
          </>,
        )}

        <fieldset className="flex flex-col gap-2">
          <legend className="mb-2 text-sm font-medium">Condition</legend>
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-sm text-muted-foreground">Fire when the value is</span>
            <select
              aria-label="Operator"
              value={form.operator}
              onChange={(e) => set('operator', e.target.value as AlertOperator)}
              className={`${selectClass} w-20 font-mono`}
            >
              {alertOperators.map((op) => (
                <option key={op} value={op}>
                  {op}
                </option>
              ))}
            </select>
            <Input
              aria-label="Threshold"
              inputMode="decimal"
              value={form.threshold}
              onChange={(e) => set('threshold', e.target.value)}
              className="w-28 tabular-nums"
              aria-invalid={!!errors.threshold}
              aria-describedby={errors.threshold ? errorId('threshold') : undefined}
            />
            <span className="text-sm text-muted-foreground">over the last</span>
            <Input
              aria-label="Window"
              value={form.window}
              onChange={(e) => set('window', e.target.value)}
              className="w-24 font-mono"
              autoComplete="off"
              aria-invalid={!!errors.window}
              aria-describedby={errors.window ? errorId('window') : undefined}
            />
          </div>
          {fieldError('operator')}
          {fieldError('threshold')}
          {fieldError('window')}
        </fieldset>
        </>
      )}

      <div className="flex flex-wrap gap-6">
        {field('interval', 'Check every', durationInput('interval'), 'At least 10s.')}
        {form.kind !== 'errorGroups' &&
          field(
            'suppressFor',
            'Suppress for',
            durationInput('suppressFor'),
            'After a firing notification, wait this long before another (a reminder if still firing). 0s: once per firing.',
          )}
      </div>

      {form.kind !== 'errorGroups' && (
        <fieldset className="flex flex-col gap-2" aria-describedby={describedBy('signalIds', true)}>
          <legend className="mb-2 text-sm font-medium">Signals</legend>
          {missingSignals.length > 0 && (
            <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-destructive">
              <span>
                {missingSignals.length === 1 ? '1 chosen signal no longer exists.' : `${missingSignals.length} chosen signals no longer exist.`}
              </span>
              <Button type="button" variant="outline" size="sm" onClick={removeMissingSignals}>
                Remove {missingSignals.length === 1 ? 'it' : 'them'}
              </Button>
            </div>
          )}
          {signalsFailed && form.signalIds.length === 0 ? (
            <p className="text-sm text-muted-foreground">Couldn’t load signals.</p>
          ) : signals === undefined ? (
            <p className="text-sm text-muted-foreground">{signalsFailed ? 'Couldn’t load signals; the rule keeps its signals.' : 'Loading signals…'}</p>
          ) : signals.length === 0 ? (
            <p id={`${id}-signalIds-hint`} className="text-sm text-muted-foreground">
              No signals yet. Save filters as signals on the Events page to narrow rules by them.
            </p>
          ) : (
            <>
              <SignalChecklist signals={signals} selected={form.signalIds} onChange={(ids) => set('signalIds', ids)} label="Narrow by signals" />
              <p id={`${id}-signalIds-hint`} className="text-sm text-muted-foreground">
                Narrows the query: any checked signal of a group, and every group. Editing a signal changes the rules that use it.
              </p>
            </>
          )}
          {fieldError('signalIds')}
        </fieldset>
      )}

      <fieldset className="flex flex-col gap-2" aria-describedby={describedBy('channelIds', true)}>
        <legend className="mb-2 text-sm font-medium">Notify</legend>
        {channels === undefined ? (
          <p className="text-sm text-muted-foreground">Loading channels…</p>
        ) : channels.length === 0 ? (
          <p id={`${id}-channelIds-hint`} className="text-sm text-muted-foreground">
            No channels yet. Add one under Channels below; until then the rule only tracks its state here.
          </p>
        ) : (
          <>
            {channels.map((channel) => (
              <label key={channel.id} className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={form.channelIds.includes(channel.id)}
                  onChange={(e) => toggleChannel(channel.id, e.target.checked)}
                  className="size-4"
                />
                {channel.name}
                <span className="text-muted-foreground">{kindLabel(channel.kind)}</span>
              </label>
            ))}
            <p id={`${id}-channelIds-hint`} className="text-sm text-muted-foreground">
              Each chosen channel gets the fire and resolve notifications. None: the rule only tracks its state here.
            </p>
          </>
        )}
        {fieldError('channelIds')}
      </fieldset>

      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={form.muted} onChange={(e) => set('muted', e.target.checked)} className="size-4" />
        Muted (keep evaluating, send nothing)
      </label>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : rule ? 'Save rule' : 'Create rule'}
        </Button>
        <Button type="button" variant="ghost" onClick={() => onDone(null)} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
