import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { Link } from '@tanstack/react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, X } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  authStateQuery,
  createHttpCheck,
  deleteHttpCheck,
  errorsFrom,
  httpCheckConfigQuery,
  httpCheckMethods,
  httpChecksQuery,
  runHttpCheck,
  updateHttpCheck,
  type HttpCheck,
  type HttpCheckInput,
  type HttpCheckMethod,
  type HttpCheckOutcome,
  type HttpCheckRun,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatDateTime, formatEvery } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** The server's limit (`HttpCheckEndpoints.MaxChecks`). */
const maxChecks = 200

const outcomeText: Record<HttpCheckOutcome, string> = {
  ok: 'OK',
  status: 'Unexpected status',
  body: 'Body doesn’t match',
  timeout: 'Timed out',
  dns: 'Name didn’t resolve',
  connect: 'Couldn’t connect',
  tls: 'TLS failed',
  blocked: 'Address not allowed',
  redirect: 'Redirect failed',
  error: 'Failed',
}

/** Host and path: the query string can hold a token. */
function target(url: string): string {
  try {
    const parsed = new URL(url)
    return `${parsed.host}${parsed.pathname}`
  } catch {
    return url
  }
}

const withBody = (method: HttpCheckMethod) => method === 'POST' || method === 'PUT' || method === 'PATCH'

/** Checks: synthetic HTTP checks whose runs are events. Everyone sees them; Editors manage and run them. */
export function HttpChecksPage() {
  const { data, isPending, isError } = useQuery(httpChecksQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [editing, setEditing] = useState<HttpCheck | 'new' | null>(null)
  const atLimit = (data?.length ?? 0) >= maxChecks

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Checks</h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            HTTP checks request a URL on a schedule. Every run is an event (
            <code className="font-mono">@Service = &apos;telltail.httpcheck&apos;</code>) with its status, latency and
            outcome, so you can search, chart and alert on them.
          </p>
        </div>
        {canEdit && editing === null && data && (
          <Button size="sm" disabled={atLimit} onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New check
          </Button>
        )}
      </div>

      {editing !== null && (
        <CheckForm key={editing === 'new' ? 'new' : editing.id} check={editing === 'new' ? null : editing} onDone={() => setEditing(null)} />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading checks…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load checks. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No checks yet.{canEdit ? ' Add one to watch an endpoint’s uptime.' : ''}</p>
      ) : (
        <>
          <Table aria-label="Checks">
            <TableHeader>
              <TableRow>
                <TableHead>Check</TableHead>
                <TableHead>Request</TableHead>
                <TableHead>Every</TableHead>
                <TableHead>Latest result</TableHead>
                <TableHead className="text-right">Latency</TableHead>
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {data.map((check) => (
                <CheckRow key={check.id} check={check} canEdit={canEdit} editing={editing !== null} onEdit={() => setEditing(check)} />
              ))}
            </TableBody>
          </Table>
          <p className="text-sm text-muted-foreground">
            The latest result is saved when the outcome changes and at least once a minute; the check’s events have every
            run.
          </p>
        </>
      )}
    </div>
  )
}

function LatestResult({ check }: { check: HttpCheck }) {
  const run = check.lastRun
  if (!run) return <span className="text-muted-foreground">Not run yet</span>
  return (
    <div className="flex flex-col gap-0.5">
      <span className="flex items-center gap-2">
        <Badge variant={run.success ? 'secondary' : 'destructive'}>{outcomeText[run.outcome] ?? run.outcome}</Badge>
        {run.statusCode !== null && <span className="font-mono text-xs">{run.statusCode}</span>}
      </span>
      {run.error && <span className="text-xs text-destructive">{run.error}</span>}
      <span className="text-xs text-muted-foreground">{formatDateTime(run.at)}</span>
    </div>
  )
}

function runMessage(run: HttpCheckRun): string {
  const status = run.statusCode === null ? '' : `${run.statusCode}, `
  const certificate =
    run.certificateExpiresInDays === null
      ? ''
      : run.certificateExpiresInDays < 0
        ? ' The certificate has expired.'
        : ` The certificate expires in ${run.certificateExpiresInDays} ${run.certificateExpiresInDays === 1 ? 'day' : 'days'}.`
  return run.success
    ? `OK: ${status}${run.durationMs} ms.${certificate}`
    : `Failed (${outcomeText[run.outcome] ?? run.outcome}): ${run.error ?? ''}${certificate}`
}

function CheckRow({ check, canEdit, editing, onEdit }: { check: HttpCheck; canEdit: boolean; editing: boolean; onEdit: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const invalidate = () => queryClient.invalidateQueries({ queryKey: httpChecksQuery.queryKey })
  const remove = useMutation({
    mutationFn: () => deleteHttpCheck(check.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onError: (e) => mounted() && setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true }),
    onSettled: invalidate,
  })
  const run = useMutation({
    mutationFn: () => runHttpCheck(check.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onSuccess: (result) => mounted() && setMessage({ text: runMessage(result), error: !result.success }),
    onError: () => mounted() && setMessage({ text: 'Couldn’t run the check. Try again.', error: true }),
    onSettled: invalidate,
  })
  const busy = remove.isPending || run.isPending

  return (
    <TableRow>
      <TableCell className="font-medium">
        <div className="flex items-center gap-2">
          {check.name}
          {!check.enabled && <Badge variant="outline">Disabled</Badge>}
        </div>
      </TableCell>
      <TableCell className="max-w-xs truncate text-muted-foreground">
        <span className="font-mono text-xs">{check.method}</span> {target(check.url)}
      </TableCell>
      <TableCell className="text-muted-foreground">{formatEvery(check.intervalSeconds)}</TableCell>
      <TableCell className="max-w-xs text-sm">
        <LatestResult check={check} />
      </TableCell>
      <TableCell className="text-right tabular-nums">
        {check.lastRun?.durationMs != null ? `${check.lastRun.durationMs} ms` : '—'}
      </TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="xs" asChild>
            <Link to="/events" search={{ filter: `CheckId = ${check.id}` }} aria-label={`Events of ${check.name}`}>
              Events
            </Link>
          </Button>
          {canEdit && (
            <>
              <Button variant="outline" size="xs" disabled={busy || editing} aria-label={`Edit ${check.name}`} onClick={onEdit}>
                Edit
              </Button>
              <Button variant="outline" size="xs" disabled={busy} aria-label={`Run ${check.name} now`} onClick={() => run.mutate()}>
                {run.isPending ? 'Running…' : 'Run now'}
              </Button>
              <Button
                variant="outline"
                size="xs"
                disabled={busy}
                aria-label={`Delete ${check.name}`}
                onClick={() => {
                  if (window.confirm(`Delete the check “${check.name}”? Its events are kept.`)) remove.mutate()
                }}
              >
                Delete
              </Button>
            </>
          )}
        </div>
        {message && (
          <p role={message.error ? 'alert' : 'status'} className={`mt-1 text-xs ${message.error ? 'text-destructive' : 'text-muted-foreground'}`}>
            {message.text}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}

type Pair = { key: number; name: string; value: string; saved: boolean }

type FormState = {
  name: string
  url: string
  method: HttpCheckMethod
  headers: Pair[]
  body: string
  contentType: string
  intervalSeconds: string
  timeoutSeconds: string
  expectedStatus: string
  expectedBody: string
  expectedBodyIsRegex: boolean
  followRedirects: boolean
  properties: Pair[]
  enabled: boolean
}

let nextKey = 0
const pair = (name = '', value = '', saved = false): Pair => ({ key: nextKey++, name, value, saved })

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.name.trim()) errors.name = 'Enter a name.'
  if (!/^https?:\/\/\S+$/i.test(form.url.trim())) errors.url = 'Enter an http:// or https:// URL.'
  const interval = Number(form.intervalSeconds)
  if (!Number.isInteger(interval) || interval < 10 || interval > 86_400) errors.intervalSeconds = 'Enter 10 to 86400 seconds.'
  const timeout = Number(form.timeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 60) errors.timeoutSeconds = 'Enter 1 to 60 seconds.'
  else if (!errors.intervalSeconds && timeout > interval) errors.timeoutSeconds = 'Use a timeout no longer than the interval.'
  if (form.headers.some((h) => !h.name.trim() || (!h.saved && !h.value.trim())))
    errors.headers = 'Give every header a name and a value (or remove it).'
  if (form.properties.some((p) => !p.name.trim())) errors.properties = 'Give every property a name (or remove it).'
  return errors
}

function CheckForm({ check, onDone }: { check: HttpCheck | null; onDone: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: check?.name ?? '',
    url: check?.url ?? '',
    method: check?.method ?? 'GET',
    headers: (check?.headerNames ?? []).map((name) => pair(name, '', true)),
    body: check?.body ?? '',
    contentType: check?.contentType ?? '',
    intervalSeconds: String(check?.intervalSeconds ?? 60),
    timeoutSeconds: String(check?.timeoutSeconds ?? 10),
    expectedStatus: check?.expectedStatus ?? '200-299',
    expectedBody: check?.expectedBody ?? '',
    expectedBodyIsRegex: check?.expectedBodyIsRegex ?? false,
    followRedirects: check?.followRedirects ?? false,
    properties: Object.entries(check?.properties ?? {}).map(([name, value]) => pair(name, value)),
    enabled: check?.enabled ?? true,
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  // Every method is listed; those the server doesn't allow (HttpChecks:AllowedMethods) are marked. Unknown yet: all.
  const { data: config } = useQuery(httpCheckConfigQuery)
  const allowed = (method: HttpCheckMethod) => !config || config.allowedMethods.includes(method)
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: HttpCheckInput) => (check ? updateHttpCheck(check.id, input) : createHttpCheck(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: httpChecksQuery.queryKey })
      if (mounted()) onDone()
    },
    onError: (error) => mounted() && setErrors(errorsFrom(error, 'Couldn’t save the check. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    // A check saved before its method was disallowed can still be edited (it runs as blocked meanwhile).
    if (!allowed(form.method) && form.method !== check?.method) next.method = 'Choose a method this server allows.'
    setErrors(next)
    if (Object.keys(next).length > 0) return
    const body = withBody(form.method) ? form.body : ''
    save.mutate({
      name: form.name.trim(),
      url: form.url.trim(),
      method: form.method,
      // A saved header left empty keeps its value (null).
      headers: form.headers.map((h) => ({ name: h.name.trim(), value: h.saved && !h.value.trim() ? null : h.value.trim() })),
      body: body || null,
      contentType: body ? form.contentType.trim() || null : null,
      intervalSeconds: Number(form.intervalSeconds),
      timeoutSeconds: Number(form.timeoutSeconds),
      expectedStatus: form.expectedStatus.trim(),
      expectedBody: form.method === 'HEAD' ? null : form.expectedBody || null,
      expectedBodyIsRegex: form.expectedBodyIsRegex,
      followRedirects: form.followRedirects,
      properties: Object.fromEntries(form.properties.map((p) => [p.name.trim(), p.value])),
      enabled: form.enabled,
      version: check?.version,
    })
  }

  const errorId = (field: string) => `${id}-${field}-error`
  const describedBy = (field: string, hint = false) =>
    [hint ? `${id}-${field}-hint` : null, errors[field] ? errorId(field) : null].filter(Boolean).join(' ') || undefined
  const fieldError = (name: string) =>
    errors[name] && (
      <p id={errorId(name)} className="text-sm text-destructive">
        {errors[name]}
      </p>
    )
  const field = (name: string, label: string, control: ReactNode, hint?: ReactNode) => (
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

  const pairs = (key: 'headers' | 'properties', legend: string, hint: ReactNode, secret: boolean) => {
    const rows = form[key]
    const update = (index: number, change: Partial<Pair>) =>
      set(key, rows.map((row, i) => (i === index ? { ...row, ...change } : row)))
    return (
      <fieldset className="flex flex-col gap-2" aria-describedby={describedBy(key, true)}>
        <legend className="text-sm font-medium">{legend}</legend>
        <p id={`${id}-${key}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
        {rows.map((row, index) => (
          <div key={row.key} className="flex items-center gap-2">
            <Input
              aria-label={`${legend}: name ${index + 1}`}
              value={row.name}
              onChange={(e) => update(index, { name: e.target.value, saved: false })}
              placeholder={secret ? 'Authorization' : 'Team'}
              className="w-56"
              autoComplete="off"
              spellCheck={false}
              aria-invalid={!!errors[key]}
            />
            <Input
              aria-label={`${legend}: value ${index + 1}`}
              type={secret ? 'password' : 'text'}
              value={row.value}
              onChange={(e) => update(index, { value: e.target.value })}
              placeholder={row.saved ? 'Saved: leave empty to keep it' : secret ? 'Bearer …' : 'payments'}
              className="flex-1 font-mono"
              autoComplete={secret ? 'new-password' : 'off'}
              spellCheck={false}
              aria-invalid={!!errors[key]}
            />
            <Button
              type="button"
              variant="ghost"
              size="icon"
              aria-label={`Remove ${row.name || `${legend.toLowerCase()} ${index + 1}`}`}
              onClick={() => set(key, rows.filter((_, i) => i !== index))}
            >
              <X aria-hidden />
            </Button>
          </div>
        ))}
        <div>
          <Button type="button" variant="outline" size="xs" onClick={() => set(key, [...rows, pair()])}>
            <Plus aria-hidden />
            Add {secret ? 'header' : 'property'}
          </Button>
        </div>
        {fieldError(key)}
      </fieldset>
    )
  }

  return (
    <form
      aria-label={check ? `Edit ${check.name}` : 'New check'}
      onSubmit={submit}
      noValidate
      className="flex max-w-3xl flex-col gap-4 rounded-md border p-4"
    >
      {field(
        'name',
        'Name',
        <Input
          id={`${id}-name`}
          value={form.name}
          onChange={(e) => set('name', e.target.value)}
          placeholder="Login API"
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name')}
        />,
      )}

      <div className="flex gap-3">
        {field(
          'method',
          'Method',
          <select
            id={`${id}-method`}
            value={form.method}
            onChange={(e) => set('method', e.target.value as HttpCheckMethod)}
            className={`${selectClass} min-w-32`}
            aria-invalid={!!errors.method}
            aria-describedby={describedBy('method', !allowed(form.method))}
          >
            {httpCheckMethods.map((m) => (
              <option key={m} value={m} disabled={!allowed(m) && m !== form.method && m !== check?.method}>
                {allowed(m) ? m : `${m} (not allowed)`}
              </option>
            ))}
          </select>,
          !allowed(form.method) && (
            <>
              {form.method} isn’t allowed on this server; an admin can allow it with <code>HttpChecks:AllowedMethods</code>.
            </>
          ),
        )}
        <div className="flex-1">
          {field(
            'url',
            'URL',
            <Input
              id={`${id}-url`}
              type="url"
              value={form.url}
              onChange={(e) => set('url', e.target.value)}
              placeholder="https://api.example.com/health"
              autoComplete="off"
              spellCheck={false}
              aria-invalid={!!errors.url}
              aria-describedby={describedBy('url', true)}
            />,
            <>Everyone can see the URL and it is written into every event: put credentials in a header.</>,
          )}
        </div>
      </div>

      <div className="flex flex-wrap gap-3">
        {field(
          'intervalSeconds',
          'Interval (seconds)',
          <Input
            id={`${id}-intervalSeconds`}
            type="number"
            min={10}
            max={86_400}
            value={form.intervalSeconds}
            onChange={(e) => set('intervalSeconds', e.target.value)}
            className="w-40"
            aria-invalid={!!errors.intervalSeconds}
            aria-describedby={describedBy('intervalSeconds')}
          />,
        )}
        {field(
          'timeoutSeconds',
          'Timeout (seconds)',
          <Input
            id={`${id}-timeoutSeconds`}
            type="number"
            min={1}
            max={60}
            value={form.timeoutSeconds}
            onChange={(e) => set('timeoutSeconds', e.target.value)}
            className="w-40"
            aria-invalid={!!errors.timeoutSeconds}
            aria-describedby={describedBy('timeoutSeconds')}
          />,
        )}
        {field(
          'expectedStatus',
          'Expected status',
          <Input
            id={`${id}-expectedStatus`}
            value={form.expectedStatus}
            onChange={(e) => set('expectedStatus', e.target.value)}
            placeholder="200-299"
            className="w-56 font-mono"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={!!errors.expectedStatus}
            aria-describedby={describedBy('expectedStatus', true)}
          />,
          <>Codes and ranges, such as 200,204,301-302.</>,
        )}
      </div>

      {pairs(
        'headers',
        'Headers',
        <>Sent with every request. Values can’t be shown again once saved.</>,
        true,
      )}

      {withBody(form.method) && (
        <div className="flex flex-col gap-3">
          {field(
            'body',
            'Request body',
            <Textarea
              id={`${id}-body`}
              value={form.body}
              onChange={(e) => set('body', e.target.value)}
              placeholder='{"ping": true}'
              className="font-mono"
              rows={3}
              spellCheck={false}
              aria-invalid={!!errors.body}
              aria-describedby={describedBy('body')}
            />,
          )}
          {field(
            'contentType',
            'Content type',
            <Input
              id={`${id}-contentType`}
              value={form.contentType}
              onChange={(e) => set('contentType', e.target.value)}
              placeholder="application/json"
              className="w-72"
              autoComplete="off"
              spellCheck={false}
              aria-invalid={!!errors.contentType}
              aria-describedby={describedBy('contentType')}
            />,
          )}
        </div>
      )}

      {form.method !== 'HEAD' &&
        field(
          'expectedBody',
          'Expected body',
          <Input
            id={`${id}-expectedBody`}
            value={form.expectedBody}
            onChange={(e) => set('expectedBody', e.target.value)}
            placeholder={form.expectedBodyIsRegex ? '"status":\\s*"(ok|healthy)"' : '"status":"ok"'}
            className="font-mono"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={!!errors.expectedBody}
            aria-describedby={describedBy('expectedBody', true)}
          />,
          <>
            Optional: text the first 64 KiB of the body must contain.
            <label className="mt-2 flex items-center gap-2 text-foreground">
              <input
                type="checkbox"
                checked={form.expectedBodyIsRegex}
                onChange={(e) => set('expectedBodyIsRegex', e.target.checked)}
                className="size-4"
              />
              Regular expression
            </label>
          </>,
        )}

      {pairs('properties', 'Properties', <>Added to every event of this check.</>, false)}

      <label className="flex items-center gap-2 text-sm">
        <input
          type="checkbox"
          checked={form.followRedirects}
          onChange={(e) => set('followRedirects', e.target.checked)}
          className="size-4"
        />
        Follow redirects (up to 5)
      </label>

      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={form.enabled} onChange={(e) => set('enabled', e.target.checked)} className="size-4" />
        Enabled
      </label>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : check ? 'Save check' : 'Create check'}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
