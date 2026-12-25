import { useId, useRef, useState, type FormEvent } from 'react'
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
  errorsFrom,
  resetPassword,
  revokeUserAccessToken,
  roles,
  updateUser,
  userAccessTokensQuery,
  usersQuery,
  type Role,
  type User,
} from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

const selectClass =
  'h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

const roleDescriptions: Record<Role, string> = {
  Admin: 'Everything, including users, API keys and settings.',
  Editor: 'Read events; manage signals, dashboards and alerts.',
  Viewer: 'Read events and storage usage.',
}

const sentence = (text: string) => (/[.!?…]$/.test(text) ? text : `${text}.`)

/** Why a request failed, in one line, for the page to show once the request's form is gone. */
function reasonFrom(error: Error): string {
  const fields = error instanceof ApiError ? Object.values(error.errors).flat() : []
  const messages = fields.map((message) => message.trim()).filter(Boolean)
  const title = error instanceof ApiError ? error.title?.trim() : undefined
  return messages.length > 0 ? messages.map(sentence).join(' ') : sentence(title || 'Try again.')
}

/**
 * One opened add or reset form. Each opening is its own object with its own id (the form's `key`), so a request that
 * finishes after its form closed (another form opened, or the same user's again) knows it and leaves that form alone.
 */
type Opening = { id: number; kind: 'add' } | { id: number; kind: 'reset'; user: User }

/** What a failed request tried to change (`subject`, the same for every attempt at it) and what the page says. */
type Report = { subject: string; message: string }

/** A request that failed after its form closed. `opening` orders attempts at the same subject. */
type Failure = Report & { id: number; opening: number }

const resetFailed = (user: User, reason: string): Report => ({
  subject: `reset:${user.id}`,
  message: `Couldn’t change the password for ${user.userName}. ${reason}`,
})
// The server compares user names case-insensitively (upper-invariant normalisation).
const addSubject = (requested: string) => `add:${requested.toUpperCase()}`
const addFailed = (requested: string, reason: string): Report => ({
  subject: addSubject(requested),
  message: `Couldn’t add ${requested}. ${reason}`,
})

export function UsersPage() {
  const { data, isPending, isError } = useQuery(usersQuery)
  const { data: auth } = useQuery(authStateQuery)
  const id = useId()
  const mounted = useMounted()
  const heading = useRef<HTMLHeadingElement>(null)
  const openingIds = useRef(0)
  const failureIds = useRef(0)
  const [opening, setOpening] = useState<Opening | null>(null)
  // The opening shown, set with the state but synchronously: a request settling before the re-render still sees it.
  const current = useRef<Opening | null>(null)
  // The server error the open form shows: if another form replaces it unseen, the page keeps saying it.
  const shownError = useRef<(Report & { from: Opening }) | null>(null)
  const [tokensOf, setTokensOf] = useState<User | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [failures, setFailures] = useState<Failure[]>([])
  // The failures shown, set with the state but synchronously, like `current`.
  const failuresNow = useRef<Failure[]>([])
  // Per subject, the latest opening whose request succeeded: an earlier attempt failing after it is moot.
  const [succeeded] = useState(() => new Map<string, number>())

  const show = (next: Opening | null) => {
    current.current = next
    shownError.current = null
    setOpening(next)
  }
  const dismissId = (failure: Failure) => `${id}-dismiss-${failure.id}`
  const showFailures = (next: Failure[]) => {
    const before = failuresNow.current
    failuresNow.current = next
    setFailures(next)
    // A removed alert whose Dismiss button had focus hands it on: to the next alert's, else the previous one's, else
    // the heading. Only an alert already on screen can take it now: one added since the last render isn't yet.
    const active = document.activeElement
    const index = active ? before.findIndex((failure) => document.getElementById(dismissId(failure)) === active) : -1
    if (index < 0 || next.includes(before[index])) return
    const target = [...before.slice(index + 1), ...before.slice(0, index).reverse()]
      .filter((failure) => next.includes(failure))
      .map((failure) => document.getElementById(dismissId(failure)))
      .find((element) => element !== null)
    ;(target ?? heading.current)?.focus()
  }
  // Request callbacks can run after this page is gone (navigation away): they then change nothing.
  const stillOpen = (from: Opening) => mounted() && current.current === from
  const fail = (from: Opening, { subject, message }: Report) => {
    if (!mounted() || (succeeded.get(subject) ?? 0) > from.id) return
    const failure = { id: ++failureIds.current, subject, opening: from.id, message }
    showFailures([...failuresNow.current, failure])
  }
  const succeed = (from: Opening, subject: string, message: string) => {
    if (!mounted()) return
    succeeded.set(subject, Math.max(from.id, succeeded.get(subject) ?? 0))
    if (current.current === from) show(null)
    // A later attempt's failure still stands.
    showFailures(failuresNow.current.filter((failure) => failure.subject !== subject || failure.opening > from.id))
    setNotice(message)
  }
  const open = (next: { kind: 'add' } | { kind: 'reset'; user: User }) => {
    const left = shownError.current
    if (left && left.from === current.current) fail(left.from, left)
    setNotice(null)
    show({ ...next, id: ++openingIds.current })
  }
  const errorShown = (from: Opening, report: Report | null) => {
    if (stillOpen(from)) shownError.current = report && { ...report, from }
  }

  return (
    <section aria-labelledby="users-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="users-heading" ref={heading} tabIndex={-1} className="text-lg font-semibold tracking-tight outline-none">
            Users
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Viewers read events, Editors also manage signals, dashboards and alerts, Admins also manage users, API keys
            and settings.
          </p>
        </div>
        {opening?.kind !== 'add' && (
          <Button size="sm" onClick={() => open({ kind: 'add' })}>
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

      {failures.map((failure) => (
        <div key={failure.id} className="flex items-start justify-between gap-4">
          <p id={`${id}-failure-${failure.id}`} role="alert" className="text-sm text-destructive">
            {failure.message}
          </p>
          <Button
            id={dismissId(failure)}
            type="button"
            variant="ghost"
            size="xs"
            aria-describedby={`${id}-failure-${failure.id}`}
            onClick={() => showFailures(failuresNow.current.filter((other) => other.id !== failure.id))}
          >
            Dismiss
          </Button>
        </div>
      ))}

      {opening?.kind === 'add' && (
        <CreateUserForm
          key={opening.id}
          stillOpen={() => stillOpen(opening)}
          onCancel={() => show(null)}
          onCreated={(user, requested) =>
            succeed(opening, addSubject(requested), `Added ${user.userName}. Share the password with them securely.`)
          }
          onFailedLate={(requested, reason) => fail(opening, addFailed(requested, reason))}
          onErrorShown={(requested, reason) => errorShown(opening, reason === null ? null : addFailed(requested, reason))}
        />
      )}

      {opening?.kind === 'reset' && (
        <ResetPasswordForm
          key={opening.id}
          user={opening.user}
          stillOpen={() => stillOpen(opening)}
          onCancel={() => show(null)}
          onDone={() =>
            succeed(
              opening,
              `reset:${opening.user.id}`,
              `Password for ${opening.user.userName} changed. They were signed out everywhere.`,
            )
          }
          onFailedLate={(reason) => fail(opening, resetFailed(opening.user, reason))}
          onErrorShown={(reason) => errorShown(opening, reason === null ? null : resetFailed(opening.user, reason))}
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
                  // The user's form is already open: keep it, with what's typed and any save in flight.
                  if (current.current?.kind === 'reset' && current.current.user.id === user.id) return
                  open({ kind: 'reset', user })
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
  stillOpen,
  onCancel,
  onCreated,
  onFailedLate,
  onErrorShown,
}: {
  /** Whether this form's opening is still the one shown (another form may have opened while a request ran). */
  stillOpen: () => boolean
  onCancel: () => void
  /** Runs even if the form closed meanwhile: the page still says it's done. `requested` is the name sent. */
  onCreated: (user: User, requested: string) => void
  /** The add failed after this form closed, so the page says why. */
  onFailedLate: (requested: string, reason: string) => void
  /** The server error this form now shows (`null`: none), which the page keeps saying if another form replaces it. */
  onErrorShown: (requested: string, reason: string | null) => void
}) {
  const queryClient = useQueryClient()
  const id = useId()
  const [userName, setUserName] = useState('')
  const [password, setPassword] = useState('')
  const [role, setRole] = useState<Role>('Viewer')
  const [errors, setErrors] = useState<Record<string, string>>({})

  const create = useMutation({
    mutationFn: createUser,
    onSuccess: (user, request) => {
      void queryClient.invalidateQueries({ queryKey: usersQuery.queryKey })
      onCreated(user, request.userName)
    },
    // An open form shows why in its fields. A closed one can't, and a form opened since must be left alone.
    onError: (error, request) => {
      if (!stillOpen()) return onFailedLate(request.userName, reasonFrom(error))
      setErrors(errorsFrom(error, 'Couldn’t add the user. Try again.'))
      onErrorShown(request.userName, reasonFrom(error))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    if (create.isPending) return
    onErrorShown(userName.trim(), null)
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
  stillOpen,
  onCancel,
  onDone,
  onFailedLate,
  onErrorShown,
}: {
  user: User
  /** Whether this form's opening is still the one shown (another form may have opened while the save ran). */
  stillOpen: () => boolean
  onCancel: () => void
  /** Runs even if the form closed meanwhile: the page still says it's done. */
  onDone: () => void
  /** The reset failed after this form closed, so the page says why. */
  onFailedLate: (reason: string) => void
  /** The server error this form now shows (`null`: none), which the page keeps saying if another form replaces it. */
  onErrorShown: (reason: string | null) => void
}) {
  const id = useId()
  const [password, setPassword] = useState('')
  const [errors, setErrors] = useState<Record<string, string>>({})
  const reset = useMutation({
    mutationFn: () => resetPassword(user.id, password),
    onSuccess: () => onDone(),
    // An open form shows why under its field. A closed one can't, and a form opened since must be left alone.
    onError: (error) => {
      if (!stillOpen()) return onFailedLate(reasonFrom(error))
      setErrors(errorsFrom(error, 'Couldn’t change the password. Try again.'))
      onErrorShown(reasonFrom(error))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    if (reset.isPending) return
    onErrorShown(null)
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
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const onError = (e: Error) => {
    if (mounted()) setError(errorsFrom(e, 'Couldn’t save. Try again.').form ?? 'Couldn’t save. Try again.')
  }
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
        <UserGroups user={user} />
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
                  // Alert rules read as who saved them (#181): nothing says any more what those of a restricted user may read.
                  const rules =
                    user.role === 'Admin'
                      ? ''
                      : ' Alert rules they saved go on, but if an access policy applies to them, those stop until someone saves them again.'
                  if (window.confirm(`Delete “${user.userName}”? This can’t be undone.${rules}`)) remove.mutate()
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

/**
 * The groups a user's last single sign-on or directory sign-in recorded (access policies listing groups match them), and
 * as of when; for a user with such a sign-in whose groups weren't recorded yet, that they will be at the next one.
 */
function UserGroups({ user }: { user: User }) {
  const groups = user.groups ?? []
  if (!user.groupsUpdatedAt) {
    return user.sso || user.ldap || user.windows ? (
      <p className="mt-1 text-xs font-normal text-muted-foreground">Groups: recorded at their next sign-in</p>
    ) : null
  }

  const asOf = `as of ${formatDateTime(user.groupsUpdatedAt)}${user.groupsProvider ? ` (${user.groupsProvider})` : ''}`
  if (groups.length === 0) {
    return <p className="mt-1 text-xs font-normal text-muted-foreground">No groups, {asOf}</p>
  }

  return (
    <details className="mt-1 text-xs font-normal text-muted-foreground">
      <summary className="cursor-pointer">
        {groups.length === 1 ? '1 group' : `${groups.length} groups`}, {asOf}
      </summary>
      <ul aria-label={`Groups of ${user.userName}`} className="mt-1 flex max-h-40 max-w-md flex-col gap-0.5 overflow-y-auto font-mono break-all">
        {groups.map((group) => (
          <li key={group}>{group}</li>
        ))}
      </ul>
    </details>
  )
}
