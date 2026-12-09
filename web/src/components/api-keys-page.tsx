import { Fragment, useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Check, Copy, Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  ApiError,
  apiKeysQuery,
  createApiKey,
  logLevels,
  revokeApiKey,
  type ApiKey,
  type ApiKeyPermission,
  type CreatedApiKey,
} from '@/lib/api'
import { parseProperties } from '@/lib/properties'
import { BrowserFields, BrowserSettings, BrowserSnippet } from '@/components/api-key-browser'
import { emptyBrowserDraft, isBrowserAccess, parseBrowserDraft } from '@/lib/browser-access'
import { useMounted } from '@/lib/use-mounted'

export function ApiKeysPage() {
  const { data, isPending, isError } = useQuery(apiKeysQuery)
  const [creating, setCreating] = useState(false)
  const [created, setCreated] = useState<CreatedApiKey | null>(null)

  return (
    <section aria-labelledby="api-keys-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="api-keys-heading" className="text-lg font-semibold tracking-tight">
            API keys
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Clients send a key as <code className="font-mono">Authorization: Bearer &lt;key&gt;</code> when ingesting
            events. Public keys are for web pages: they only send events, from the origins they allow.
          </p>
        </div>
        {!creating && (
          <Button
            size="sm"
            onClick={() => {
              setCreated(null)
              setCreating(true)
            }}
          >
            <Plus aria-hidden />
            Create key
          </Button>
        )}
      </div>

      {created && <NewKeyNotice created={created} onDismiss={() => setCreated(null)} />}

      {creating && (
        <CreateKeyForm
          onCancel={() => setCreating(false)}
          onCreated={(result) => {
            setCreating(false)
            setCreated(result)
          }}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading API keys…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load API keys. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No API keys yet.</p>
      ) : (
        <ApiKeysTable keys={data} />
      )}
    </section>
  )
}

function NewKeyNotice({ created, onDismiss }: { created: CreatedApiKey; onDismiss: () => void }) {
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')
  const mounted = useMounted()
  return (
    <div role="status" className="flex flex-col gap-3 rounded-md border border-primary/40 bg-primary/5 p-4">
      <p className="text-sm">
        Key <span className="font-medium">{created.apiKey.title}</span> created. Copy it now; it won’t be shown again.
      </p>
      <div className="flex flex-wrap items-center gap-2">
        <code
          data-testid="new-api-key"
          className="min-w-0 flex-1 rounded bg-muted px-2 py-1.5 font-mono text-sm break-all select-all"
        >
          {created.token}
        </code>
        <Button
          variant="outline"
          size="sm"
          onClick={() => {
            // The clipboard API is missing on plain-HTTP origins other than localhost.
            if (!navigator.clipboard) return setCopy('failed')
            navigator.clipboard.writeText(created.token).then(
              () => {
                if (mounted()) setCopy('copied')
              },
              () => {
                if (mounted()) setCopy('failed')
              },
            )
          }}
        >
          {copy === 'copied' ? <Check aria-hidden /> : <Copy aria-hidden />}
          {copy === 'copied' ? 'Copied' : 'Copy'}
        </Button>
        <Button variant="ghost" size="sm" onClick={onDismiss}>
          Done
        </Button>
      </div>
      {copy === 'failed' && <p className="text-sm text-destructive">Couldn’t copy. Select the key and copy it manually.</p>}
      {created.apiKey.public && <BrowserSnippet token={created.token} />}
    </div>
  )
}

const anyLevel = ''

function CreateKeyForm({ onCancel, onCreated }: { onCancel: () => void; onCreated: (created: CreatedApiKey) => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [title, setTitle] = useState('')
  const [minimumLevel, setMinimumLevel] = useState(anyLevel)
  const [properties, setProperties] = useState('')
  const [permissions, setPermissions] = useState<Set<ApiKeyPermission>>(new Set(['ingest']))
  const [isPublic, setIsPublic] = useState(false)
  const [browser, setBrowser] = useState(emptyBrowserDraft)
  const [errors, setErrors] = useState<Record<string, string>>({})

  const create = useMutation({
    mutationFn: createApiKey,
    onSuccess: (result) => {
      void queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey })
      onCreated(result)
    },
    onError: (error) => {
      if (!mounted()) return
      const fieldErrors = error instanceof ApiError ? error.errors : {}
      setErrors(
        Object.keys(fieldErrors).length > 0
          ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
          : { form: 'Couldn’t create the key. Try again.' },
      )
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const parsed = parseProperties(properties)
    const next: Record<string, string> = {}
    if (!title.trim()) next.title = 'Enter a title.'
    if (typeof parsed === 'string') next.appliedProperties = parsed
    if (!isPublic && permissions.size === 0) next.permissions = 'Choose at least one permission.'
    const access = isPublic ? parseBrowserDraft(browser) : null
    if (access && !isBrowserAccess(access)) Object.assign(next, access)
    setErrors(next)
    if (Object.keys(next).length > 0 || typeof parsed === 'string') return
    const request = {
      title: title.trim(),
      minimumLevel: minimumLevel || null,
      appliedProperties: parsed,
      permissions: isPublic ? (['ingest'] as ApiKeyPermission[]) : [...permissions],
    }
    create.mutate(access && isBrowserAccess(access) ? { ...request, public: true, ...access } : request)
  }

  function togglePermission(permission: ApiKeyPermission, checked: boolean) {
    setPermissions((current) => {
      const next = new Set(current)
      if (checked) next.add(permission)
      else next.delete(permission)
      return next
    })
  }

  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[field] ? `${id}-${field}-error` : undefined)

  return (
    <form
      aria-label="Create API key"
      onSubmit={submit}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
    >
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-title`}>Title</Label>
        <Input
          id={`${id}-title`}
          value={title}
          onChange={(e) => setTitle(e.target.value)}
          placeholder="Orders service"
          autoFocus
          aria-invalid={!!errors.title}
          aria-describedby={describedBy('title')}
        />
        {fieldError('title')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-level`}>Minimum level</Label>
        <select
          id={`${id}-level`}
          value={minimumLevel}
          onChange={(e) => setMinimumLevel(e.target.value)}
          aria-describedby={describedBy('minimumLevel') ?? `${id}-level-hint`}
          className="h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30"
        >
          <option value={anyLevel}>Any level</option>
          {logLevels.map((level) => (
            <option key={level} value={level}>
              {level}
            </option>
          ))}
        </select>
        <p id={`${id}-level-hint`} className="text-sm text-muted-foreground">
          Events below this level are dropped.
        </p>
        {fieldError('minimumLevel')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-properties`}>Applied properties</Label>
        <Textarea
          id={`${id}-properties`}
          value={properties}
          onChange={(e) => setProperties(e.target.value)}
          placeholder={'env=prod\nteam=orders'}
          rows={3}
          className="font-mono"
          aria-invalid={!!errors.appliedProperties}
          aria-describedby={describedBy('appliedProperties') ?? `${id}-properties-hint`}
        />
        <p id={`${id}-properties-hint`} className="text-sm text-muted-foreground">
          One <code className="font-mono">name=value</code> per line, added to every event sent with this key.
        </p>
        {fieldError('appliedProperties')}
      </div>

      <fieldset className="flex flex-col gap-2">
        <legend className="mb-2 text-sm font-medium">Kind</legend>
        <KindRadio
          id={`${id}-secret`}
          name={`${id}-kind`}
          label="Secret: for servers, agents and scripts"
          checked={!isPublic}
          onChange={() => setIsPublic(false)}
        />
        <KindRadio
          id={`${id}-public`}
          name={`${id}-kind`}
          label="Public: for web pages (ingest only, from allowed origins, rate limited)"
          checked={isPublic}
          onChange={() => setIsPublic(true)}
        />
        {fieldError('public')}
      </fieldset>

      {isPublic && <BrowserFields draft={browser} onChange={setBrowser} errors={errors} />}

      <fieldset
        className="flex flex-col gap-2"
        aria-describedby={describedBy('permissions')}
        hidden={isPublic}
        disabled={isPublic}
      >
        <legend className="mb-2 text-sm font-medium">Permissions</legend>
        <PermissionCheckbox
          id={`${id}-ingest`}
          label="Ingest events"
          checked={permissions.has('ingest')}
          onChange={(checked) => togglePermission('ingest', checked)}
        />
        <PermissionCheckbox
          id={`${id}-read`}
          label="Read events"
          checked={permissions.has('read')}
          onChange={(checked) => togglePermission('read', checked)}
        />
        {fieldError('permissions')}
      </fieldset>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={create.isPending}>
          {create.isPending ? 'Creating…' : 'Create key'}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={create.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

function KindRadio({
  id,
  name,
  label,
  checked,
  onChange,
}: {
  id: string
  name: string
  label: string
  checked: boolean
  onChange: () => void
}) {
  return (
    <div className="flex items-center gap-2">
      <input
        id={id}
        name={name}
        type="radio"
        checked={checked}
        onChange={onChange}
        className="size-4 accent-primary focus-visible:outline-2 focus-visible:outline-ring"
      />
      <Label htmlFor={id} className="font-normal">
        {label}
      </Label>
    </div>
  )
}

function PermissionCheckbox({
  id,
  label,
  checked,
  onChange,
}: {
  id: string
  label: string
  checked: boolean
  onChange: (checked: boolean) => void
}) {
  return (
    <div className="flex items-center gap-2">
      <input
        id={id}
        type="checkbox"
        checked={checked}
        onChange={(e) => onChange(e.target.checked)}
        className="size-4 rounded accent-primary focus-visible:outline-2 focus-visible:outline-ring"
      />
      <Label htmlFor={id} className="font-normal">
        {label}
      </Label>
    </div>
  )
}

function ApiKeysTable({ keys }: { keys: ApiKey[] }) {
  return (
    <Table>
      <TableHeader>
        <TableRow>
          <TableHead>Title</TableHead>
          <TableHead>Key</TableHead>
          <TableHead>Minimum level</TableHead>
          <TableHead>Applied properties</TableHead>
          <TableHead>Permissions</TableHead>
          <TableHead>Created</TableHead>
          <TableHead>
            <span className="sr-only">Actions</span>
          </TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {keys.map((key) => (
          <ApiKeyRow key={key.id} apiKey={key} />
        ))}
      </TableBody>
    </Table>
  )
}

function ApiKeyRow({ apiKey }: { apiKey: ApiKey }) {
  const queryClient = useQueryClient()
  const revoke = useMutation({
    mutationFn: () => revokeApiKey(apiKey.id),
    onSettled: () => queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey }),
  })
  const [editing, setEditing] = useState(false)
  const revoked = apiKey.revokedAt !== null
  const properties = Object.entries(apiKey.appliedProperties)

  return (
    <Fragment>
      <TableRow className={revoked ? 'text-muted-foreground' : undefined}>
        <TableCell className="font-medium">
          <div className="flex items-center gap-2">
            {apiKey.title}
            {apiKey.public && <Badge variant="secondary">Public</Badge>}
          </div>
          {apiKey.public && (
            <div className="mt-1 font-mono text-xs font-normal break-all text-muted-foreground">
              {apiKey.allowedOrigins.join(', ')}
            </div>
          )}
        </TableCell>
        <TableCell className="font-mono text-xs">{apiKey.tokenPrefix}…</TableCell>
        <TableCell>{apiKey.minimumLevel ?? 'Any'}</TableCell>
        <TableCell className="font-mono text-xs">
          {properties.length === 0 ? '—' : properties.map(([name, value]) => `${name}=${value}`).join(', ')}
        </TableCell>
        <TableCell>{apiKey.permissions.join(', ')}</TableCell>
        <TableCell className="text-xs tabular-nums">
          <time dateTime={apiKey.createdAt}>{new Date(apiKey.createdAt).toLocaleDateString()}</time>
        </TableCell>
        <TableCell className="text-right">
          {revoked ? (
            <Badge variant="outline">Revoked</Badge>
          ) : (
            <div className="flex justify-end gap-2">
              {apiKey.public && (
                <Button
                  variant="outline"
                  size="xs"
                  aria-expanded={editing}
                  aria-label={`Browser settings for ${apiKey.title}`}
                  onClick={() => setEditing((open) => !open)}
                >
                  Browser settings
                </Button>
              )}
              <Button
                variant="outline"
                size="xs"
                disabled={revoke.isPending}
                aria-label={`Revoke ${apiKey.title}`}
                onClick={() => {
                  if (window.confirm(`Revoke “${apiKey.title}”? Clients using it will be rejected.`)) revoke.mutate()
                }}
              >
                Revoke
              </Button>
            </div>
          )}
          {revoke.isError && (
            <p role="alert" className="mt-1 text-xs text-destructive">
              Couldn’t revoke. Try again.
            </p>
          )}
        </TableCell>
      </TableRow>
      {editing && !revoked && (
        <TableRow>
          <TableCell colSpan={7} className="whitespace-normal">
            <BrowserSettings apiKey={apiKey} onClose={() => setEditing(false)} />
          </TableCell>
        </TableRow>
      )}
    </Fragment>
  )
}
