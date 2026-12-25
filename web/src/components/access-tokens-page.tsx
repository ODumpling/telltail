import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Check, Copy, Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  accessTokenLifetimes,
  accessTokensQuery,
  authStateQuery,
  consoleTokensQuery,
  createAccessToken,
  createConsoleToken,
  errorsFrom,
  revokeAccessToken,
  revokeConsoleToken,
  type AccessToken,
  type CreatedAccessToken,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

/** Settings › Access tokens: the signed-in user's personal access tokens, for scripts and the command-line client. */
export function AccessTokensPage() {
  const { data: auth } = useQuery(authStateQuery)
  const signInOff = auth?.enabled === false
  return (
    <AccessTokens
      heading={
        <h2 id="access-tokens-heading" className="text-lg font-semibold tracking-tight">
          Access tokens
        </h2>
      }
      description={
        <>
          A token signs scripts and the <code className="font-mono">telltail</code> command-line client in as you, with
          your role: send it as <code className="font-mono">Authorization: Bearer &lt;token&gt;</code>. To send events,
          use an API key instead.
        </>
      }
      query={accessTokensQuery}
      enabled={auth !== undefined && !signInOff}
      unavailable={signInOff ? 'Sign-in is off, so scripts and the command-line client need no token.' : null}
      create={createAccessToken}
      revoke={revokeAccessToken}
    />
  )
}

/** The super-admins' console › Access tokens: the signed-in super-admin's own. */
export function ConsoleTokensPage() {
  const { data: auth } = useQuery(authStateQuery)
  // A token would go on working after they left the super-admin groups, which only a sign-in checks.
  const external = auth?.console?.user?.external === true
  return (
    <AccessTokens
      heading={
        <h1 id="access-tokens-heading" className="text-xl font-semibold tracking-tight">
          Access tokens
        </h1>
      }
      description={
        <>
          For scripts and <code className="font-mono">telltail tenants</code>: send one as{' '}
          <code className="font-mono">Authorization: Bearer &lt;token&gt;</code>. It creates, renames, disables, enables and
          deletes tenants as you, but can’t add Admins to them, nor manage super-admins or tokens.
        </>
      }
      query={consoleTokensQuery}
      enabled={!external}
      unavailable={
        external
          ? 'You sign in with single sign-on, which can’t create access tokens: one would go on working after you left the super-admin groups. For scripts, use a super-admin with a password.'
          : null
      }
      create={createConsoleToken}
      revoke={revokeConsoleToken}
    />
  )
}

type CreateToken = (request: { name: string; expiresInDays: number }) => Promise<CreatedAccessToken>

function AccessTokens({
  heading,
  description,
  query,
  enabled = true,
  unavailable = null,
  create,
  revoke,
}: {
  /** Its id is `access-tokens-heading`. */
  heading: ReactNode
  description: ReactNode
  query: typeof accessTokensQuery
  enabled?: boolean
  /** Why there are no tokens here (shown instead of them), or null. */
  unavailable?: string | null
  create: CreateToken
  revoke: (id: number) => Promise<void>
}) {
  const { data, isPending, isError } = useQuery({ ...query, enabled })
  const [creating, setCreating] = useState(false)
  const [created, setCreated] = useState<CreatedAccessToken | null>(null)
  const queryClient = useQueryClient()

  return (
    <section aria-labelledby="access-tokens-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          {heading}
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">{description}</p>
        </div>
        {!creating && !unavailable && (
          <Button
            size="sm"
            onClick={() => {
              setCreated(null)
              setCreating(true)
            }}
          >
            <Plus aria-hidden />
            Create token
          </Button>
        )}
      </div>

      {created && <NewTokenNotice created={created} onDismiss={() => setCreated(null)} />}

      {creating && (
        <CreateTokenForm
          send={create}
          onCancel={() => setCreating(false)}
          onCreated={(result) => {
            void queryClient.invalidateQueries({ queryKey: query.queryKey })
            setCreating(false)
            setCreated(result)
          }}
        />
      )}

      {unavailable ? (
        <p className="text-sm text-muted-foreground">{unavailable}</p>
      ) : isPending ? (
        <p className="text-sm text-muted-foreground">Loading access tokens…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load access tokens. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No access tokens yet.</p>
      ) : (
        <AccessTokensTable
          tokens={data}
          revoke={revoke}
          onRevoked={() => queryClient.invalidateQueries({ queryKey: query.queryKey })}
        />
      )}
    </section>
  )
}

function NewTokenNotice({ created, onDismiss }: { created: CreatedAccessToken; onDismiss: () => void }) {
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')
  const mounted = useMounted()
  return (
    <div role="status" className="flex flex-col gap-3 rounded-md border border-primary/40 bg-primary/5 p-4">
      <p className="text-sm">
        Token <span className="font-medium">{created.accessToken.name}</span> created. Copy it now; it won’t be shown
        again.
      </p>
      <div className="flex flex-wrap items-center gap-2">
        <code
          data-testid="new-access-token"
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
      {copy === 'failed' && <p className="text-sm text-destructive">Couldn’t copy. Select the token and copy it manually.</p>}
      <p className="text-sm text-muted-foreground">
        Command line: <code className="font-mono">telltail login --server {window.location.origin} --token -</code>, then paste
        the token when asked (it isn’t shown, nor kept in your shell history), or pipe it in.
      </p>
    </div>
  )
}

function CreateTokenForm({
  send,
  onCancel,
  onCreated,
}: {
  send: CreateToken
  onCancel: () => void
  onCreated: (created: CreatedAccessToken) => void
}) {
  const mounted = useMounted()
  const id = useId()
  const [name, setName] = useState('')
  const [days, setDays] = useState(String(accessTokenLifetimes.default))
  const [errors, setErrors] = useState<Record<string, string>>({})

  const create = useMutation({
    mutationFn: send,
    onSuccess: onCreated,
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t create the token. Try again.'))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    const expiresInDays = Number(days)
    if (!name.trim()) next.name = 'Enter a name.'
    if (!Number.isInteger(expiresInDays) || expiresInDays < 1 || expiresInDays > accessTokenLifetimes.max)
      next.expiresInDays = `Enter 1–${accessTokenLifetimes.max} days.`
    setErrors(next)
    if (Object.keys(next).length > 0) return
    create.mutate({ name: name.trim(), expiresInDays })
  }

  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[field] ? `${id}-${field}-error` : undefined)

  return (
    <form aria-label="Create access token" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-name`}>Name</Label>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(e) => setName(e.target.value)}
          placeholder="Deploy script"
          autoFocus
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name')}
        />
        {fieldError('name')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-days`}>Expires after (days)</Label>
        <Input
          id={`${id}-days`}
          type="number"
          inputMode="numeric"
          min={1}
          max={accessTokenLifetimes.max}
          value={days}
          onChange={(e) => setDays(e.target.value)}
          className="w-32"
          aria-invalid={!!errors.expiresInDays}
          aria-describedby={describedBy('expiresInDays') ?? `${id}-days-hint`}
        />
        <p id={`${id}-days-hint`} className="text-sm text-muted-foreground">
          At most {accessTokenLifetimes.max} days. Revoke a token any time.
        </p>
        {fieldError('expiresInDays')}
      </div>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={create.isPending}>
          {create.isPending ? 'Creating…' : 'Create token'}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={create.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

const formatDate = (iso: string) => new Date(iso).toLocaleDateString()

/** Tokens with a revoke button each; also the Admin's view of a user's tokens. */
export function AccessTokensTable({
  tokens,
  revoke,
  onRevoked,
}: {
  tokens: AccessToken[]
  revoke: (id: number) => Promise<void>
  onRevoked: () => void
}) {
  // When the list was rendered: tokens past it show as expired.
  const [now] = useState(() => Date.now())
  const lastUsed = tokens.some((token) => token.lastUsedAt !== undefined)
  return (
    <Table>
      <TableHeader>
        <TableRow>
          <TableHead>Name</TableHead>
          <TableHead>Token</TableHead>
          <TableHead>Created</TableHead>
          <TableHead>Expires</TableHead>
          {lastUsed && <TableHead>Last used</TableHead>}
          <TableHead>
            <span className="sr-only">Actions</span>
          </TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {tokens.map((token) => (
          <AccessTokenRow key={token.id} token={token} now={now} revoke={revoke} onRevoked={onRevoked} />
        ))}
      </TableBody>
    </Table>
  )
}

function AccessTokenRow({
  token,
  now,
  revoke,
  onRevoked,
}: {
  token: AccessToken
  now: number
  revoke: (id: number) => Promise<void>
  onRevoked: () => void
}) {
  const mutation = useMutation({ mutationFn: () => revoke(token.id), onSettled: onRevoked })
  const expired = new Date(token.expiresAt).getTime() <= now

  return (
    <TableRow className={expired ? 'text-muted-foreground' : undefined}>
      <TableCell className="font-medium">{token.name}</TableCell>
      <TableCell className="font-mono text-xs">{token.prefix}…</TableCell>
      <TableCell className="text-xs tabular-nums">
        <time dateTime={token.createdAt}>{formatDate(token.createdAt)}</time>
      </TableCell>
      <TableCell className="text-xs tabular-nums">
        {expired ? (
          <Badge variant="outline">Expired</Badge>
        ) : (
          <time dateTime={token.expiresAt}>{formatDate(token.expiresAt)}</time>
        )}
      </TableCell>
      {token.lastUsedAt !== undefined && (
        <TableCell className="text-xs tabular-nums">
          {token.lastUsedAt ? <time dateTime={token.lastUsedAt}>{formatDate(token.lastUsedAt)}</time> : 'Never'}
        </TableCell>
      )}
      <TableCell className="text-right">
        <Button
          variant="outline"
          size="xs"
          disabled={mutation.isPending}
          aria-label={`Revoke ${token.name}`}
          onClick={() => {
            if (window.confirm(`Revoke “${token.name}”? Scripts using it will be rejected.`)) mutation.mutate()
          }}
        >
          Revoke
        </Button>
        {mutation.isError && (
          <p role="alert" className="mt-1 text-xs text-destructive">
            Couldn’t revoke. Try again.
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}
