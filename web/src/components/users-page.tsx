import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { AccessTokensTable } from '@/components/access-tokens-page'
import {
  ApiError,
  authStateQuery,
  createUser,
  deleteUser,
  resetPassword,
  revokeUserAccessToken,
  roles,
  updateUser,
  userAccessTokensQuery,
  usersQuery,
  type Role,
  type User,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

const selectClass =
  'h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

const roleDescriptions: Record<Role, string> = {
  Admin: 'Everything, including users, API keys and settings.',
  Editor: 'Read events; manage signals, dashboards and alerts.',
  Viewer: 'Read events and storage usage.',
}

/** Field errors from a failed request, or `form` with a fallback message. */
function errorsFrom(error: Error, fallback: string): Record<string, string> {
  const fieldErrors = error instanceof ApiError ? error.errors : {}
  return Object.keys(fieldErrors).length > 0
    ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
    : { form: (error instanceof ApiError && error.title) || fallback }
}

/** Why a request failed, in one line, for the page to show once the request's form is gone. */
function reasonFrom(error: Error): string {
  return Object.values(errorsFrom(error, 'Try again.')).join(' ')
}

export function UsersPage() {
  const { data, isPending, isError } = useQuery(usersQuery)
  const { data: auth } = useQuery(authStateQuery)
  // A token per opened add form, so an add that finishes late closes only its own form.
  const [creating, setCreating] = useState<object | null>(null)
  const [resetting, setResetting] = useState<User | null>(null)
  const [tokensOf, setTokensOf] = useState<User | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  // Requests that failed after their form closed: the form can't say why any more, so the page does.
  const [failures, setFailures] = useState<string[]>([])
  const failed = (message: string) => setFailures((shown) => [...shown, message])
  const clearMessages = () => {
    setNotice(null)
    setFailures([])
  }

  return (
    <section aria-labelledby="users-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="users-heading" className="text-lg font-semibold tracking-tight">
            Users
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Viewers read events, Editors also manage signals, dashboards and alerts, Admins also manage users, API keys
            and settings.
          </p>
        </div>
        {!creating && (
          <Button
            size="sm"
            onClick={() => {
              clearMessages()
              setResetting(null)
              setCreating({})
            }}
          >
            <Plus aria-hidden />
            Add user
          </Button>
        )}
      </div>

      {notice && (
        <p role="status" className="text-sm">
          {notice}
        </p>
      )}

      {failures.map((failure, index) => (
        <p key={index} role="alert" className="text-sm text-destructive">
          {failure}
        </p>
      ))}

      {creating && (
        <CreateUserForm
          onCancel={() => setCreating(null)}
          onCreated={(user) => {
            setCreating((open) => (open === creating ? null : open))
            setNotice(`Added ${user.userName}. Share the password with them securely.`)
          }}
          onFailedLate={(userName, reason) => failed(`Couldn’t add ${userName}. ${reason}`)}
        />
      )}

      {resetting && (
        <ResetPasswordForm
          key={resetting.id}
          user={resetting}
          onCancel={() => setResetting(null)}
          onDone={(done) => {
            // Close only the form this save came from: a form opened since (another user's, or the same user's
            // again, with its own save maybe in flight) stays open. Each opening is its own object.
            setResetting((open) => (open === done ? null : open))
            setNotice(`Password for ${done.userName} changed. They were signed out everywhere.`)
          }}
          onFailedLate={(failedFor, reason) => failed(`Couldn’t change the password for ${failedFor.userName}. ${reason}`)}
        />
      )}

      {tokensOf && <UserTokens key={tokensOf.id} user={tokensOf} onClose={() => setTokensOf(null)} />}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading users…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load users. Check that the server is running, then reload.
        </p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>User name</TableHead>
              <TableHead>Role</TableHead>
              <TableHead>Status</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((user) => (
              <UserRow
                key={user.id}
                user={user}
                self={user.userName === auth?.user?.userName}
                // The directory checks a linked user's password while LDAP sign-in is on: TellTail can't set one.
                directoryPassword={Boolean(auth?.ldap && user.ldap)}
                onResetPassword={() => {
                  clearMessages()
                  setCreating(null)
                  setResetting({ ...user })
                }}
                onShowTokens={() => setTokensOf(user)}
              />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

/** A user's access tokens, each revocable. */
function UserTokens({ user, onClose }: { user: User; onClose: () => void }) {
  const queryClient = useQueryClient()
  const query = userAccessTokensQuery(user.id)
  const { data, isPending, isError } = useQuery(query)
  return (
    <section aria-label={`Access tokens of ${user.userName}`} className="flex flex-col gap-3 rounded-md border p-4">
      <div className="flex items-center justify-between gap-4">
        <h3 className="text-sm font-medium">Access tokens of {user.userName}</h3>
        <Button variant="ghost" size="sm" onClick={onClose}>
          Close
        </Button>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading access tokens…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load access tokens. Try again.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No access tokens.</p>
      ) : (
        <AccessTokensTable
          tokens={data}
          revoke={(id) => revokeUserAccessToken(user.id, id)}
          onRevoked={() => queryClient.invalidateQueries({ queryKey: query.queryKey })}
        />
      )}
    </section>
  )
}

function CreateUserForm({
  onCancel,
  onCreated,
  onFailedLate,
}: {
  onCancel: () => void
  onCreated: (user: User) => void
  /** The add failed after this form closed (another form opened meanwhile), so the page says why. */
  onFailedLate: (userName: string, reason: string) => void
}) {
  const queryClient = useQueryClient()
  const id = useId()
  const mounted = useMounted()
  const [userName, setUserName] = useState('')
  const [password, setPassword] = useState('')
  const [role, setRole] = useState<Role>('Viewer')
  const [errors, setErrors] = useState<Record<string, string>>({})

  const create = useMutation({
    mutationFn: createUser,
    onSuccess: (user) => {
      void queryClient.invalidateQueries({ queryKey: usersQuery.queryKey })
      onCreated(user)
    },
    // An open form shows why in its fields. A closed one can't, and a form opened since must be left alone.
    onError: (error, request) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t add the user. Try again.'))
      else onFailedLate(request.userName, reasonFrom(error))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (!userName.trim()) next.userName = 'Enter a user name.'
    if (password.length < 12) next.password = 'Use at least 12 characters.'
    setErrors(next)
    if (Object.keys(next).length > 0) return
    create.mutate({ userName: userName.trim(), password, role })
  }

  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[field] ? `${id}-${field}-error` : undefined)

  return (
    <form aria-label="Add user" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-name`}>User name</Label>
        <Input
          id={`${id}-name`}
          value={userName}
          onChange={(e) => setUserName(e.target.value)}
          maxLength={256}
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.userName}
          aria-describedby={describedBy('userName')}
        />
        {fieldError('userName')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-password`}>Initial password</Label>
        <Input
          id={`${id}-password`}
          type="password"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          autoComplete="new-password"
          aria-invalid={!!errors.password}
          aria-describedby={describedBy('password') ?? `${id}-password-hint`}
        />
        <p id={`${id}-password-hint`} className="text-sm text-muted-foreground">
          At least 12 characters.
        </p>
        {fieldError('password')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-role`}>Role</Label>
        <select
          id={`${id}-role`}
          value={role}
          onChange={(e) => setRole(e.target.value as Role)}
          aria-describedby={describedBy('role') ?? `${id}-role-hint`}
          className={selectClass}
        >
          {roles.map((r) => (
            <option key={r} value={r}>
              {r}
            </option>
          ))}
        </select>
        <p id={`${id}-role-hint`} className="text-sm text-muted-foreground">
          {roleDescriptions[role]}
        </p>
        {fieldError('role')}
      </div>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" disabled={create.isPending}>
          {create.isPending ? 'Adding…' : 'Add user'}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={create.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

function ResetPasswordForm({
  user,
  onCancel,
  onDone,
  onFailedLate,
}: {
  user: User
  onCancel: () => void
  onDone: (user: User) => void
  /** The reset failed after this form closed (another form opened meanwhile), so the page says why. */
  onFailedLate: (user: User, reason: string) => void
}) {
  const id = useId()
  const mounted = useMounted()
  const [password, setPassword] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const reset = useMutation({
    mutationFn: () => resetPassword(user.id, password),
    // Runs even if this form went away meanwhile (another user's opened): the page still says it's done.
    onSuccess: () => onDone(user),
    // An open form shows why under its field. A closed one can't, and a form opened since must be left alone.
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t change the password. Try again.'))
      else onFailedLate(user, reasonFrom(error))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    if (password.length < 12) return setErrors({ password: 'Use at least 12 characters.' })
    setErrors({})
    reset.mutate()
  }

  const error = errors.password ?? errors.userName ?? errors.form
  return (
    <form
      aria-label={`Reset password for ${user.userName}`}
      onSubmit={submit}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
    >
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-password`}>New password for {user.userName}</Label>
        <Input
          id={`${id}-password`}
          type="password"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          autoComplete="new-password"
          autoFocus
          aria-invalid={!!error}
          aria-describedby={error ? `${id}-error` : `${id}-hint`}
        />
        {error ? (
          <p id={`${id}-error`} className="text-sm text-destructive">
            {error}
          </p>
        ) : (
          <p id={`${id}-hint`} className="text-sm text-muted-foreground">
            At least 12 characters. Signs {user.userName} out everywhere.
          </p>
        )}
      </div>
      <div className="flex gap-2">
        <Button type="submit" disabled={reset.isPending}>
          {reset.isPending ? 'Saving…' : 'Set password'}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={reset.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

function UserRow({
  user,
  self,
  directoryPassword,
  onResetPassword,
  onShowTokens,
}: {
  user: User
  self: boolean
  directoryPassword: boolean
  onResetPassword: () => void
  onShowTokens: () => void
}) {
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const onError = (e: Error) => setError(errorsFrom(e, 'Couldn’t save. Try again.').form ?? 'Couldn’t save. Try again.')
  const onSettled = () => queryClient.invalidateQueries({ queryKey: usersQuery.queryKey })
  const update = useMutation({
    mutationFn: (changes: { role?: Role; disabled?: boolean }) => updateUser(user.id, changes),
    onMutate: () => setError(null),
    onError,
    onSettled,
  })
  const remove = useMutation({ mutationFn: () => deleteUser(user.id), onMutate: () => setError(null), onError, onSettled })
  const busy = update.isPending || remove.isPending

  return (
    <TableRow className={user.disabled ? 'text-muted-foreground' : undefined}>
      <TableCell className="font-medium">
        {user.userName}
        {self && <span className="ml-1 font-normal text-muted-foreground">(you)</span>}
        {user.sso && (
          <Badge variant="secondary" className="ml-2" title="Signs in with single sign-on">
            SSO
          </Badge>
        )}
        {user.windows && (
          <Badge variant="secondary" className="ml-2" title="Signs in with Windows integrated sign-in">
            Windows
          </Badge>
        )}
        {user.ldap && (
          <Badge variant="secondary" className="ml-2" title="Signs in with a directory account (LDAP)">
            LDAP
          </Badge>
        )}
      </TableCell>
      <TableCell>
        {self ? (
          user.role
        ) : (
          <select
            aria-label={`Role for ${user.userName}`}
            value={user.role ?? ''}
            disabled={busy}
            onChange={(e) => update.mutate({ role: e.target.value as Role })}
            className={`${selectClass} w-32`}
          >
            {user.role === null && <option value="">No role</option>}
            {roles.map((r) => (
              <option key={r} value={r}>
                {r}
              </option>
            ))}
          </select>
        )}
      </TableCell>
      <TableCell>{user.disabled ? <Badge variant="outline">Disabled</Badge> : 'Active'}</TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          {!directoryPassword && (
            <Button variant="outline" size="xs" disabled={busy} aria-label={`Reset password for ${user.userName}`} onClick={onResetPassword}>
              Reset password
            </Button>
          )}
          <Button variant="outline" size="xs" aria-label={`Access tokens of ${user.userName}`} onClick={onShowTokens}>
            Tokens
          </Button>
          {!self && (
            <>
              <Button
                variant="outline"
                size="xs"
                disabled={busy}
                aria-label={`${user.disabled ? 'Enable' : 'Disable'} ${user.userName}`}
                onClick={() => update.mutate({ disabled: !user.disabled })}
              >
                {user.disabled ? 'Enable' : 'Disable'}
              </Button>
              <Button
                variant="outline"
                size="xs"
                disabled={busy}
                aria-label={`Delete ${user.userName}`}
                onClick={() => {
                  if (window.confirm(`Delete “${user.userName}”? This can’t be undone.`)) remove.mutate()
                }}
              >
                Delete
              </Button>
            </>
          )}
        </div>
        {error && (
          <p role="alert" className="mt-1 text-xs text-destructive">
            {error}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}
