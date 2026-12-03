import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { AuthError, authStateQuery, login, setup, type AuthUser, type Credentials } from '@/lib/api'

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

export function LoginPage() {
  const { redirect } = useSearch({ from: '/login' })
  const onSignedIn = useSignedIn(redirect)
  const mutation = useMutation({ mutationFn: login, onSuccess: onSignedIn })

  return (
    <AuthCard title="Sign in" description="Sign in to TellTail.">
      <CredentialsForm
        label="Sign in"
        submitLabel="Sign in"
        pending={mutation.isPending}
        error={mutation.error instanceof AuthError ? mutation.error.message : mutation.error ? 'Could not reach the server.' : null}
        onSubmit={(credentials) => mutation.mutate(credentials)}
      />
    </AuthCard>
  )
}

export function SetupPage() {
  const onSignedIn = useSignedIn()
  const mutation = useMutation({ mutationFn: setup, onSuccess: onSignedIn })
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
        pending={mutation.isPending}
        error={error}
        onSubmit={(credentials) => mutation.mutate(credentials)}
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
        {children}
      </div>
    </main>
  )
}

function CredentialsForm({
  label,
  submitLabel,
  confirmPassword = false,
  pending,
  error,
  onSubmit,
}: {
  label: string
  submitLabel: string
  confirmPassword?: boolean
  pending: boolean
  error: string | null
  onSubmit: (credentials: Credentials) => void
}) {
  const id = useId()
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
      onSubmit({ userName: userName.trim(), password })
    }
  }

  const message = localError ?? error
  return (
    <form aria-label={label} className="flex flex-col gap-4" onSubmit={submit} noValidate>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-user`}>User name</Label>
        <Input
          id={`${id}-user`}
          autoComplete="username"
          autoFocus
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
      <Button type="submit" disabled={pending || !userName.trim() || !password}>
        {pending ? 'Please wait…' : submitLabel}
      </Button>
    </form>
  )
}
