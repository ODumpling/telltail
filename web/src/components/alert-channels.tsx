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
  channelKindLabel as kindLabel,
  channelKinds,
  channelsQuery,
  createChannel,
  deleteChannel,
  errorsFrom,
  isApiChannelKind,
  pluginNotifiersQuery,
  templatePlaceholders,
  testChannel,
  updateChannel,
  type ApiChannelKind,
  type Channel,
  type ChannelInput,
  type ChannelKind,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

export const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

type Notifier = Awaited<ReturnType<NonNullable<typeof pluginNotifiersQuery.queryFn>>>[number]

type UrlKind = 'webhook' | 'slack' | 'teams'

const usesUrl = (kind: ChannelKind): kind is UrlKind => kind === 'webhook' || kind === 'slack' || kind === 'teams'

/** The services' own addresses, used when a channel leaves its URL empty. */
const defaultApiUrls: Record<Exclude<ApiChannelKind, 'jira'>, string> = {
  pagerduty: 'https://events.pagerduty.com/v2/enqueue',
  opsgenie: 'https://api.opsgenie.com',
  github: 'https://api.github.com',
}

const opsgenieEuUrl = 'https://api.eu.opsgenie.com'

/** PagerDuty severities and Opsgenie priorities; the first is the default. */
const severities: Record<'pagerduty' | 'opsgenie', { value: string; label: string }[]> = {
  pagerduty: [
    { value: 'error', label: 'Error' },
    { value: 'critical', label: 'Critical' },
    { value: 'warning', label: 'Warning' },
    { value: 'info', label: 'Info' },
  ],
  opsgenie: [
    { value: 'P3', label: 'P3 (moderate)' },
    { value: 'P1', label: 'P1 (critical)' },
    { value: 'P2', label: 'P2 (high)' },
    { value: 'P4', label: 'P4 (low)' },
    { value: 'P5', label: 'P5 (informational)' },
  ],
}

const defaultTitles: Record<ApiChannelKind, string> = {
  pagerduty: '{{summary}}',
  opsgenie: '{{summary}}',
  github: '[{{status}}] {{title}}',
  jira: '[{{status}}] {{title}}',
}

const defaultBody = [
  '{{status}}: {{title}}',
  'Value: {{value}}',
  'Condition: {{condition}}',
  'Group: {{group.name}}',
  'Firing since: {{firingSince}}',
  'Signals: {{signals}}',
  'Query: {{rule.query}}',
  'Events: {{link}}',
].join('\n')

function host(url: string | null | undefined): string | null {
  if (!url) return null
  try {
    return new URL(url).host
  } catch {
    return null
  }
}

/** Where it delivers, for Editors: the URL's host (the rest is often a token), the repository or project, or the recipients. */
function destination(channel: Channel, notifiers: Notifier[] | undefined): string {
  if (channel.kind === 'email') return channel.recipients ?? '—'
  if (channel.kind === 'plugin') return notifiers?.find((n) => n.id === channel.pluginInstanceId)?.name ?? '—'
  if (channel.kind === 'github') return channel.project ?? '—'
  if (channel.kind === 'jira') return [host(channel.url), channel.project].filter(Boolean).join(' · ') || '—'
  if (channel.kind === 'pagerduty' || channel.kind === 'opsgenie') return host(channel.url ?? defaultApiUrls[channel.kind]) ?? '—'
  return host(channel.url) ?? '—'
}

/** Shared notification channels: listed for everyone, managed by Editors. */
export function ChannelsSection({ canEdit }: { canEdit: boolean }) {
  const { data, isPending, isError } = useQuery(channelsQuery)
  const [editing, setEditing] = useState<Channel | 'new' | null>(null)
  // Plugin channels show their instance's name, and the form lists the instances (Editors only).
  const usesPlugins = editing !== null || (data?.some((c) => c.kind === 'plugin') ?? false)
  const notifiers = useQuery({ ...pluginNotifiersQuery, enabled: canEdit && usesPlugins }).data

  return (
    <section aria-labelledby="channels-heading" className="flex flex-col gap-3">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="channels-heading" className="text-base font-semibold tracking-tight">
            Channels
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Where notifications go. Set a channel up once, then choose it in any rule.
          </p>
        </div>
        {canEdit && editing === null && (
          <Button size="sm" variant="outline" onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New channel
          </Button>
        )}
      </div>

      {editing !== null && (
        <ChannelForm
          key={editing === 'new' ? 'new' : editing.id}
          channel={editing === 'new' ? null : editing}
          notifiers={notifiers}
          onDone={() => setEditing(null)}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading channels…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load channels.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No channels yet.
          {canEdit ? ' Add email, Slack, Microsoft Teams, a webhook, PagerDuty, Opsgenie, GitHub or Jira issues, or a plugin.' : ''}
        </p>
      ) : (
        <Table aria-label="Channels">
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Kind</TableHead>
              {canEdit && <TableHead>Destination</TableHead>}
              <TableHead>Used by</TableHead>
              {canEdit && (
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((channel) => (
              <ChannelRow
                key={channel.id}
                channel={channel}
                notifiers={notifiers}
                canEdit={canEdit}
                onEdit={() => setEditing(channel)}
              />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

function ChannelRow({
  channel,
  notifiers,
  canEdit,
  onEdit,
}: {
  channel: Channel
  notifiers: Notifier[] | undefined
  canEdit: boolean
  onEdit: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const remove = useMutation({
    mutationFn: () => deleteChannel(channel.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onError: (e) => mounted() && setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: channelsQuery.queryKey }),
  })
  const test = useMutation({
    mutationFn: () => testChannel(channel.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onSuccess: (result) =>
      mounted() &&
      setMessage(result.delivered ? { text: 'Test notification sent.', error: false } : { text: `Test failed: ${result.error}`, error: true }),
    onError: () => mounted() && setMessage({ text: 'Couldn’t send a test. Try again.', error: true }),
  })
  const busy = remove.isPending || test.isPending
  const used = channel.ruleIds.length

  return (
    <TableRow>
      <TableCell className="font-medium">
        {channel.name}
        {channel.needsSecret && (
          <Badge variant="destructive" className="ml-2" title="Imported from a template, which never holds secrets: edit the channel to enter it. It doesn’t deliver until then.">
            Needs {channel.needsSecret === 'url' ? 'URL' : 'token'}
          </Badge>
        )}
      </TableCell>
      <TableCell>{kindLabel(channel.kind)}</TableCell>
      {canEdit && <TableCell className="max-w-xs truncate text-muted-foreground">{destination(channel, notifiers)}</TableCell>}
      <TableCell className="text-muted-foreground">{used === 0 ? 'No rules' : used === 1 ? '1 rule' : `${used} rules`}</TableCell>
      {canEdit && (
        <TableCell className="text-right">
          <div className="flex justify-end gap-2">
            <Button variant="outline" size="xs" disabled={busy} aria-label={`Edit ${channel.name}`} onClick={onEdit}>
              Edit
            </Button>
            <Button variant="outline" size="xs" disabled={busy} aria-label={`Send test to ${channel.name}`} onClick={() => test.mutate()}>
              {test.isPending ? 'Sending…' : 'Test'}
            </Button>
            <Button
              variant="outline"
              size="xs"
              disabled={busy}
              aria-label={`Delete ${channel.name}`}
              onClick={() => {
                if (window.confirm(`Delete the channel “${channel.name}”?`)) remove.mutate()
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
      )}
    </TableRow>
  )
}

type FormState = {
  name: string
  kind: ChannelKind
  url: string
  secret: string
  recipients: string
  /** The plugin instance's id; '' for none. */
  pluginInstanceId: string
  /** Paging and issue kinds: a new token; '' keeps the saved one (same kind). */
  token: string
  /** PagerDuty severity or Opsgenie priority; '' for the default. */
  severity: string
  project: string
  issueType: string
  labels: string
  username: string
  titleTemplate: string
  bodyTemplate: string
  /** Opsgenie: which API the URL is. */
  region: 'us' | 'eu' | 'other'
}

const regionOf = (url: string | null | undefined): FormState['region'] =>
  !url || url === defaultApiUrls.opsgenie ? 'us' : url === opsgenieEuUrl ? 'eu' : 'other'

/** The URL a paging or issue channel is saved with: null for the service's default. */
function apiUrl(form: FormState): string | null {
  if (form.kind === 'opsgenie') return form.region === 'eu' ? opsgenieEuUrl : form.region === 'other' ? form.url.trim() || null : null
  return form.url.trim() || null
}

/** Where a paging or issue channel sends its token: its URL (without a trailing slash), or the service's own. */
const tokenAddress = (kind: ApiChannelKind, url: string | null | undefined) =>
  (url || (kind === 'jira' ? '' : defaultApiUrls[kind])).replace(/\/+$/, '')

const tokenLabels: Record<ApiChannelKind, string> = {
  pagerduty: 'Routing key',
  opsgenie: 'API key',
  github: 'Token',
  jira: 'API token',
}

const tokenErrors: Record<ApiChannelKind, string> = {
  pagerduty: 'Enter the routing key.',
  opsgenie: 'Enter the API key.',
  github: 'Enter a token.',
  jira: 'Enter an API token or a personal access token.',
}

const tokenMovedError = 'Enter the token again: it is sent to the new address.'

const tokenHints: Record<ApiChannelKind, ReactNode> = {
  pagerduty: 'The integration key of an Events API v2 integration on the service.',
  opsgenie: 'The key of an API integration (it needs create and update access).',
  github: 'A fine-grained token with Issues: read and write on the repository (or a classic token with repo scope).',
  jira: 'With an email: an Atlassian API token (Jira Cloud). Without: a personal access token (Jira Data Center).',
}

const urlHints: Record<UrlKind, ReactNode> = {
  slack: 'The incoming webhook URL from your Slack app (https://hooks.slack.com/services/…).',
  teams: 'The incoming webhook or workflow webhook URL from the Teams channel.',
  webhook: 'Receives a JSON POST when a rule fires and resolves.',
}

/** 32 random bytes, hex: a webhook signing secret. */
function generateSecret(): string {
  const bytes = crypto.getRandomValues(new Uint8Array(32))
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('')
}

const httpUrl = /^https?:\/\/\S+$/i

/**
 * `tokenSaved`: the channel as saved has a token of this kind for this address, which an empty token field keeps;
 * `moved`: it has one of this kind, but the URL or region changed, so the token must be entered again.
 */
function validate(form: FormState, tokenSaved: boolean, moved = false): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.name.trim()) errors.name = 'Enter a name.'
  if (usesUrl(form.kind) && !httpUrl.test(form.url.trim())) errors.url = 'Enter an http:// or https:// URL.'
  if (form.kind === 'email' && !form.recipients.trim()) errors.recipients = 'Enter at least one email address.'
  if (form.kind === 'plugin' && !form.pluginInstanceId) errors.pluginInstanceId = 'Choose a plugin instance.'
  if (isApiChannelKind(form.kind)) {
    const url = apiUrl(form)
    if (form.kind === 'jira' && !url) errors.url = 'Enter your Jira site’s address.'
    else if (form.kind === 'opsgenie' && form.region === 'other' && !url) errors.url = 'Enter the API’s address.'
    else if (url && !httpUrl.test(url)) errors.url = 'Enter an http:// or https:// URL.'
    if (!form.token.trim() && !tokenSaved) errors.token = moved ? tokenMovedError : tokenErrors[form.kind]
    if (form.kind === 'github' && !/^[^/\s]+\/[^/\s]+$/.test(form.project.trim())) errors.project = 'Enter the repository as owner/name.'
    if (form.kind === 'jira' && !form.project.trim()) errors.project = 'Enter the project key.'
  }
  return errors
}

function templateHint(): ReactNode {
  return (
    <>
      Optional. Placeholders:{' '}
      {templatePlaceholders.map((p, i) => (
        <span key={p}>
          {i > 0 && ', '}
          <code className="font-mono">{`{{${p}}}`}</code>
        </span>
      ))}
      . A line whose placeholders are all empty is left out.
    </>
  )
}

function ChannelForm({
  channel,
  notifiers,
  onDone,
}: {
  channel: Channel | null
  notifiers: Notifier[] | undefined
  onDone: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: channel?.name ?? '',
    kind: channel?.kind ?? 'email',
    url: channel?.url ?? '',
    secret: channel?.secret ?? '',
    recipients: channel?.recipients ?? '',
    pluginInstanceId: channel?.pluginInstanceId?.toString() ?? '',
    token: '',
    severity: channel?.severity ?? '',
    project: channel?.project ?? '',
    issueType: channel?.issueType ?? '',
    labels: channel?.labels ?? '',
    username: channel?.username ?? '',
    titleTemplate: channel?.titleTemplate ?? '',
    bodyTemplate: channel?.bodyTemplate ?? '',
    region: channel?.kind === 'opsgenie' ? regionOf(channel.url) : 'us',
  }))
  // The saved token is kept only while it goes to the same address: a new URL or region takes it again.
  const sameKind = !!channel?.hasToken && channel.kind === form.kind && isApiChannelKind(form.kind)
  const moved = sameKind && isApiChannelKind(form.kind) && tokenAddress(form.kind, channel.url) !== tokenAddress(form.kind, apiUrl(form))
  const tokenSaved = sameKind && !moved
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))
  /** Another kind; a URL for a webhook, Slack or Teams isn't one for a paging or issue service, or the other way round. */
  const setKind = (kind: ChannelKind) =>
    setForm((f) => ({ ...f, kind, url: f.kind !== kind && (isApiChannelKind(f.kind) || isApiChannelKind(kind)) ? '' : f.url }))

  const save = useMutation({
    mutationFn: (input: ChannelInput) => (channel ? updateChannel(channel.id, input) : createChannel(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: channelsQuery.queryKey })
      if (mounted()) onDone()
    },
    onError: (error) => mounted() && setErrors(errorsFrom(error, 'Couldn’t save the channel. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form, tokenSaved, moved)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    const kind = form.kind
    const text = (value: string) => value.trim() || null
    save.mutate({
      name: form.name.trim(),
      kind,
      url: usesUrl(kind) ? form.url.trim() : isApiChannelKind(kind) ? apiUrl(form) : null,
      secret: kind === 'webhook' && form.secret ? form.secret : null,
      recipients: kind === 'email' ? form.recipients.trim() : null,
      ...(kind === 'plugin' ? { pluginInstanceId: Number(form.pluginInstanceId) } : {}),
      ...(isApiChannelKind(kind)
        ? {
            // Left out (null), the saved token is kept.
            token: text(form.token),
            severity:
              kind === 'pagerduty' || kind === 'opsgenie'
                ? (severities[kind].find((s) => s.value === form.severity)?.value ?? null)
                : null,
            project: kind === 'github' || kind === 'jira' ? text(form.project) : null,
            issueType: kind === 'jira' ? text(form.issueType) : null,
            labels: kind === 'github' || kind === 'jira' ? text(form.labels) : null,
            username: kind === 'jira' ? text(form.username) : null,
            titleTemplate: text(form.titleTemplate),
            bodyTemplate: text(form.bodyTemplate),
          }
        : {}),
    })
  }

  const errorId = (field: string) => `${id}-${field}-error`
  const describedBy = (field: string, hint = false) =>
    [hint ? `${id}-${field}-hint` : null, errors[field] ? errorId(field) : null].filter(Boolean).join(' ') || undefined
  const field = (name: keyof FormState, label: string, control: ReactNode, hint?: ReactNode) => (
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

  type TextField = 'url' | 'token' | 'project' | 'issueType' | 'labels' | 'username' | 'titleTemplate'
  const text = (name: TextField, props: { placeholder?: string; type?: string; mono?: boolean; hint?: boolean } = {}) => (
    <Input
      id={`${id}-${name}`}
      type={props.type ?? 'text'}
      value={form[name]}
      onChange={(e) => set(name, e.target.value)}
      placeholder={props.placeholder}
      className={props.mono ? 'font-mono' : undefined}
      autoComplete={props.type === 'password' ? 'new-password' : 'off'}
      spellCheck={false}
      aria-invalid={!!errors[name]}
      aria-describedby={describedBy(name, props.hint)}
    />
  )

  /** The settings of the paging and issue kinds. */
  function apiFields(kind: ApiChannelKind) {
    const issues = kind === 'github' || kind === 'jira'
    return (
      <>
        {kind === 'jira' &&
          field('url', 'Site URL', text('url', { type: 'url', placeholder: 'https://example.atlassian.net' }))}
        {kind === 'github' && field('project', 'Repository', text('project', { placeholder: 'owner/repo' }))}
        {kind === 'jira' &&
          field('project', 'Project key', text('project', { placeholder: 'OPS' }))}
        {kind === 'jira' &&
          field('issueType', 'Issue type', text('issueType', { placeholder: 'Task', hint: true }), 'Leave empty for Task.')}
        {kind === 'jira' &&
          field(
            'username',
            'Email',
            text('username', { type: 'email', placeholder: 'alerts@example.com', hint: true }),
            'The account’s email, to sign in with an API token. Leave empty to use a personal access token instead.',
          )}
        {field(
          'token',
          tokenLabels[kind],
          text('token', {
            type: 'password',
            mono: true,
            hint: true,
            placeholder: tokenSaved ? 'Saved; leave empty to keep it' : moved ? 'Re-enter the token' : undefined,
          }),
          <>
            {moved && 'The address changed: re-enter the token, which is sent to it. '}
            {tokenHints[kind]} Write-only: it is never shown again once saved.
          </>,
        )}
        {kind === 'opsgenie' &&
          field(
            'region',
            'Region',
            <select
              id={`${id}-region`}
              value={form.region}
              onChange={(e) => set('region', e.target.value as FormState['region'])}
              className={`${selectClass} w-72`}
            >
              <option value="us">US (api.opsgenie.com)</option>
              <option value="eu">EU (api.eu.opsgenie.com)</option>
              <option value="other">Other address…</option>
            </select>,
          )}
        {(kind === 'pagerduty' || kind === 'opsgenie') &&
          field(
            'severity',
            kind === 'pagerduty' ? 'Severity' : 'Priority',
            <select
              id={`${id}-severity`}
              value={severities[kind].some((s) => s.value === form.severity) ? form.severity : severities[kind][0].value}
              onChange={(e) => set('severity', e.target.value)}
              className={`${selectClass} w-56`}
              aria-invalid={!!errors.severity}
              aria-describedby={describedBy('severity')}
            >
              {severities[kind].map((s) => (
                <option key={s.value} value={s.value}>
                  {s.label}
                </option>
              ))}
            </select>,
          )}
        {issues &&
          field(
            'labels',
            'Labels',
            text('labels', { placeholder: 'alert, telltail', hint: true }),
            'Optional, comma-separated. Issues open once per firing: reminders and resolves aren’t sent.',
          )}
        {(kind === 'pagerduty' || kind === 'github' || (kind === 'opsgenie' && form.region === 'other')) &&
          field(
            'url',
            kind === 'github' ? 'API URL' : kind === 'pagerduty' ? 'Events API URL' : 'API URL',
            text('url', { type: 'url', placeholder: defaultApiUrls[kind], hint: true }),
            kind === 'github'
              ? 'Optional. Leave empty for github.com; for GitHub Enterprise Server use https://HOST/api/v3.'
              : kind === 'pagerduty'
                ? 'Optional: another region’s endpoint or a compatible receiver.'
                : 'The Opsgenie API’s base address.',
          )}
        {field(
          'titleTemplate',
          'Title template',
          text('titleTemplate', { placeholder: defaultTitles[kind], mono: true, hint: true }),
          templateHint(),
        )}
        {field(
          'bodyTemplate',
          'Body template',
          <Textarea
            id={`${id}-bodyTemplate`}
            value={form.bodyTemplate}
            onChange={(e) => set('bodyTemplate', e.target.value)}
            placeholder={defaultBody}
            spellCheck={false}
            className="min-h-40 font-mono"
            aria-invalid={!!errors.bodyTemplate}
            aria-describedby={describedBy('bodyTemplate', true)}
          />,
          'Optional. Leave empty for the default shown.',
        )}
      </>
    )
  }

  return (
    <form
      aria-label={channel ? `Edit ${channel.name}` : 'New channel'}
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
          placeholder="Ops on-call"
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
          onChange={(e) => setKind(e.target.value as ChannelKind)}
          className={`${selectClass} w-56`}
          aria-invalid={!!errors.kind}
          aria-describedby={describedBy('kind')}
        >
          {channelKinds.map((k) => (
            <option key={k.kind} value={k.kind}>
              {k.label}
            </option>
          ))}
        </select>,
      )}

      {form.kind === 'email'
        ? field(
            'recipients',
            'Recipients',
            <Textarea
              id={`${id}-recipients`}
              value={form.recipients}
              onChange={(e) => set('recipients', e.target.value)}
              placeholder="ops@example.com, oncall@example.com"
              spellCheck={false}
              className="min-h-10"
              aria-invalid={!!errors.recipients}
              aria-describedby={describedBy('recipients', true)}
            />,
            'Separate addresses with commas or new lines. Mail goes through the server’s SMTP settings.',
          )
        : form.kind === 'plugin'
          ? field(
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
                {(notifiers ?? []).map((n) => (
                  <option key={n.id} value={n.id}>
                    {n.name}
                    {n.pluginName ? ` (${n.pluginName})` : ''}
                    {n.enabled ? '' : ' (disabled)'}
                  </option>
                ))}
              </select>,
              'An instance of a plugin that delivers notifications; it gets the webhook’s JSON body. Admins set instances up under Settings › Plugins.',
            )
          : usesUrl(form.kind) &&
            field(
              'url',
              'Webhook URL',
              <Input
                id={`${id}-url`}
                type="url"
                value={form.url}
                onChange={(e) => set('url', e.target.value)}
                autoComplete="off"
                spellCheck={false}
                aria-invalid={!!errors.url}
                aria-describedby={describedBy('url', true)}
              />,
              urlHints[form.kind],
            )}

      {isApiChannelKind(form.kind) && apiFields(form.kind)}

      {form.kind === 'webhook' &&
        field(
          'secret',
          'Signing secret',
          <div className="flex gap-2">
            <Input
              id={`${id}-secret`}
              value={form.secret}
              onChange={(e) => set('secret', e.target.value)}
              className="font-mono"
              autoComplete="off"
              spellCheck={false}
              aria-invalid={!!errors.secret}
              aria-describedby={describedBy('secret', true)}
            />
            <Button type="button" variant="outline" onClick={() => set('secret', generateSecret())}>
              Generate
            </Button>
          </div>,
          <>
            Optional. Deliveries then carry <code className="font-mono">X-TellTail-Signature: sha256=…</code>, an HMAC
            of the <code className="font-mono">X-TellTail-Timestamp</code> header, a dot and the body.
          </>,
        )}

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : channel ? 'Save channel' : 'Create channel'}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
