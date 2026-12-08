import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { QueryEditor } from '@/components/query-editor'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  createForwardingOutput,
  deleteForwardingOutput,
  errorsFrom,
  forwardingKinds,
  forwardingQuery,
  pluginInstancesQuery,
  testForwardingOutput,
  updateForwardingOutput,
  type ForwardingKind,
  type ForwardingOutput,
  type ForwardingOutputInput,
  type ForwardingStatus,
  type PluginInstance,
} from '@/lib/api'
import { formatBytes, formatCount, formatDateTime, formatDuration } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** The server's limit (`ForwardingEndpoints.MaxOutputs`). */
const maxOutputs = 20

const kindLabel = (kind: ForwardingKind) => forwardingKinds.find((k) => k.kind === kind)?.label ?? kind

/** Where it sends: host and path (the query string can hold a token). */
function destination(url: string): string {
  try {
    const parsed = new URL(url)
    return `${parsed.host}${parsed.pathname}`
  } catch {
    return url
  }
}

/** Settings › Forwarding (Admins): servers that get a copy of the events stored here. */
export function ForwardingPage() {
  const { data, isPending, isError } = useQuery(forwardingQuery)
  const [editing, setEditing] = useState<ForwardingOutput | 'new' | null>(null)
  const atLimit = (data?.outputs.length ?? 0) >= maxOutputs
  // Plugin outputs show their instance's name; the form lists the instances.
  const usesPlugins = editing !== null || (data?.outputs.some((o) => o.kind === 'plugin') ?? false)
  const instances = useQuery({ ...pluginInstancesQuery, enabled: usesPlugins, refetchInterval: false }).data?.instances

  return (
    <section aria-labelledby="forwarding-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="forwarding-heading" className="text-lg font-semibold tracking-tight">
            Forwarding
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Send a copy of the events stored here to other servers, as CLEF or OTLP (or to a plugin): a disaster-recovery copy, a central
            server or an archive. Events are forwarded as stored (after ingest filters and redaction) through a queue on
            disk that retries until the server accepts them. Spans are not forwarded.
          </p>
        </div>
        {editing === null && data && (
          <Button size="sm" variant="outline" disabled={atLimit} onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New output
          </Button>
        )}
      </div>

      {data && !data.enabled && (
        <p role="status" className="max-w-prose rounded-md border p-3 text-sm text-muted-foreground">
          Forwarding is off on this server node (<code className="font-mono">Forwarding:Enabled=false</code>): outputs
          are kept, but this node forwards nothing.
        </p>
      )}

      {editing !== null && (
        <OutputForm
          key={editing === 'new' ? 'new' : editing.id}
          output={editing === 'new' ? null : editing}
          instances={instances}
          onDone={() => setEditing(null)}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading outputs…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load forwarding outputs. Check that the server is running, then reload.
        </p>
      ) : data.outputs.length === 0 ? (
        <p className="text-sm text-muted-foreground">No outputs: events stay on this server.</p>
      ) : (
        <>
          <Table aria-label="Outputs">
            <TableHeader>
              <TableRow>
                <TableHead>Name</TableHead>
                <TableHead>Kind</TableHead>
                <TableHead>Destination</TableHead>
                <TableHead>Queue</TableHead>
                <TableHead>Delivery</TableHead>
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {data.outputs.map((output) => (
                <OutputRow
                  key={output.id}
                  output={output}
                  instance={instances?.find((i) => i.id === output.pluginInstanceId)}
                  onEdit={() => setEditing(output)}
                  editing={editing !== null}
                />
              ))}
            </TableBody>
          </Table>
          <p className="text-sm text-muted-foreground">
            Queue and delivery are this server node’s; in scaled mode each node forwards the events it ingested.
          </p>
        </>
      )}
    </section>
  )
}

/** Queue size and the age of the oldest queued event. */
function queueText(status: ForwardingStatus | null): string {
  if (!status) return '—'
  if (status.queueEvents === 0) return 'Empty'
  const events = `${formatCount(status.queueEvents)} ${status.queueEvents === 1 ? 'event' : 'events'} (${formatBytes(status.queueBytes)})`
  return status.lagSeconds === null ? events : `${events}, oldest ${formatDuration(status.lagSeconds)}`
}

function Delivery({ output }: { output: ForwardingOutput }) {
  const status = output.status
  if (!status) return <span className="text-muted-foreground">—</span>
  if (status.filterInvalid) {
    return <span className="text-destructive">Filter isn’t valid: nothing is forwarded until it is fixed.</span>
  }
  const failing =
    status.lastError !== null &&
    status.lastErrorAt !== null &&
    (status.lastSuccessAt === null || new Date(status.lastErrorAt) > new Date(status.lastSuccessAt))
  return (
    <div className="flex flex-col gap-0.5">
      {failing ? (
        <span className="text-destructive">Failing: {status.lastError}</span>
      ) : status.lastSuccessAt ? (
        <span>Delivered {formatDateTime(status.lastSuccessAt)}</span>
      ) : (
        <span className="text-muted-foreground">Nothing sent yet</span>
      )}
      {status.dropped > 0 && (
        <span className="text-xs text-muted-foreground">{formatCount(status.dropped)} dropped since the node started</span>
      )}
    </div>
  )
}

function OutputRow({
  output,
  instance,
  onEdit,
  editing,
}: {
  output: ForwardingOutput
  instance: PluginInstance | undefined
  onEdit: () => void
  editing: boolean
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const remove = useMutation({
    mutationFn: () => deleteForwardingOutput(output.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onError: (e) => mounted() && setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: forwardingQuery.queryKey }),
  })
  const test = useMutation({
    mutationFn: () => testForwardingOutput(output.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onSuccess: (result) =>
      mounted() &&
      setMessage(result.delivered ? { text: 'Test event sent.', error: false } : { text: `Test failed: ${result.error}`, error: true }),
    onError: () => mounted() && setMessage({ text: 'Couldn’t send a test. Try again.', error: true }),
  })
  const busy = remove.isPending || test.isPending

  return (
    <TableRow>
      <TableCell className="font-medium">
        <div className="flex items-center gap-2">
          {output.name}
          {!output.enabled && <Badge variant="outline">Disabled</Badge>}
        </div>
      </TableCell>
      <TableCell>{kindLabel(output.kind)}</TableCell>
      <TableCell className="max-w-xs truncate text-muted-foreground">
        {output.kind === 'plugin' ? (instance?.name ?? `Plugin instance ${output.pluginInstanceId ?? '—'}`) : destination(output.url)}
        {output.filter && <span className="block truncate font-mono text-xs">{output.filter}</span>}
      </TableCell>
      <TableCell className="text-muted-foreground">{queueText(output.status)}</TableCell>
      <TableCell className="max-w-xs text-sm">
        <Delivery output={output} />
      </TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="xs" disabled={busy || editing} aria-label={`Edit ${output.name}`} onClick={onEdit}>
            Edit
          </Button>
          <Button variant="outline" size="xs" disabled={busy} aria-label={`Send test to ${output.name}`} onClick={() => test.mutate()}>
            {test.isPending ? 'Sending…' : 'Test'}
          </Button>
          <Button
            variant="outline"
            size="xs"
            disabled={busy}
            aria-label={`Delete ${output.name}`}
            onClick={() => {
              if (window.confirm(`Delete the output “${output.name}”? Events still queued for it are discarded.`)) remove.mutate()
            }}
          >
            Delete
          </Button>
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

type FormState = {
  name: string
  kind: ForwardingKind
  url: string
  apiKey: string
  removeApiKey: boolean
  apiKeyHeader: string
  filter: string
  /** The plugin instance's id; '' for none. */
  pluginInstanceId: string
  enabled: boolean
}

const urlHints: Record<Exclude<ForwardingKind, 'plugin'>, ReactNode> = {
  clef: (
    <>
      Newline-delimited CLEF is POSTed here. Without a path, <code className="font-mono">/ingest/clef</code> is added (another
      TellTail server’s CLEF ingest).
    </>
  ),
  otlp: (
    <>
      OTLP/HTTP logs (protobuf) are POSTed here. Without a path, <code className="font-mono">/v1/logs</code> is added.
    </>
  ),
}

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.name.trim()) errors.name = 'Enter a name.'
  if (form.kind === 'plugin') {
    if (!form.pluginInstanceId) errors.pluginInstanceId = 'Choose a plugin instance.'
  } else if (!/^https?:\/\/\S+$/i.test(form.url.trim())) errors.url = 'Enter an http:// or https:// URL.'
  return errors
}

function OutputForm({
  output,
  instances,
  onDone,
}: {
  output: ForwardingOutput | null
  instances: PluginInstance[] | undefined
  onDone: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: output?.name ?? '',
    kind: output?.kind ?? 'clef',
    url: output?.url ?? '',
    apiKey: '',
    removeApiKey: false,
    apiKeyHeader: output?.apiKeyHeader ?? '',
    filter: output?.filter ?? '',
    pluginInstanceId: output?.pluginInstanceId?.toString() ?? '',
    enabled: output?.enabled ?? true,
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: ForwardingOutputInput) => (output ? updateForwardingOutput(output.id, input) : createForwardingOutput(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: forwardingQuery.queryKey })
      if (mounted()) onDone()
    },
    onError: (error) => mounted() && setErrors(errorsFrom(error, 'Couldn’t save the output. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    const name = form.name.trim()
    const filter = form.filter.trim() || null
    save.mutate(
      form.kind === 'plugin'
        ? {
            name,
            kind: 'plugin',
            url: '',
            apiKey: null,
            apiKeyHeader: null,
            filter,
            pluginInstanceId: Number(form.pluginInstanceId),
            enabled: form.enabled,
          }
        : {
            name,
            kind: form.kind,
            url: form.url.trim(),
            // Empty keeps the saved key (null); removing sends ''.
            apiKey: form.removeApiKey ? '' : form.apiKey.trim() || null,
            apiKeyHeader: form.apiKeyHeader.trim() || null,
            filter,
            enabled: form.enabled,
          },
    )
  }

  const errorId = (field: string) => `${id}-${field}-error`
  const describedBy = (field: string, hint = false) =>
    [hint ? `${id}-${field}-hint` : null, errors[field] ? errorId(field) : null].filter(Boolean).join(' ') || undefined
  const field = (name: string, label: string, control: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {control}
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
  const savedKey = output?.hasApiKey ?? false
  // Instances whose plugin can be an output (or isn't installed on this node: the server can't tell).
  const outputInstances = (instances ?? []).filter((i) => i.pluginName === null || i.capabilities.includes('output'))

  return (
    <form
      aria-label={output ? `Edit ${output.name}` : 'New output'}
      onSubmit={submit}
      noValidate
      className="flex max-w-2xl flex-col gap-4 rounded-md border p-4"
    >
      {field(
        'name',
        'Name',
        <Input
          id={`${id}-name`}
          value={form.name}
          onChange={(e) => set('name', e.target.value)}
          placeholder="Central server"
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name')}
        />,
      )}

      {field(
        'kind',
        'Kind',
        <select
          id={`${id}-kind`}
          value={form.kind}
          onChange={(e) => set('kind', e.target.value as ForwardingKind)}
          className={`${selectClass} w-56`}
          aria-invalid={!!errors.kind}
          aria-describedby={describedBy('kind')}
        >
          {forwardingKinds.map((k) => (
            <option key={k.kind} value={k.kind}>
              {k.label}
            </option>
          ))}
        </select>,
      )}

      {form.kind === 'plugin' &&
        field(
          'pluginInstanceId',
          'Plugin instance',
          <select
            id={`${id}-pluginInstanceId`}
            value={form.pluginInstanceId}
            onChange={(e) => set('pluginInstanceId', e.target.value)}
            className={`${selectClass} w-72`}
            aria-invalid={!!errors.pluginInstanceId}
            aria-describedby={describedBy('pluginInstanceId', true)}
          >
            <option value="">Choose…</option>
            {outputInstances.map((i) => (
              <option key={i.id} value={i.id}>
                {i.name}
                {i.pluginName ? ` (${i.pluginName})` : ''}
                {i.enabled ? '' : ' (disabled)'}
              </option>
            ))}
          </select>,
          <>
            Batches of CLEF events are sent to this instance of a plugin with the output capability. Admins set instances
            up under Settings › Plugins.
          </>,
        )}

      {form.kind !== 'plugin' && field(
        'url',
        'URL',
        <Input
          id={`${id}-url`}
          type="url"
          value={form.url}
          onChange={(e) => set('url', e.target.value)}
          placeholder={form.kind === 'otlp' ? 'https://collector.example.com:4318' : 'https://telltail.example.com'}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={!!errors.url}
          aria-describedby={describedBy('url', true)}
        />,
        urlHints[form.kind],
      )}

      {form.kind !== 'plugin' && field(
        'apiKey',
        'API key',
        <Input
          id={`${id}-apiKey`}
          type="password"
          value={form.apiKey}
          onChange={(e) => set('apiKey', e.target.value)}
          disabled={form.removeApiKey}
          placeholder={savedKey ? 'Saved: leave empty to keep it' : 'Optional'}
          className="font-mono"
          autoComplete="new-password"
          spellCheck={false}
          aria-invalid={!!errors.apiKey}
          aria-describedby={describedBy('apiKey', true)}
        />,
        <>
          Sent with every request. It can’t be shown again once saved.
          {savedKey && (
            <label className="mt-2 flex items-center gap-2 text-foreground">
              <input
                type="checkbox"
                checked={form.removeApiKey}
                onChange={(e) => set('removeApiKey', e.target.checked)}
                className="size-4"
              />
              Remove the saved key
            </label>
          )}
        </>,
      )}

      {form.kind !== 'plugin' && field(
        'apiKeyHeader',
        'API key header',
        <Input
          id={`${id}-apiKeyHeader`}
          value={form.apiKeyHeader}
          onChange={(e) => set('apiKeyHeader', e.target.value)}
          placeholder="Authorization"
          autoComplete="off"
          spellCheck={false}
          className="w-72"
          aria-invalid={!!errors.apiKeyHeader}
          aria-describedby={describedBy('apiKeyHeader', true)}
        />,
        <>
          Empty: <code className="font-mono">Authorization: Bearer &lt;key&gt;</code>, which TellTail ingest takes. Another header
          (such as <code className="font-mono">X-Api-Key</code>) gets the key as it is.
        </>,
      )}

      <div className="flex flex-col gap-2">
        <QueryEditor
          label="Filter"
          value={form.filter}
          onChange={(filter) => set('filter', filter)}
          onSubmit={() => undefined}
          error={null}
          invalid={errors.filter !== undefined}
          placeholder="@Level >= 'Warning'"
          describedBy={[`${id}-filter-hint`, errors.filter ? errorId('filter') : null].filter(Boolean).join(' ')}
        />
        <p id={`${id}-filter-hint`} className="text-sm text-muted-foreground">
          Optional: only events that match are forwarded, as a search on the Events page would find them. Empty forwards every
          event.
        </p>
        {errors.filter && (
          <p id={errorId('filter')} className="text-sm text-destructive">
            {errors.filter}
          </p>
        )}
      </div>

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
          {save.isPending ? 'Saving…' : output ? 'Save output' : 'Create output'}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
