import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  ApiError,
  alertHistoryQuery,
  alertOperators,
  alertsQuery,
  authStateQuery,
  createAlert,
  deleteAlert,
  setAlertMuted,
  testAlert,
  updateAlert,
  type AlertHistoryEntry,
  type AlertOperator,
  type AlertRule,
  type AlertRuleInput,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

const durationPattern = /^\d{1,6}\s*[smhd]$/i

const formatTime = (iso: string | null) => (iso ? new Date(iso).toLocaleString() : '—')

const formatValue = (value: number | null) => (value === null ? '—' : value.toLocaleString(undefined, { maximumFractionDigits: 3 }))

/** Field errors from a failed request, or `form` with a fallback message. */
function errorsFrom(error: Error, fallback: string): Record<string, string> {
  const fieldErrors = error instanceof ApiError ? error.errors : {}
  return Object.keys(fieldErrors).length > 0
    ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
    : { form: (error instanceof ApiError && error.title) || fallback }
}

/** Short, human-readable condition: `> 3 in 1m`. */
const conditionText = (rule: AlertRule) => `${rule.operator} ${rule.threshold.toLocaleString()} in ${rule.window}`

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
            Each rule counts matching events (or computes one aggregate) over a recent window, on a schedule, and calls
            its webhook when the condition starts and stops being met.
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

      {selected && <RuleDetails rule={selected} />}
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
      {rule.state.lastError && <Badge variant="outline">Query error</Badge>}
      {rule.state.notificationError && <Badge variant="outline">Webhook failing</Badge>}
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
              disabled={busy || !rule.hasWebhook}
              aria-label={`Send test for ${rule.title}`}
              title={rule.hasWebhook ? undefined : 'Add a webhook URL first'}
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
}

const deliveryLabels: Record<AlertHistoryEntry['delivery'], string> = {
  none: '—',
  sent: 'Sent',
  failed: 'Failed',
  muted: 'Muted',
  suppressed: 'Suppressed',
}

function RuleDetails({ rule }: { rule: AlertRule }) {
  const { data, isPending, isError } = useQuery(alertHistoryQuery(rule.id))
  const state = rule.state

  return (
    <section aria-labelledby="alert-details-heading" className="flex flex-col gap-3 rounded-md border p-4">
      <h2 id="alert-details-heading" className="text-base font-semibold tracking-tight">
        {rule.title}
      </h2>
      <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1 text-sm">
        <dt className="text-muted-foreground">Query</dt>
        <dd className="font-mono text-xs leading-5 break-all">{rule.query || 'all events'}</dd>
        <dt className="text-muted-foreground">Condition</dt>
        <dd>
          {conditionText(rule)}, checked every {rule.interval}
        </dd>
        <dt className="text-muted-foreground">Suppression</dt>
        <dd>{rule.suppressFor === '0s' ? 'Notify once per firing' : `At most one firing notification per ${rule.suppressFor}`}</dd>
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
            <dt className="text-muted-foreground">Webhook error</dt>
            <dd className="text-destructive">{state.notificationError}</dd>
          </>
        )}
      </dl>

      <h3 className="text-sm font-semibold">History</h3>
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

type FormState = {
  title: string
  query: string
  operator: AlertOperator
  threshold: string
  window: string
  interval: string
  suppressFor: string
  muted: boolean
  webhookUrl: string
  webhookSecret: string
}

const toForm = (rule: AlertRule | null): FormState => ({
  title: rule?.title ?? '',
  query: rule?.query ?? "@Level = 'Error'",
  operator: rule?.operator ?? '>',
  threshold: rule ? String(rule.threshold) : '10',
  window: rule?.window ?? '5m',
  interval: rule?.interval ?? '1m',
  suppressFor: rule?.suppressFor ?? '30m',
  muted: rule?.muted ?? false,
  webhookUrl: rule?.webhookUrl ?? '',
  webhookSecret: rule?.webhookSecret ?? '',
})

/** 32 random bytes, hex: a webhook signing secret. */
function generateSecret(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(32))
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('')
}

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.title.trim()) errors.title = 'Enter a title.'
  if (form.threshold.trim() === '' || !Number.isFinite(Number(form.threshold))) errors.threshold = 'Enter a number.'
  for (const field of ['window', 'interval', 'suppressFor'] as const) {
    if (!durationPattern.test(form[field].trim())) errors[field] = 'Enter a duration such as 30s, 5m, 1h or 1d.'
  }
  const url = form.webhookUrl.trim()
  if (url && !/^https?:\/\//i.test(url)) errors.webhookUrl = 'Enter an http:// or https:// URL.'
  return errors
}

function RuleForm({ rule, onDone }: { rule: AlertRule | null; onDone: (saved: AlertRule | null) => void }) {
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState(() => toForm(rule))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: AlertRuleInput) => (rule ? updateAlert(rule.id, input) : createAlert(input)),
    onSuccess: (saved) => {
      void queryClient.invalidateQueries({ queryKey: alertsQuery.queryKey })
      onDone(saved)
    },
    onError: (error) => setErrors(errorsFrom(error, 'Couldn’t save the rule. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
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
      webhookUrl: form.webhookUrl.trim() || null,
      webhookSecret: form.webhookSecret || null,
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
          number, use one aggregate without group by (
          <code className="font-mono">select avg(Elapsed) where @Service = 'api'</code>).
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

      <div className="flex flex-wrap gap-6">
        {field('interval', 'Check every', durationInput('interval'), 'At least 10s.')}
        {field(
          'suppressFor',
          'Suppress for',
          durationInput('suppressFor'),
          'After a firing notification, wait this long before another (a reminder if still firing). 0s: once per firing.',
        )}
      </div>

      {field(
        'webhookUrl',
        'Webhook URL',
        <Input
          id={`${id}-webhookUrl`}
          type="url"
          value={form.webhookUrl}
          onChange={(e) => set('webhookUrl', e.target.value)}
          placeholder="https://hooks.example.com/telltail"
          autoComplete="off"
          aria-invalid={!!errors.webhookUrl}
          aria-describedby={describedBy('webhookUrl', true)}
        />,
        'Receives a JSON POST when the rule fires and resolves. Leave empty to only track state here.',
      )}

      {field(
        'webhookSecret',
        'Signing secret',
        <div className="flex gap-2">
          <Input
            id={`${id}-webhookSecret`}
            value={form.webhookSecret}
            onChange={(e) => set('webhookSecret', e.target.value)}
            className="font-mono"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={!!errors.webhookSecret}
            aria-describedby={describedBy('webhookSecret', true)}
          />
          <Button type="button" variant="outline" onClick={() => set('webhookSecret', generateSecret())}>
            Generate
          </Button>
        </div>,
        <>
          Optional. Deliveries then carry <code className="font-mono">X-TellTail-Signature: sha256=…</code>, an HMAC of
          the <code className="font-mono">X-TellTail-Timestamp</code> header, a dot and the body.
        </>,
      )}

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
