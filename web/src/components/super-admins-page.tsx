import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { ConsoleForm, CredentialsFields, TextField } from '@/components/console-forms'
import {
  authStateQuery,
  createSuperAdmin,
  removeSuperAdmin,
  resetSuperAdminTwoFactor,
  setSuperAdminPassword,
  superAdminsQuery,
  type SuperAdmin,
} from '@/lib/api'
import { checkCredentials, errorsOf, minPasswordLength, reasonOf, type FieldErrors } from '@/lib/console'
import { formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

type Panel = { kind: 'create' } | { kind: 'password'; admin: SuperAdmin }

/** Who can sign in to the console. */
export function SuperAdminsPage() {
  const { data, isPending, isError } = useQuery(superAdminsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const self = auth?.console?.user?.userName
  const queryClient = useQueryClient()
  const mounted = useMounted()
  const [panel, setPanel] = useState<Panel | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  // The page sends what its forms ask for, one at a time: none opens or closes meanwhile. Who changed their own
  // password or removed themselves is signed out: reading the list again finds that out, and goes to sign-in.
  const refresh = () => queryClient.invalidateQueries({ queryKey: superAdminsQuery.queryKey })
  const action = useMutation({
    mutationFn: ({ run }: { run: () => Promise<unknown>; done: string }) => run(),
    onSuccess: (_, { done }) => {
      if (!mounted()) return
      setPanel(null)
      setNotice(done)
    },
    onSettled: refresh,
  })
  const remove = useMutation({ mutationFn: ({ id }: SuperAdmin) => removeSuperAdmin(id), onSettled: refresh })
  const busy = action.isPending || remove.isPending
  const show = (next: Panel | null) => {
    action.reset()
    remove.reset()
    setNotice(null)
    setPanel(next)
  }
  const errors = errorsOf(action.error)

  return (
    <section aria-labelledby="super-admins-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 id="super-admins-heading" className="text-xl font-semibold tracking-tight">
            Super-admins
          </h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            They sign in here and manage every tenant. They aren’t users of any tenant: a tenant’s own Admins manage those.
          </p>
        </div>
        {panel?.kind !== 'create' && (
          <Button size="sm" disabled={busy} onClick={() => show({ kind: 'create' })}>
            <Plus aria-hidden />
            Add super-admin
          </Button>
        )}
      </div>

      {notice && (
        <p role="status" className="text-sm">
          {notice}
        </p>
      )}

      {panel?.kind === 'create' && (
        <CreateForm
          errors={errors}
          pending={action.isPending}
          onCancel={() => show(null)}
          onSubmit={(credentials) =>
            action.mutate({
              run: () => createSuperAdmin(credentials),
              done: `Added ${credentials.userName}. Share the password with them securely.`,
            })
          }
        />
      )}
      {panel?.kind === 'password' && (
        <PasswordForm
          key={panel.admin.id}
          admin={panel.admin}
          self={panel.admin.userName === self}
          errors={errors}
          pending={action.isPending}
          onCancel={() => show(null)}
          onSubmit={(password) =>
            action.mutate({
              run: () => setSuperAdminPassword(panel.admin.id, password),
              done: `Password for ${panel.admin.userName} changed. Their sessions and access tokens ended.`,
            })
          }
        />
      )}

      {/* A form shows its own; a reset has none. */}
      {!panel && action.isError && (
        <p role="alert" className="text-sm text-destructive">
          {reasonOf(action.error)}
        </p>
      )}
      {remove.isError && (
        <p role="alert" className="text-sm text-destructive">
          {reasonOf(remove.error)}
        </p>
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading super-admins…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load super-admins. Check that the server is running, then reload.
        </p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>User name</TableHead>
              <TableHead>Added</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((admin) => {
              const you = admin.userName === self
              return (
                <TableRow key={admin.id}>
                  <TableCell className="font-medium">
                    {admin.userName}
                    {you && <span className="ml-1 font-normal text-muted-foreground">(you)</span>}
                    {admin.external && (
                      <Badge variant="secondary" className="ml-2" title="Signs in with single sign-on: no password, no access tokens">
                        SSO
                      </Badge>
                    )}
                    {admin.twoFactor && (
                      <Badge variant="secondary" className="ml-2" title="Signs in with a code of an authenticator app too">
                        2FA
                      </Badge>
                    )}
                    {admin.mustSetUpTwoFactor && (
                      <Badge
                        variant="outline"
                        className="ml-2"
                        title="Their two-factor sign-in was left behind when the registry moved: they set it up again with a recovery code"
                      >
                        2FA to set up again
                      </Badge>
                    )}
                  </TableCell>
                  <TableCell className="text-xs tabular-nums">
                    <time dateTime={admin.createdAt}>{formatDateTime(admin.createdAt)}</time>
                  </TableCell>
                  <TableCell className="text-right">
                    <div className="flex justify-end gap-2">
                      {/* Their identity provider signs them in: they have no password here. */}
                      {!admin.external && (
                        <Button
                          variant="outline"
                          size="xs"
                          disabled={busy}
                          aria-label={`Set password for ${admin.userName}`}
                          onClick={() => show({ kind: 'password', admin })}
                        >
                          Set password
                        </Button>
                      )}
                      {/* Their way back in after losing their app and recovery codes; one's own is turned off with a code. */}
                      {(admin.twoFactor || admin.mustSetUpTwoFactor) && !you && (
                        <Button
                          variant="outline"
                          size="xs"
                          disabled={busy}
                          aria-label={`Reset two-factor sign-in of ${admin.userName}`}
                          onClick={() => {
                            const question = `Reset the two-factor sign-in of “${admin.userName}”? Their password alone signs them in until they set it up again, and their recovery codes stop working.`
                            if (!window.confirm(question)) return
                            show(null)
                            action.mutate({
                              run: () => resetSuperAdminTwoFactor(admin.id),
                              done: `Two-factor sign-in of ${admin.userName} reset.`,
                            })
                          }}
                        >
                          Reset 2FA
                        </Button>
                      )}
                      <Button
                        variant="outline"
                        size="xs"
                        // The last one can't be removed: nobody could sign in here.
                        disabled={busy || data.length === 1}
                        aria-label={`Remove ${admin.userName}`}
                        onClick={() => {
                          const question = you
                            ? 'Remove yourself? You are signed out, and can’t sign in here again.'
                            : `Remove “${admin.userName}”? Their sessions and access tokens end now.`
                          if (!window.confirm(question)) return
                          show(null)
                          remove.mutate(admin)
                        }}
                      >
                        Remove
                      </Button>
                    </div>
                  </TableCell>
                </TableRow>
              )
            })}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

function CreateForm({
  errors,
  pending,
  onSubmit,
  onCancel,
}: {
  errors: FieldErrors
  pending: boolean
  onSubmit: (credentials: { userName: string; password: string }) => void
  onCancel: () => void
}) {
  const [credentials, setCredentials] = useState({ userName: '', password: '' })
  const [missing, setMissing] = useState<FieldErrors>({})
  const shown = { ...errors, ...missing }
  return (
    <ConsoleForm
      label="Add super-admin"
      submit="Add super-admin"
      pending={pending}
      pendingLabel="Adding…"
      error={shown.form}
      onSubmit={() => {
        const next = checkCredentials(credentials)
        setMissing(next)
        if (Object.keys(next).length === 0) onSubmit({ ...credentials, userName: credentials.userName.trim() })
      }}
      onCancel={onCancel}
    >
      <CredentialsFields
        {...credentials}
        autoFocus
        errors={shown}
        onChange={(changes) => setCredentials((current) => ({ ...current, ...changes }))}
      />
    </ConsoleForm>
  )
}

function PasswordForm({
  admin,
  self,
  errors,
  pending,
  onSubmit,
  onCancel,
}: {
  admin: SuperAdmin
  self: boolean
  errors: FieldErrors
  pending: boolean
  onSubmit: (password: string) => void
  onCancel: () => void
}) {
  const [password, setPassword] = useState('')
  const [short, setShort] = useState(false)
  return (
    <ConsoleForm
      label={`Set password for ${admin.userName}`}
      submit="Set password"
      pending={pending}
      pendingLabel="Saving…"
      error={errors.form}
      onSubmit={() => {
        setShort(password.length < minPasswordLength)
        if (password.length >= minPasswordLength) onSubmit(password)
      }}
      onCancel={onCancel}
    >
      <TextField
        label={`New password for ${admin.userName}`}
        type="password"
        value={password}
        onChange={(e) => setPassword(e.target.value)}
        autoComplete="new-password"
        autoFocus
        hint={`At least ${minPasswordLength} characters. ${self ? 'You sign in again, and your' : 'They are signed out everywhere, and their'} access tokens end.`}
        error={short ? `Use at least ${minPasswordLength} characters.` : errors.password}
      />
    </ConsoleForm>
  )
}
