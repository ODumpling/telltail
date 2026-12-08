import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  createPluginInstance,
  deletePluginInstance,
  errorsFrom,
  pluginInstancesQuery,
  pluginsQuery,
  restartPluginInstance,
  updatePluginInstance,
  type InstalledPlugin,
  type PluginInstance,
  type PluginInstanceInput,
  type PluginInstanceStatus,
  type PluginSetting,
  type PluginState,
} from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** The server's limit (`PluginEndpoints.MaxInstances`). */
const maxInstances = 50

const stateLabels: Record<PluginState, string> = {
  starting: 'Starting',
  running: 'Running',
  backoff: 'Restarting',
  failed: 'Failed',
  stopped: 'Stopped',
  standby: 'Standby',
  stopping: 'Stopping',
}

const capabilityLabels = { input: 'Input', output: 'Output', notifier: 'Notifier' } as const

/** Settings › Plugins (Admins): the plugins installed on the server and their instances. */
export function PluginsPage() {
  const installed = useQuery(pluginsQuery)
  const instances = useQuery(pluginInstancesQuery)
  const [editing, setEditing] = useState<PluginInstance | 'new' | null>(null)
  const plugins = installed.data?.plugins ?? []
  const atLimit = (instances.data?.instances.length ?? 0) >= maxInstances

  return (
    <section aria-labelledby="plugins-heading" className="flex flex-col gap-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="plugins-heading" className="text-lg font-semibold tracking-tight">
            Plugins
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Plugins add inputs, forwarding outputs and alert notifiers. Each instance runs as its own process with its own
            settings; use output instances in Forwarding and notifier instances in alert channels. Plugins run with the
            server’s access to this host: install only plugins you trust.
          </p>
        </div>
        {editing === null && instances.data && (
          <Button size="sm" variant="outline" disabled={atLimit || plugins.length === 0} onClick={() => setEditing('new')}>
            <Plus aria-hidden />
            New instance
          </Button>
        )}
      </div>

      {instances.data && !instances.data.enabled && (
        <p role="status" className="max-w-prose rounded-md border p-3 text-sm text-muted-foreground">
          Plugins are off on this server node (<code className="font-mono">Plugins:Enabled=false</code>): instances are kept,
          but this node runs none of them.
        </p>
      )}

      {editing !== null && (
        <InstanceForm
          key={editing === 'new' ? 'new' : editing.id}
          instance={editing === 'new' ? null : editing}
          plugins={plugins}
          onDone={() => setEditing(null)}
        />
      )}

      {instances.isPending ? (
        <p className="text-sm text-muted-foreground">Loading instances…</p>
      ) : instances.isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load plugin instances. Check that the server is running, then reload.
        </p>
      ) : instances.data.instances.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No instances. {plugins.length > 0 ? 'Add one to run a plugin.' : 'Install a plugin first (below).'}
        </p>
      ) : (
        <div className="flex flex-col gap-2">
          <Table aria-label="Instances">
            <TableHeader>
              <TableRow>
                <TableHead>Name</TableHead>
                <TableHead>Plugin</TableHead>
                <TableHead>Status</TableHead>
                <TableHead>Used by</TableHead>
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {instances.data.instances.map((instance) => (
                <InstanceRow
                  key={instance.id}
                  instance={instance}
                  editing={editing !== null}
                  onEdit={() => setEditing(instance)}
                />
              ))}
            </TableBody>
          </Table>
          <p className="text-sm text-muted-foreground">
            Status is this server node’s. In scaled mode inputs run on the leader only
            {instances.data.leader ? ' (this node)' : ''}; outputs and notifiers run on every node.
          </p>
        </div>
      )}

      <InstalledPlugins />
    </section>
  )
}

function Status({ status, enabled }: { status: PluginInstanceStatus | null; enabled: boolean }) {
  if (!status) return <span className="text-muted-foreground">{enabled ? 'Not run on this node' : 'Disabled'}</span>
  const failing = status.state === 'failed' || status.state === 'backoff'
  return (
    <div className="flex flex-col gap-0.5">
      <span className="flex items-center gap-2">
        <Badge variant={status.state === 'failed' ? 'destructive' : status.state === 'running' ? 'secondary' : 'outline'}>
          {stateLabels[status.state]}
        </Badge>
        {status.pluginVersion && <span className="text-xs text-muted-foreground">v{status.pluginVersion}</span>}
      </span>
      {status.state === 'standby' && <span className="text-xs text-muted-foreground">Its input runs on the leader node.</span>}
      {status.restarts > 0 && (
        <span className="text-xs text-muted-foreground">
          {status.restarts} {status.restarts === 1 ? 'restart' : 'restarts'}
        </span>
      )}
      {status.lastError && (
        <span className={`text-xs ${failing ? 'text-destructive' : 'text-muted-foreground'}`}>
          {failing ? '' : 'Last error: '}
          {status.lastError}
          {status.lastErrorAt && <> ({formatDateTime(status.lastErrorAt)})</>}
        </span>
      )}
    </div>
  )
}

function usedByText(instance: PluginInstance): string {
  const parts = [
    ...instance.usedBy.outputs.map((o) => `output ${o}`),
    ...instance.usedBy.channels.map((c) => `channel ${c}`),
  ]
  return parts.length === 0 ? '—' : parts.join(', ')
}

function InstanceRow({ instance, editing, onEdit }: { instance: PluginInstance; editing: boolean; onEdit: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const settled = () => queryClient.invalidateQueries({ queryKey: pluginInstancesQuery.queryKey })
  const remove = useMutation({
    mutationFn: () => deletePluginInstance(instance.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onError: (e) => mounted() && setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true }),
    onSettled: settled,
  })
  const restart = useMutation({
    mutationFn: () => restartPluginInstance(instance.id),
    onMutate: () => {
      if (mounted()) setMessage(null)
    },
    onSuccess: () => mounted() && setMessage({ text: 'Restarting on every node.', error: false }),
    onError: () => mounted() && setMessage({ text: 'Couldn’t restart. Try again.', error: true }),
    onSettled: settled,
  })
  const busy = remove.isPending || restart.isPending

  return (
    <TableRow>
      <TableCell className="font-medium">
        <div className="flex items-center gap-2">
          {instance.name}
          {!instance.enabled && <Badge variant="outline">Disabled</Badge>}
        </div>
      </TableCell>
      <TableCell>
        {instance.pluginName ? (
          <span>{instance.pluginName}</span>
        ) : (
          <span className="text-destructive">
            {instance.pluginId} <span className="text-xs">(not installed)</span>
          </span>
        )}
        {instance.capabilities.length > 0 && (
          <span className="block text-xs text-muted-foreground">
            {instance.capabilities.map((c) => capabilityLabels[c]).join(', ')}
          </span>
        )}
      </TableCell>
      <TableCell className="max-w-sm text-sm">
        <Status status={instance.status} enabled={instance.enabled} />
      </TableCell>
      <TableCell className="max-w-xs text-sm text-muted-foreground">{usedByText(instance)}</TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="xs" disabled={busy || editing} aria-label={`Edit ${instance.name}`} onClick={onEdit}>
            Edit
          </Button>
          <Button
            variant="outline"
            size="xs"
            disabled={busy || !instance.enabled}
            aria-label={`Restart ${instance.name}`}
            onClick={() => restart.mutate()}
          >
            {restart.isPending ? 'Restarting…' : 'Restart'}
          </Button>
          <Button
            variant="outline"
            size="xs"
            disabled={busy}
            aria-label={`Delete ${instance.name}`}
            onClick={() => {
              if (window.confirm(`Delete the plugin instance “${instance.name}”? Its process is stopped.`)) remove.mutate()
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

function InstalledPlugins() {
  const { data, isPending, isError } = useQuery(pluginsQuery)
  return (
    <section aria-labelledby="installed-heading" className="flex flex-col gap-3">
      <div>
        <h3 id="installed-heading" className="text-base font-semibold tracking-tight">
          Installed plugins
        </h3>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Plugins are installed on the server’s host, not here: each is a folder with a{' '}
          <code className="font-mono">telltail-plugin.json</code> manifest
          {data ? (
            <>
              {' '}
              in <code className="font-mono break-all">{data.path}</code>
            </>
          ) : null}
          . In scaled mode, install them on every node.
        </p>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading plugins…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the installed plugins.
        </p>
      ) : (
        <>
          {data.plugins.length === 0 ? (
            <p className="text-sm text-muted-foreground">No plugins installed.</p>
          ) : (
            <ul aria-label="Installed plugins" className="flex flex-col gap-2">
              {data.plugins.map((plugin) => (
                <li key={plugin.id} className="rounded-md border p-3 text-sm">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-medium">{plugin.name}</span>
                    {plugin.version && <span className="text-muted-foreground">v{plugin.version}</span>}
                    {plugin.capabilities.map((c) => (
                      <Badge key={c} variant="outline">
                        {capabilityLabels[c]}
                      </Badge>
                    ))}
                  </div>
                  {plugin.description && <p className="mt-1 text-muted-foreground">{plugin.description}</p>}
                  <p className="mt-1 text-xs text-muted-foreground">
                    <code className="font-mono">{plugin.id}</code> in <code className="font-mono">{plugin.folder}</code>
                  </p>
                </li>
              ))}
            </ul>
          )}
          {data.errors.length > 0 && (
            <div role="alert" className="flex flex-col gap-1 rounded-md border border-destructive/50 p-3 text-sm">
              <p className="font-medium text-destructive">Folders that couldn’t be loaded</p>
              <ul className="flex flex-col gap-1">
                {data.errors.map((e) => (
                  <li key={e.folder}>
                    <code className="font-mono">{e.folder}</code>: {e.error}
                  </li>
                ))}
              </ul>
            </div>
          )}
        </>
      )}
    </section>
  )
}

type Values = Record<string, string | boolean>

/** The form's starting values: the saved settings (secrets left empty), booleans with their default. */
function initialValues(plugin: InstalledPlugin | undefined, instance: PluginInstance | null): Values {
  const values: Values = {}
  for (const setting of plugin?.settings ?? []) {
    const saved = instance?.settings[setting.name]
    if (setting.type === 'boolean') values[setting.name] = typeof saved === 'boolean' ? saved : setting.default === true
    else values[setting.name] = setting.type === 'secret' || saved === undefined ? '' : String(saved)
  }
  return values
}

/** What to send: empty settings are left out (their default applies), and so are secrets not typed (kept). */
function settingsToSend(plugin: InstalledPlugin, values: Values, removeSecrets: Set<string>): PluginInstanceInput['settings'] {
  const settings: PluginInstanceInput['settings'] = {}
  for (const setting of plugin.settings) {
    const value = values[setting.name]
    if (setting.type === 'secret') {
      if (removeSecrets.has(setting.name)) settings[setting.name] = ''
      else if (typeof value === 'string' && value !== '') settings[setting.name] = value
    } else if (setting.type === 'boolean') {
      settings[setting.name] = value === true
    } else if (typeof value === 'string' && value.trim() !== '') {
      const trimmed = value.trim()
      const number = Number(trimmed)
      settings[setting.name] = setting.type === 'number' && Number.isFinite(number) ? number : trimmed
    }
  }
  return settings
}

function defaultText(setting: PluginSetting): string | undefined {
  if (setting.default === null || setting.default === undefined) return undefined
  if (setting.type === 'select') return setting.options.find((o) => o.value === setting.default)?.label ?? String(setting.default)
  return String(setting.default)
}

function InstanceForm({
  instance,
  plugins,
  onDone,
}: {
  instance: PluginInstance | null
  plugins: InstalledPlugin[]
  onDone: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [pluginId, setPluginId] = useState(instance?.pluginId ?? (plugins.length === 1 ? plugins[0].id : ''))
  const plugin = plugins.find((p) => p.id === pluginId)
  const [name, setName] = useState(instance?.name ?? '')
  const [enabled, setEnabled] = useState(instance?.enabled ?? true)
  const [values, setValues] = useState<Values>(() => initialValues(plugin, instance))
  const [removeSecrets, setRemoveSecrets] = useState<Set<string>>(() => new Set())
  const [errors, setErrors] = useState<Record<string, string>>({})

  const save = useMutation({
    mutationFn: (input: PluginInstanceInput) => (instance ? updatePluginInstance(instance.id, input) : createPluginInstance(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['plugins'] })
      if (mounted()) onDone()
    },
    onError: (error) => mounted() && setErrors(errorsFrom(error, 'Couldn’t save the instance. Try again.')),
  })

  function choosePlugin(next: string) {
    setPluginId(next)
    setValues(initialValues(plugins.find((p) => p.id === next), null))
    setRemoveSecrets(new Set())
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (!name.trim()) next.name = 'Enter a name.'
    if (!plugin && !instance) next.pluginId = 'Choose a plugin.'
    for (const setting of plugin?.settings ?? []) {
      const value = values[setting.name]
      const empty = typeof value === 'string' && value.trim() === ''
      const savedSecret = setting.type === 'secret' && instance?.secretsSet.includes(setting.name) && !removeSecrets.has(setting.name)
      if (setting.required && setting.type !== 'boolean' && empty && !savedSecret && setting.default === null)
        next[`settings.${setting.name}`] = `${setting.label} is required.`
      if (setting.type === 'number' && !empty && !Number.isFinite(Number(String(value).trim())))
        next[`settings.${setting.name}`] = 'Enter a number.'
    }
    setErrors(next)
    if (Object.keys(next).length > 0) return
    // A plugin no longer installed: renamed, enabled or disabled with its settings kept (left out).
    if (!plugin) {
      if (instance) save.mutate({ name: name.trim(), pluginId: instance.pluginId, enabled })
      return
    }
    save.mutate({ name: name.trim(), pluginId: plugin.id, settings: settingsToSend(plugin, values, removeSecrets), enabled })
  }

  const errorId = (key: string) => `${id}-${key}-error`.replace('.', '-')
  const controlId = (key: string) => `${id}-${key}`.replace('.', '-')
  const describedBy = (key: string, hint: boolean) =>
    [hint ? `${controlId(key)}-hint` : null, errors[key] ? errorId(key) : null].filter(Boolean).join(' ') || undefined
  const field = (key: string, label: string, control: ReactNode, hint?: ReactNode) => (
    <div key={key} className="flex flex-col gap-2">
      <Label htmlFor={controlId(key)}>{label}</Label>
      {control}
      {hint && (
        <p id={`${controlId(key)}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {errors[key] && (
        <p id={errorId(key)} className="text-sm text-destructive">
          {errors[key]}
        </p>
      )}
    </div>
  )

  function settingControl(setting: PluginSetting) {
    const key = `settings.${setting.name}`
    const value = values[setting.name]
    const setValue = (v: string | boolean) => setValues((current) => ({ ...current, [setting.name]: v }))
    const fallback = defaultText(setting)
    const common = {
      id: controlId(key),
      'aria-invalid': !!errors[key],
      'aria-describedby': describedBy(key, !!setting.help || setting.type === 'secret'),
    }

    if (setting.type === 'boolean') {
      return (
        <div key={key} className="flex flex-col gap-1">
          <label className="flex items-center gap-2 text-sm">
            <input
              type="checkbox"
              checked={value === true}
              onChange={(e) => setValue(e.target.checked)}
              className="size-4"
              aria-describedby={common['aria-describedby']}
            />
            {setting.label}
          </label>
          {setting.help && (
            <p id={`${controlId(key)}-hint`} className="text-sm text-muted-foreground">
              {setting.help}
            </p>
          )}
        </div>
      )
    }

    if (setting.type === 'select') {
      return field(
        key,
        setting.label,
        <select {...common} value={String(value ?? '')} onChange={(e) => setValue(e.target.value)} className={`${selectClass} w-72`}>
          <option value="">{fallback ? `Default (${fallback})` : setting.required ? 'Choose…' : 'None'}</option>
          {setting.options.map((o) => (
            <option key={o.value} value={o.value}>
              {o.label}
            </option>
          ))}
        </select>,
        setting.help,
      )
    }

    if (setting.type === 'secret') {
      const saved = instance?.secretsSet.includes(setting.name) ?? false
      const removing = removeSecrets.has(setting.name)
      return field(
        key,
        setting.label,
        <Input
          {...common}
          type="password"
          value={String(value ?? '')}
          onChange={(e) => setValue(e.target.value)}
          disabled={removing}
          placeholder={saved ? 'Saved: leave empty to keep it' : setting.required ? undefined : 'Optional'}
          className="font-mono"
          autoComplete="new-password"
          spellCheck={false}
        />,
        <>
          {setting.help && <span className="block">{setting.help}</span>}
          It can’t be shown again once saved.
          {saved && (
            <label className="mt-2 flex items-center gap-2 text-foreground">
              <input
                type="checkbox"
                checked={removing}
                onChange={(e) =>
                  setRemoveSecrets((current) => {
                    const next = new Set(current)
                    if (e.target.checked) next.add(setting.name)
                    else next.delete(setting.name)
                    return next
                  })
                }
                className="size-4"
              />
              Remove the saved value
            </label>
          )}
        </>,
      )
    }

    return field(
      key,
      setting.label,
      <Input
        {...common}
        type="text"
        inputMode={setting.type === 'number' ? 'decimal' : undefined}
        value={String(value ?? '')}
        onChange={(e) => setValue(e.target.value)}
        placeholder={fallback ? `Default: ${fallback}` : setting.required ? undefined : 'Optional'}
        autoComplete="off"
        spellCheck={false}
        className={setting.type === 'number' ? 'w-40' : undefined}
      />,
      setting.help,
    )
  }

  return (
    <form
      aria-label={instance ? `Edit ${instance.name}` : 'New instance'}
      onSubmit={submit}
      noValidate
      className="flex max-w-2xl flex-col gap-4 rounded-md border p-4"
    >
      {instance
        ? field(
            'pluginId',
            'Plugin',
            <p id={controlId('pluginId')} className="text-sm">
              {plugin?.name ?? instance.pluginId}
              {!plugin && <span className="text-destructive"> (not installed on this node: its settings are kept and can’t be edited)</span>}
            </p>,
          )
        : field(
            'pluginId',
            'Plugin',
            <select
              id={controlId('pluginId')}
              value={pluginId}
              onChange={(e) => choosePlugin(e.target.value)}
              className={`${selectClass} w-72`}
              aria-invalid={!!errors.pluginId}
              aria-describedby={describedBy('pluginId', false)}
            >
              <option value="">Choose…</option>
              {plugins.map((p) => (
                <option key={p.id} value={p.id}>
                  {p.name}
                </option>
              ))}
            </select>,
          )}

      {field(
        'name',
        'Name',
        <Input
          id={controlId('name')}
          value={name}
          onChange={(e) => setName(e.target.value)}
          placeholder="Orders archive"
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name', false)}
        />,
      )}

      {plugin && plugin.settings.length > 0 && (
        <fieldset className="flex flex-col gap-4">
          <legend className="mb-2 text-sm font-medium">{plugin.name} settings</legend>
          {plugin.settings.map(settingControl)}
        </fieldset>
      )}

      {errors.settings && <p className="text-sm text-destructive">{errors.settings}</p>}

      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} className="size-4" />
        Enabled
      </label>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : instance ? 'Save instance' : 'Create instance'}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
      {instance && <p className="text-sm text-muted-foreground">Saving restarts the instance on every node.</p>}
    </form>
  )
}
