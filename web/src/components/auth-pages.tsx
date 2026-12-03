import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  AuthError,
  authStateQuery,
  login,
  oidcLoginHref,
  setup,
  type AuthUser,
  type Credentials,
  type SetupCredentials,
} from '@/lib/api'

const minPasswordLength = 12

/** After setup or login: forget data fetched while signed out, record the user, go on. */
function useSignedIn(redirect?: string) {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  return (user: AuthUser) => {
    queryClient.clear()
    queryClient.setQueryData(authStateQuery.queryKey, { enabled: true, setupRequired: false, user })
    void navigate({ href: redirect ?? '/events', replace: true })
  }
}

const ssoErrors = {
  denied: 'Your account can’t sign in to TellTail. Ask an admin for access.',
  failed: 'Single sign-on didn’t complete. Try again.',
}

export function LoginPage() {
  const { redirect, error: ssoError } = useSearch({ from: '/login' })
  const { data: auth } = useQuery(authStateQuery)
  const onSignedIn = useSignedIn(redirect)
  const mutation = useMutation({ mutationFn: login, onSuccess: onSignedIn })
  const formError =
    mutation.error instanceof AuthError ? mutation.error.message : mutation.error ? 'Could not reach the server.' : null

  return (
    <AuthCard title="Sign in" description="Sign in to TellTail.">
      {auth?.oidc && (
        <>
          <Button asChild variant="outline">
            <a href={oidcLoginHref(redirect)}>Sign in with {auth.oidc.displayName}</a>
          </Button>
          <div className="flex items-center gap-3 text-xs text-muted-foreground">
            <span className="h-px flex-1 bg-border" />
            or use your TellTail password
            <span className="h-px flex-1 bg-border" />
          </div>
        </>
      )}
      <CredentialsForm
        label="Sign in"
        submitLabel="Sign in"
        autoFocus={!auth?.oidc}
        pending={mutation.isPending}
        error={formError ?? (ssoError ? ssoErrors[ssoError] : null)}
        onSubmit={(credentials) => mutation.mutate(credentials)}
      />
    </AuthCard>
  )
}

export function SetupPage() {
  const onSignedIn = useSignedIn()
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const mutation = useMutation({
    mutationFn: setup,
    onSuccess: onSignedIn,
    // Someone (e.g. another tab) finished setup first: sign in instead.
    onError: async (error) => {
      if (!(error instanceof AuthError) || error.status !== 409) return
      await queryClient.fetchQuery({ ...authStateQuery, staleTime: 0 }).catch(() => undefined)
      void navigate({ to: '/login', replace: true })
    },
  })
  const serverErrors = mutation.error instanceof AuthError ? mutation.error.errors : {}
  const fieldErrors = Object.values(serverErrors).flat()
  const error =
    fieldErrors.length > 0
      ? fieldErrors.join(' ')
      : mutation.error instanceof AuthError
        ? mutation.error.message
        : mutation.error
          ? 'Could not reach the server.'
          : null

  return (
    <AuthCard title="Welcome to TellTail" description="Create the admin account. You can only do this once.">
      <CredentialsForm
        label="Create admin account"
        submitLabel="Create admin"
        confirmPassword
        setupToken
        pending={mutation.isPending}
        error={error}
        onSubmit={(credentials) => mutation.mutate(credentials as SetupCredentials)}
      />
    </AuthCard>
  )
}

function AuthCard({ title, description, children }: { title: string; description: string; children: ReactNode }) {
  return (
    <main className="flex min-h-svh items-center justify-center p-4">
      <div className="flex w-full max-w-sm flex-col gap-6 rounded-lg border bg-card p-6 text-card-foreground shadow-sm">
        <div className="flex flex-col gap-1">
          <div className="mb-2 flex items-center gap-2">
            <img src="/favicon.svg" alt="" className="size-6" />
            <span className="font-semibold tracking-tight">TellTail</span>
          </div>
          <h1 className="text-xl font-semibold tracking-tight">{title}</h1>
          <p className="text-sm text-muted-foreground">{description}</p>
        </div>
        {window.isSecureContext === false && (
          <p role="note" className="rounded-md border border-amber-500/40 bg-amber-500/10 p-3 text-sm">
            This connection isn’t encrypted: your password is sent as plain text. Use HTTPS to reach TellTail.
          </p>
        )}
        {children}
      </div>
    </main>
  )
}

function CredentialsForm({
  label,
  submitLabel,
  confirmPassword = false,
  setupToken: withToken = false,
  autoFocus = true,
  pending,
  error,
  onSubmit,
}: {
  label: string
  submitLabel: string
  confirmPassword?: boolean
  /** Ask for the setup token too (first-run setup). */
  setupToken?: boolean
  autoFocus?: boolean
  pending: boolean
  error: string | null
  onSubmit: (credentials: Credentials | SetupCredentials) => void
}) {
  const id = useId()
  const [token, setToken] = useState('')
  const [userName, setUserName] = useState('')
  const [password, setPassword] = useState('')
  const [confirm, setConfirm] = useState('')
  const [localError, setLocalError] = useState<string | null>(null)

  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (confirmPassword && password.length < minPasswordLength) {
      setLocalError(`Use at least ${minPasswordLength} characters for the password.`)
    } else if (confirmPassword && password !== confirm) {
      setLocalError('The passwords do not match.')
    } else {
      setLocalError(null)
      onSubmit({ userName: userName.trim(), password, ...(withToken ? { setupToken: token.trim() } : {}) })
    }
  }

  const message = localError ?? error
  return (
    <form aria-label={label} className="flex flex-col gap-4" onSubmit={submit} noValidate>
      {withToken && (
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-token`}>Setup token</Label>
          <Input
            id={`${id}-token`}
            autoComplete="off"
            spellCheck={false}
            autoFocus={autoFocus}
            required
            value={token}
            onChange={(e) => setToken(e.target.value)}
          />
          <p className="text-xs text-muted-foreground">
            Printed in the server log at startup: look for “Setup token”.
          </p>
        </div>
      )}
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-user`}>User name</Label>
        <Input
          id={`${id}-user`}
          autoComplete="username"
          autoFocus={autoFocus && !withToken}
          required
          value={userName}
          onChange={(e) => setUserName(e.target.value)}
        />
      </div>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-password`}>Password</Label>
        <Input
          id={`${id}-password`}
          type="password"
          autoComplete={confirmPassword ? 'new-password' : 'current-password'}
          required
          value={password}
          onChange={(e) => setPassword(e.target.value)}
        />
        {confirmPassword && (
          <p className="text-xs text-muted-foreground">At least {minPasswordLength} characters.</p>
        )}
      </div>
      {confirmPassword && (
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-confirm`}>Confirm password</Label>
          <Input
            id={`${id}-confirm`}
            type="password"
            autoComplete="new-password"
            required
            value={confirm}
            onChange={(e) => setConfirm(e.target.value)}
          />
        </div>
      )}
      {message && (
        <p role="alert" className="text-sm text-destructive">
          {message}
        </p>
      )}
      <Button type="submit" disabled={pending || !userName.trim() || !password || (withToken && !token.trim())}>
        {pending ? 'Please wait…' : submitLabel}
      </Button>
    </form>
  )
}
