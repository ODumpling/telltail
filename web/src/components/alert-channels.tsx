import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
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
  pluginNotifiersQuery,
  testChannel,
  updateChannel,
  type Channel,
  type ChannelInput,
  type ChannelKind,
} from '@/lib/api'

export const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

type Notifier = Awaited<ReturnType<NonNullable<typeof pluginNotifiersQuery.queryFn>>>[number]

type UrlKind = Exclude<ChannelKind, 'email' | 'plugin'>

const usesUrl = (kind: ChannelKind): kind is UrlKind => kind !== 'email' && kind !== 'plugin'

/** Where it delivers, for Editors: the URL's host (the rest is often a token) or the recipients. */
function destination(channel: Channel, notifiers: Notifier[] | undefined): string {
  if (channel.kind === 'email') return channel.recipients ?? '—'
  if (channel.kind === 'plugin') return notifiers?.find((n) => n.id === channel.pluginInstanceId)?.name ?? '—'
  if (!channel.url) return '—'
  try {
    return new URL(channel.url).host
  } catch {
    return '—'
  }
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
          No channels yet.{canEdit ? ' Add email, Slack, Microsoft Teams, a webhook or a plugin.' : ''}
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
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const remove = useMutation({
    mutationFn: () => deleteChannel(channel.id),
    onMutate: () => setMessage(null),
    onError: (e) => setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: channelsQuery.queryKey }),
  })
  const test = useMutation({
    mutationFn: () => testChannel(channel.id),
    onMutate: () => setMessage(null),
    onSuccess: (result) =>
      setMessage(result.delivered ? { text: 'Test notification sent.', error: false } : { text: `Test failed: ${result.error}`, error: true }),
    onError: () => setMessage({ text: 'Couldn’t send a test. Try again.', error: true }),
  })
  const busy = remove.isPending || test.isPending
  const used = channel.ruleIds.length

  return (
    <TableRow>
      <TableCell className="font-medium">{channel.name}</TableCell>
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

function validate(form: FormState): Record<string, string> {
  const errors: Record<string, string> = {}
  if (!form.name.trim()) errors.name = 'Enter a name.'
  if (usesUrl(form.kind) && !/^https?:\/\/\S+$/i.test(form.url.trim())) errors.url = 'Enter an http:// or https:// URL.'
  if (form.kind === 'email' && !form.recipients.trim()) errors.recipients = 'Enter at least one email address.'
  if (form.kind === 'plugin' && !form.pluginInstanceId) errors.pluginInstanceId = 'Choose a plugin instance.'
  return errors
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
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: channel?.name ?? '',
    kind: channel?.kind ?? 'email',
    url: channel?.url ?? '',
    secret: channel?.secret ?? '',
    recipients: channel?.recipients ?? '',
    pluginInstanceId: channel?.pluginInstanceId?.toString() ?? '',
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const save = useMutation({
    mutationFn: (input: ChannelInput) => (channel ? updateChannel(channel.id, input) : createChannel(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: channelsQuery.queryKey })
      onDone()
    },
    onError: (error) => setErrors(errorsFrom(error, 'Couldn’t save the channel. Try again.')),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = validate(form)
    setErrors(next)
    if (Object.keys(next).length > 0) return
    save.mutate({
      name: form.name.trim(),
      kind: form.kind,
      url: usesUrl(form.kind) ? form.url.trim() : null,
      secret: form.kind === 'webhook' && form.secret ? form.secret : null,
      recipients: form.kind === 'email' ? form.recipients.trim() : null,
      ...(form.kind === 'plugin' ? { pluginInstanceId: Number(form.pluginInstanceId) } : {}),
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
          onChange={(e) => set('kind', e.target.value as ChannelKind)}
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
          : field(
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
