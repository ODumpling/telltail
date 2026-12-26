import { useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useBlocker, useNavigate } from '@tanstack/react-router'
import { Check, Copy, ShieldCheck } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { ConsoleForm, TextField } from '@/components/console-forms'
import {
  authStateQuery,
  disableTwoFactor,
  enableTwoFactor,
  newRecoveryCodes,
  startTwoFactorSetup,
  superAdminsQuery,
  type TwoFactorSetup,
} from '@/lib/api'
import { consoleHome } from '@/lib/auth'
import { errorsOf } from '@/lib/console'
import { useMounted } from '@/lib/use-mounted'

type Panel =
  | { kind: 'setup'; setup: TwoFactorSetup }
  | { kind: 'codes'; codes: string[] }
  | { kind: 'recovery' }
  | { kind: 'disable' }

/**
 * The console › Two-factor sign-in: the signed-in super-admin's authenticator app and recovery codes. Where it is
 * required and not set up yet, the only page they can open.
 */
export function TwoFactorPage() {
  const { data: auth } = useQuery(authStateQuery)
  const console = auth?.console
  const user = console?.user
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const mounted = useMounted()
  const [panel, setPanel] = useState<Panel | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  // Whether they were made to set it up (as soon as the state says so, which may come after the first render): once the
  // codes are seen, the console opens.
  const [required, setRequired] = useState(false)
  if (user?.twoFactorSetupRequired && !required) setRequired(true)
  // Whether the recovery codes shown were saved, as they say: then the page may be left without asking.
  const saved = useRef(false)

  // One request at a time: no form opens or closes meanwhile. The state says what is set up now.
  const refresh = () =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: authStateQuery.queryKey }),
      queryClient.invalidateQueries({ queryKey: superAdminsQuery.queryKey }),
    ])
  const action = useMutation({
    // `issues`: answers with new recovery codes, which the old ones make way for.
    mutationFn: ({ run }: { run: () => Promise<Panel | null>; done?: string; issues?: boolean }) => run(),
    onSuccess: (next, { done }) => {
      if (!mounted()) return
      if (next?.kind === 'codes') saved.current = false
      setPanel(next)
      setNotice(done ?? null)
    },
    onSettled: refresh,
  })
  const show = (next: Panel | null) => {
    action.reset()
    setNotice(null)
    setPanel(next)
  }
  const errors = errorsOf(action.error)

  // New recovery codes are shown once, on this page: leaving it while they are on their way would lose them (and the old
  // ones are used up by then), and leaving it (or closing the tab) while they are shown asks first.
  const issuing = action.isPending && action.variables?.issues === true
  useBlocker({
    shouldBlockFn: () =>
      issuing ||
      (panel?.kind === 'codes' &&
        !saved.current &&
        !window.confirm('Leave without your new recovery codes? They won’t be shown again, and the ones before them no longer work.')),
    enableBeforeUnload: () => issuing || panel?.kind === 'codes',
  })

  if (!user) return null
  const heading = (
    <div>
      <h1 id="two-factor-heading" className="text-xl font-semibold tracking-tight">
        Two-factor sign-in
      </h1>
      <p className="mt-1 max-w-prose text-sm text-muted-foreground">
        After your password, the console asks for a code from an authenticator app on your phone, so a password alone
        doesn’t get in.
      </p>
    </div>
  )
  if (user.external) {
    return (
      <section aria-labelledby="two-factor-heading" className="flex flex-col gap-4">
        {heading}
        <p className="text-sm">You sign in with single sign-on: your identity provider asks for your second factor.</p>
      </section>
    )
  }

  const startSetup = () =>
    action.mutate({ run: async () => ({ kind: 'setup', setup: await startTwoFactorSetup() }) })

  return (
    <section aria-labelledby="two-factor-heading" className="flex flex-col gap-4">
      {heading}

      {user.twoFactorSetupRequired && panel?.kind !== 'codes' && (
        <p role="note" className="max-w-prose rounded-md border border-amber-500/40 bg-amber-500/10 p-3 text-sm">
          {console.requireTwoFactor
            ? 'Two-factor sign-in is required here. Set it up to go on to the console.'
            : 'Your two-factor sign-in was reset when the console’s registry moved. Set it up again to go on to the console.'}
        </p>
      )}
      {notice && (
        <p role="status" className="text-sm">
          {notice}
        </p>
      )}

      {panel?.kind === 'codes' ? (
        <RecoveryCodesNotice
          codes={panel.codes}
          onDone={() => {
            saved.current = true
            show(null)
            if (required) void navigate({ to: consoleHome })
          }}
        />
      ) : panel?.kind === 'setup' ? (
        <SetupForm
          key={panel.setup.setupToken}
          setup={panel.setup}
          replacing={user.twoFactor === true}
          errors={errors}
          pending={action.isPending}
          onCancel={() => show(null)}
          onSubmit={(request) =>
            action.mutate({
              run: async () => ({ kind: 'codes', codes: (await enableTwoFactor({ setupToken: panel.setup.setupToken, ...request })).recoveryCodes }),
              issues: true,
            })
          }
        />
      ) : panel?.kind === 'recovery' ? (
        <CodeForm
          label="New recovery codes"
          submit="Make new codes"
          hint="The codes you have now stop working."
          errors={errors}
          pending={action.isPending}
          onCancel={() => show(null)}
          onSubmit={(code) =>
            action.mutate({ run: async () => ({ kind: 'codes', codes: (await newRecoveryCodes(code)).recoveryCodes }), issues: true })
          }
        />
      ) : panel?.kind === 'disable' ? (
        <CodeForm
          label="Turn off two-factor sign-in"
          submit="Turn off"
          destructive
          hint="Your password alone signs you in again. Your recovery codes stop working."
          errors={errors}
          pending={action.isPending}
          onCancel={() => show(null)}
          onSubmit={(code) =>
            action.mutate({
              run: async () => {
                await disableTwoFactor(code)
                return null
              },
              done: 'Two-factor sign-in is off.',
            })
          }
        />
      ) : user.twoFactor ? (
        <div className="flex flex-col gap-3">
          <p className="flex items-center gap-2 text-sm">
            <ShieldCheck aria-hidden className="size-4 text-emerald-600" />
            On: you sign in with a code from your authenticator app.
          </p>
          <div className="flex flex-wrap gap-2">
            <Button variant="outline" size="sm" disabled={action.isPending} onClick={startSetup}>
              Use another app
            </Button>
            <Button variant="outline" size="sm" disabled={action.isPending} onClick={() => show({ kind: 'recovery' })}>
              New recovery codes
            </Button>
            {/* Where it is required it can only be replaced. */}
            {!console.requireTwoFactor && (
              <Button variant="outline" size="sm" disabled={action.isPending} onClick={() => show({ kind: 'disable' })}>
                Turn off
              </Button>
            )}
          </div>
          {errors.form && (
            <p role="alert" className="text-sm text-destructive">
              {errors.form}
            </p>
          )}
        </div>
      ) : (
        <div className="flex flex-col gap-3">
          <p className="text-sm">Off: your password alone signs you in.</p>
          <div>
            <Button size="sm" disabled={action.isPending} onClick={startSetup}>
              {action.isPending ? 'Starting…' : 'Set up two-factor sign-in'}
            </Button>
          </div>
          {errors.form && (
            <p role="alert" className="text-sm text-destructive">
              {errors.form}
            </p>
          )}
        </div>
      )}
    </section>
  )
}

/** Scan (or type in) the new key, and confirm it with the code the app shows; replacing an app takes a code of the old one too. */
function SetupForm({
  setup,
  replacing,
  errors,
  pending,
  onSubmit,
  onCancel,
}: {
  setup: TwoFactorSetup
  replacing: boolean
  errors: Record<string, string>
  pending: boolean
  onSubmit: (request: { code: string; currentCode?: string }) => void
  onCancel: () => void
}) {
  const [code, setCode] = useState('')
  const [currentCode, setCurrentCode] = useState('')
  return (
    <ConsoleForm
      label={replacing ? 'Use another authenticator app' : 'Set up two-factor sign-in'}
      submit="Turn on"
      pending={pending}
      pendingLabel="Checking…"
      error={errors.form ?? errors.setupToken}
      onSubmit={() => onSubmit({ code: code.trim(), currentCode: replacing ? currentCode.trim() : undefined })}
      onCancel={onCancel}
    >
      <p className="text-sm">
        1. Scan this with an authenticator app (any that reads a QR code), or type the key into it.
      </p>
      <img
        src={`data:image/svg+xml;utf8,${encodeURIComponent(setup.qrCode)}`}
        alt="QR code of the key"
        className="size-48 rounded-md border bg-white p-2"
      />
      <p className="text-sm">
        Key:{' '}
        <code data-testid="two-factor-key" className="rounded bg-muted px-1.5 py-0.5 font-mono text-sm break-all select-all">
          {setup.key}
        </code>
      </p>
      <TextField
        label="2. The code the app shows"
        value={code}
        onChange={(e) => setCode(e.target.value)}
        inputMode="numeric"
        autoComplete="one-time-code"
        autoFocus
        error={errors.code}
      />
      {replacing && (
        <TextField
          label="A code of the app it replaces, or a recovery code"
          value={currentCode}
          onChange={(e) => setCurrentCode(e.target.value)}
          autoComplete="off"
          error={errors.currentCode}
        />
      )}
    </ConsoleForm>
  )
}

/** Asks for a code of their app (or a recovery code) before a change to their second factor. */
function CodeForm({
  label,
  submit,
  hint,
  destructive,
  errors,
  pending,
  onSubmit,
  onCancel,
}: {
  label: string
  submit: string
  hint: string
  destructive?: boolean
  errors: Record<string, string>
  pending: boolean
  onSubmit: (code: string) => void
  onCancel: () => void
}) {
  const [code, setCode] = useState('')
  return (
    <ConsoleForm
      label={label}
      submit={submit}
      pending={pending}
      pendingLabel="Checking…"
      destructive={destructive}
      error={errors.form}
      onSubmit={() => onSubmit(code.trim())}
      onCancel={onCancel}
    >
      <TextField
        label="Code from your app, or a recovery code"
        value={code}
        onChange={(e) => setCode(e.target.value)}
        autoComplete="one-time-code"
        autoFocus
        hint={hint}
        error={errors.code}
      />
    </ConsoleForm>
  )
}

/** The recovery codes, this once. */
function RecoveryCodesNotice({ codes, onDone }: { codes: string[]; onDone: () => void }) {
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')
  const mounted = useMounted()
  const text = codes.join('\n')
  return (
    <div role="status" className="flex max-w-xl flex-col gap-3 rounded-md border border-primary/40 bg-primary/5 p-4">
      <p className="text-sm">
        Two-factor sign-in is on. Keep these recovery codes somewhere safe, apart from your password: each signs you in
        once if you lose your phone. They won’t be shown again.
      </p>
      <ul data-testid="recovery-codes" className="grid grid-cols-2 gap-1 font-mono text-sm select-all">
        {codes.map((code) => (
          <li key={code}>{code}</li>
        ))}
      </ul>
      <div className="flex flex-wrap gap-2">
        <Button
          variant="outline"
          size="sm"
          onClick={() => {
            // The clipboard API is missing on plain-HTTP origins other than localhost.
            if (!navigator.clipboard) return setCopy('failed')
            navigator.clipboard.writeText(text).then(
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
        <Button size="sm" onClick={onDone}>
          I’ve saved them
        </Button>
      </div>
      {copy === 'failed' && <p className="text-sm text-destructive">Couldn’t copy. Select the codes and copy them manually.</p>}
    </div>
  )
}
