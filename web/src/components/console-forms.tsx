import { useId, type ComponentProps, type FormEvent, type ReactNode } from 'react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import type { Credentials } from '@/lib/api'
import { minPasswordLength, type FieldErrors } from '@/lib/console'

/**
 * A form of the console. Its page sends the request and shows no other form until that is answered, so an answer never
 * finds its form gone.
 */
export function ConsoleForm({
  label,
  submit,
  pending,
  pendingLabel,
  error,
  destructive = false,
  onSubmit,
  onCancel,
  children,
}: {
  label: string
  submit: string
  pending: boolean
  pendingLabel: string
  error?: string
  destructive?: boolean
  onSubmit: () => void
  onCancel: () => void
  children: ReactNode
}) {
  return (
    <form
      aria-label={label}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
      onSubmit={(event: FormEvent) => {
        event.preventDefault()
        if (!pending) onSubmit()
      }}
    >
      <h2 className="font-medium">{label}</h2>
      {children}
      {error && (
        <p role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
      <div className="flex gap-2">
        <Button type="submit" variant={destructive ? 'destructive' : 'default'} disabled={pending}>
          {pending ? pendingLabel : submit}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={pending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

/** A labelled text input with a hint, or what is wrong with it. `suffix` is shown after it. */
export function TextField({
  label,
  hint,
  error,
  suffix,
  ...input
}: Omit<ComponentProps<'input'>, 'id'> & { label: string; hint?: ReactNode; error?: string; suffix?: string }) {
  const id = useId()
  return (
    <div className="flex flex-col gap-2">
      <Label htmlFor={id}>{label}</Label>
      <div className="flex items-center gap-1">
        <Input {...input} id={id} aria-invalid={!!error} aria-describedby={error || hint ? `${id}-note` : undefined} />
        {suffix && <span className="text-sm whitespace-nowrap text-muted-foreground">{suffix}</span>}
      </div>
      {error ? (
        <p id={`${id}-note`} className="text-sm text-destructive">
          {error}
        </p>
      ) : (
        hint && (
          <p id={`${id}-note`} className="text-sm text-muted-foreground">
            {hint}
          </p>
        )
      )}
    </div>
  )
}

/** The user name and password of an account someone else will use. */
export function CredentialsFields({
  userNameLabel = 'User name',
  userName,
  password,
  errors,
  autoFocus,
  onChange,
}: Credentials & {
  userNameLabel?: string
  errors: FieldErrors
  autoFocus?: boolean
  onChange: (changes: Partial<Credentials>) => void
}) {
  return (
    <>
      <TextField
        label={userNameLabel}
        value={userName}
        onChange={(e) => onChange({ userName: e.target.value })}
        maxLength={256}
        autoComplete="off"
        autoFocus={autoFocus}
        error={errors.userName}
      />
      <TextField
        label="Password"
        type="password"
        value={password}
        onChange={(e) => onChange({ password: e.target.value })}
        autoComplete="new-password"
        hint={`At least ${minPasswordLength} characters. Share it with them securely.`}
        error={errors.password}
      />
    </>
  )
}
