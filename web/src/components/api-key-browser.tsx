import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Check, Copy } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Textarea } from '@/components/ui/textarea'
import { apiKeysQuery, errorsFrom, saveApiKeyBrowserAccess, type ApiKey, type BrowserAccess } from '@/lib/api'
import { draftOf, isBrowserAccess, parseBrowserDraft, type BrowserDraft } from '@/lib/browser-access'
import { browserSnippet } from '@/lib/browser-snippet'
import { useMounted } from '@/lib/use-mounted'

/** Allowed origins and rate limits of a public key, for the create form and the settings editor. */
export function BrowserFields({
  draft,
  onChange,
  errors,
}: {
  draft: BrowserDraft
  onChange: (draft: BrowserDraft) => void
  errors: Record<string, string>
}) {
  const id = useId()
  const fieldError = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {errors[field]}
      </p>
    ) : null

  return (
    <>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-origins`}>Allowed origins</Label>
        <Textarea
          id={`${id}-origins`}
          value={draft.origins}
          onChange={(e) => onChange({ ...draft, origins: e.target.value })}
          placeholder={'https://shop.example.com\nhttps://*.example.com'}
          rows={3}
          className="font-mono"
          aria-invalid={!!errors.allowedOrigins}
          aria-describedby={errors.allowedOrigins ? `${id}-allowedOrigins-error` : `${id}-origins-hint`}
        />
        <p id={`${id}-origins-hint`} className="text-sm text-muted-foreground">
          One per line: the pages that may use the key, as <code className="font-mono">scheme://host[:port]</code>.{' '}
          <code className="font-mono">https://*.example.com</code> allows any subdomain of a
          domain you own all of (not a shared host such as <code className="font-mono">github.io</code>).
        </p>
        {fieldError('allowedOrigins')}
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-rpm`}>Requests per minute</Label>
          <Input
            id={`${id}-rpm`}
            inputMode="numeric"
            value={draft.requestsPerMinute}
            onChange={(e) => onChange({ ...draft, requestsPerMinute: e.target.value })}
            placeholder="Server default"
            aria-invalid={!!errors.requestsPerMinute}
            aria-describedby={errors.requestsPerMinute ? `${id}-requestsPerMinute-error` : `${id}-rpm-hint`}
          />
          <p id={`${id}-rpm-hint`} className="text-sm text-muted-foreground">
            From all visitors together.
          </p>
          {fieldError('requestsPerMinute')}
        </div>
        <div className="flex flex-col gap-2">
          <Label htmlFor={`${id}-client-rpm`}>Per visitor per minute</Label>
          <Input
            id={`${id}-client-rpm`}
            inputMode="numeric"
            value={draft.clientRequestsPerMinute}
            onChange={(e) => onChange({ ...draft, clientRequestsPerMinute: e.target.value })}
            placeholder="Server default"
            aria-invalid={!!errors.clientRequestsPerMinute}
            aria-describedby={
              errors.clientRequestsPerMinute ? `${id}-clientRequestsPerMinute-error` : `${id}-client-rpm-hint`
            }
          />
          <p id={`${id}-client-rpm-hint`} className="text-sm text-muted-foreground">
            From one client address.
          </p>
          {fieldError('clientRequestsPerMinute')}
        </div>
      </div>
    </>
  )
}

/** The OpenTelemetry web SDK setup for a public key, with a copy button. */
export function BrowserSnippet({ token }: { token: string | null }) {
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')
  const mounted = useMounted()
  const snippet = browserSnippet(window.location.origin, token)
  return (
    <div className="flex flex-col gap-2">
      <div className="flex items-center justify-between gap-2">
        <p className="text-sm font-medium">Browser setup (OpenTelemetry)</p>
        <Button
          type="button"
          variant="outline"
          size="xs"
          onClick={() => {
            if (!navigator.clipboard) return setCopy('failed')
            navigator.clipboard.writeText(snippet).then(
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
          {copy === 'copied' ? 'Copied snippet' : 'Copy snippet'}
        </Button>
      </div>
      <pre
        data-testid="browser-snippet"
        className="max-h-80 overflow-auto rounded bg-muted p-3 font-mono text-xs whitespace-pre"
      >
        {snippet}
      </pre>
      <p className="text-sm text-muted-foreground">
        {token
          ? 'The key is public by design: anyone who loads the page can see it.'
          : 'Replace tt_... with the key’s token.'}{' '}
        Set the server address to the one pages reach TellTail at.
      </p>
      {copy === 'failed' && <p className="text-sm text-destructive">Couldn’t copy. Select the snippet and copy it.</p>}
    </div>
  )
}

/** A public key's settings editor and snippet, shown under its row. */
export function BrowserSettings({ apiKey, onClose }: { apiKey: ApiKey; onClose: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [draft, setDraft] = useState(() => draftOf(apiKey))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const save = useMutation({
    mutationFn: (access: BrowserAccess) => saveApiKeyBrowserAccess(apiKey.id, access),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey })
      onClose()
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t save. Try again.'))
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const parsed = parseBrowserDraft(draft)
    if (!isBrowserAccess(parsed)) return setErrors(parsed)
    setErrors({})
    save.mutate(parsed)
  }

  return (
    <div className="flex flex-col gap-6 py-2">
      <form
        aria-label={`Browser settings for ${apiKey.title}`}
        onSubmit={submit}
        noValidate
        className="flex max-w-xl flex-col gap-4"
      >
        <BrowserFields draft={draft} onChange={setDraft} errors={errors} />
        {errors.form && (
          <p role="alert" className="text-sm text-destructive">
            {errors.form}
          </p>
        )}
        <div className="flex gap-2">
          <Button type="submit" size="sm" disabled={save.isPending}>
            {save.isPending ? 'Saving…' : 'Save'}
          </Button>
          <Button type="button" size="sm" variant="ghost" onClick={onClose} disabled={save.isPending}>
            Cancel
          </Button>
        </div>
      </form>
      <BrowserSnippet token={null} />
    </div>
  )
}
