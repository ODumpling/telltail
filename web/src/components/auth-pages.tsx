import { useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  AuthError,
  authStateQuery,
  consoleLogin,
  consoleTwoFactorLogin,
  consoleSsoHref,
  login,
  oidcLoginHref,
  samlLoginHref,
  setup,
  windowsLoginHref,
  type AuthUser,
  type ConsoleState,
  type ConsoleChallenge,
  type ConsoleUser,
  type Credentials,
} from '@/lib/api'
import { browser, consoleHome, consoleTwoFactorPath, isConsolePath, signedOut } from '@/lib/auth'
import { useMounted } from '@/lib/use-mounted'

const minPasswordLength = 12

/** After setup or login: forget data fetched while signed out, record the user, go on. */
function useSignedIn(redirect?: string) {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  return (user: AuthUser) => {
    signedOut.set(false)
    queryClient.clear()
    queryClient.setQueryData(authStateQuery.queryKey, { enabled: true, setupRequired: false, user })
    void navigate({ href: redirect ?? '/events', replace: true })
  }
}

const ssoErrors = {
  denied: 'Your account can’t sign in to TellTail. Ask an admin for access.',
  failed: 'Single sign-on didn’t complete. Try again.',
  busy: 'Too many sign-ins from your network. Try again in a minute.',
  windows:
    'Your browser didn’t sign in with Windows. It works from a computer on the domain, with TellTail in the browser’s intranet sites.',
  ntlm: 'Windows sign-in needs Kerberos, but your browser used NTLM. Open TellTail by its host name, not an IP address, or ask an admin.',
}

export function LoginPage() {
  const { data: auth } = useQuery(authStateQuery)
  return auth?.console ? <ConsoleLogin console={auth.console} /> : <UserLogin />
}

const consoleSsoErrors = {
  ...ssoErrors,
  denied: 'You aren’t in a super-admin group at your identity provider. Ask a super-admin for access.',
}

/**
 * Sign-in to the super-admins' console: accounts of its own, with a password, or with the console's own single sign-on
 * when it is set up (never a tenant's).
 */
function ConsoleLogin({ console }: { console: ConsoleState }) {
  const { redirect, error: ssoError } = useSearch({ from: '/login' })
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const mounted = useMounted()
  const target = redirect && isConsolePath(redirect) ? redirect : consoleHome
  const sso = console.sso ?? []
  // After the right password of one with two-factor sign-in: what goes back with their code.
  const [challenge, setChallenge] = useState<ConsoleChallenge | null>(null)
  const [ranOut, setRanOut] = useState<string | null>(null)
  const signedIn = (user: ConsoleUser) => {
    queryClient.clear()
    queryClient.setQueryData(authStateQuery.queryKey, {
      enabled: true,
      setupRequired: false,
      user: null,
      console: { ...console, user, noSuperAdmins: false },
    })
    // Where it is required and not set up yet, that comes first: nothing else works until then.
    void navigate({ href: user.twoFactorSetupRequired ? consoleTwoFactorPath : target, replace: true })
  }
  const mutation = useMutation({
    mutationFn: consoleLogin,
    onSuccess: (result) => {
      if (!('challenge' in result)) return signedIn(result)
      if (!mounted()) return
      // The new code step starts clean: not with the error that ended the last one.
      code.reset()
      setRanOut(null)
      setChallenge(result)
    },
  })
  const code = useMutation({
    mutationFn: consoleTwoFactorLogin,
    onSuccess: signedIn,
    onError: (error) => {
      // Ran out, or the password changed meanwhile: the password again.
      if (!(error instanceof AuthError) || !error.errors.challenge || !mounted()) return
      setChallenge(null)
      setRanOut(error.errors.challenge.join(' '))
    },
  })
  const formError =
    mutation.error instanceof AuthError ? mutation.error.message : mutation.error ? 'Could not reach the server.' : null
  if (challenge) {
    const codeError =
      code.error instanceof AuthError ? code.error.message : code.error ? 'Could not reach the server.' : null
    return (
      <AuthCard
        title="Two-factor sign-in"
        description={
          challenge.recoveryCodeOnly
            ? 'Your authenticator app was reset when the console’s registry moved. Enter one of your recovery codes, then set the app up again.'
            : 'Enter the code your authenticator app shows for TellTail.'
        }
      >
        <CodeForm
          recoveryCodeOnly={challenge.recoveryCodeOnly === true}
          pending={code.isPending}
          error={codeError}
          onSubmit={(typed) => code.mutate({ challenge: challenge.challenge, code: typed })}
          onBack={() => {
            code.reset()
            mutation.reset()
            setChallenge(null)
          }}
        />
      </AuthCard>
    )
  }

  return (
    <AuthCard title="Super-admin sign in" description={`Manage the tenants of ${console.baseDomain}.`}>
      {console.noSuperAdmins && (
        <p role="note" className="rounded-md border p-3 text-sm">
          There is no super-admin yet. Add the first one on the server, with{' '}
          <code className="font-mono">TellTail.Server tenants super-admin add &lt;name&gt;</code>.
        </p>
      )}
      {sso.length > 0 && (
        <>
          {sso.map((provider) => (
            <Button key={provider.loginUrl} asChild variant="outline">
              <a href={consoleSsoHref(provider, target)}>Sign in with {provider.displayName}</a>
            </Button>
          ))}
          <div className="flex items-center gap-3 text-xs text-muted-foreground">
            <span className="h-px flex-1 bg-border" />
            or use your super-admin password
            <span className="h-px flex-1 bg-border" />
          </div>
        </>
      )}
      <CredentialsForm
        label="Sign in"
        submitLabel="Sign in"
        autoFocus={sso.length === 0}
        pending={mutation.isPending}
        error={formError ?? ranOut ?? (ssoError ? consoleSsoErrors[ssoError] : null)}
        onSubmit={(credentials) => mutation.mutate(credentials)}
      />
    </AuthCard>
  )
}

function UserLogin() {
  const { redirect, error: ssoError } = useSearch({ from: '/login' })
  const { data: auth } = useQuery(authStateQuery)
  const onSignedIn = useSignedIn(redirect)
  const mutation = useMutation({ mutationFn: login, onSuccess: onSignedIn })
  const formError =
    mutation.error instanceof AuthError ? mutation.error.message : mutation.error ? 'Could not reach the server.' : null

  // With autoSignIn, Windows sign-in starts on its own: once, and not after a failed attempt (which comes back with an
  // error) or signing out, so it can never loop.
  const autoStarted = useRef(false)
  const autoSignIn = Boolean(auth?.windows?.autoSignIn) && !ssoError && !signedOut.get()
  useEffect(() => {
    if (!autoSignIn || autoStarted.current) return
    autoStarted.current = true
    browser.assign(windowsLoginHref(redirect))
  }, [autoSignIn, redirect])

  // Directory (LDAP) accounts use the same form: the server checks a user name with the directory unless it is a
  // local user's.
  const description = auth?.ldap
    ? `Use your TellTail or ${auth.ldap.displayName} account.`
    : 'Sign in to TellTail.'

  // Single sign-on buttons (OIDC, SAML, Windows) come first; with any, the password form doesn't take the focus.
  const sso: { href: string; displayName: string; onClick?: () => void }[] = []
  if (auth?.oidc) sso.push({ href: oidcLoginHref(redirect), displayName: auth.oidc.displayName })
  if (auth?.saml) sso.push({ href: samlLoginHref(redirect), displayName: auth.saml.displayName })
  if (auth?.windows) {
    // Choosing it is signing in again: the login page may start it on its own from now on.
    sso.push({ href: windowsLoginHref(redirect), displayName: auth.windows.displayName, onClick: () => signedOut.set(false) })
  }

  return (
    <AuthCard title="Sign in" description={description}>
      {sso.length > 0 && (
        <>
          {sso.map((provider) => (
            <Button key={provider.href} asChild variant="outline">
              <a href={provider.href} onClick={provider.onClick}>
                Sign in with {provider.displayName}
              </a>
            </Button>
          ))}
          <div className="flex items-center gap-3 text-xs text-muted-foreground">
            <span className="h-px flex-1 bg-border" />
            {auth?.ldap ? 'or use your user name and password' : 'or use your TellTail password'}
            <span className="h-px flex-1 bg-border" />
          </div>
        </>
      )}
      <CredentialsForm
        label="Sign in"
        submitLabel="Sign in"
        autoFocus={sso.length === 0}
        pending={mutation.isPending}
        error={formError ?? (ssoError ? ssoErrors[ssoError] : null)}
        onSubmit={(credentials) => mutation.mutate(credentials)}
      />
    </AuthCard>
  )
}

export function SetupPage() {
  const mounted = useMounted()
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
      // Left the page meanwhile: don't pull the user back to sign-in.
      if (mounted()) void navigate({ to: '/login', replace: true })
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
  autoFocus = true,
  pending,
  error,
  onSubmit,
}: {
  label: string
  submitLabel: string
  confirmPassword?: boolean
  autoFocus?: boolean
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
          // New accounts only: an existing longer name must still sign in.
          maxLength={confirmPassword ? 256 : undefined}
          autoFocus={autoFocus}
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

/** The second step of a sign-in with two factors: a code of the authenticator app, or a recovery code. */
function CodeForm({
  recoveryCodeOnly,
  pending,
  error,
  onSubmit,
  onBack,
}: {
  recoveryCodeOnly: boolean
  pending: boolean
  error: string | null
  onSubmit: (code: string) => void
  onBack: () => void
}) {
  const id = useId()
  const [code, setCode] = useState('')
  return (
    <form
      aria-label="Two-factor code"
      className="flex flex-col gap-4"
      noValidate
      onSubmit={(event: FormEvent) => {
        event.preventDefault()
        onSubmit(code.trim())
      }}
    >
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-code`}>{recoveryCodeOnly ? 'Recovery code' : 'Code'}</Label>
        <Input
          id={`${id}-code`}
          autoComplete="one-time-code"
          autoCapitalize="off"
          spellCheck={false}
          autoFocus
          required
          value={code}
          onChange={(e) => setCode(e.target.value)}
          aria-describedby={`${id}-hint`}
        />
        <p id={`${id}-hint`} className="text-xs text-muted-foreground">
          {recoveryCodeOnly ? 'As it was shown: xxxx-xxxx-xxxx-xxxx.' : '6 digits. Lost your phone? Enter one of your recovery codes instead.'}
        </p>
      </div>
      {error && (
        <p role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
      <Button type="submit" disabled={pending || !code.trim()}>
        {pending ? 'Please wait…' : 'Verify'}
      </Button>
      <Button type="button" variant="ghost" disabled={pending} onClick={onBack}>
        Back
      </Button>
    </form>
  )
}
