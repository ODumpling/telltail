import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { selectClass } from '@/components/alert-channels'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  ApiError,
  assistantSettingsQuery,
  assistantStatusQuery,
  saveAssistantSettings,
  type AssistantProvider,
  type AssistantSettings,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

/** Settings › Assistant (Admins): the language model endpoint, and whether the assistant and data sharing are on. */
export function AssistantSettingsPage() {
  const { data, isPending, isError, refetch } = useQuery(assistantSettingsQuery)
  // Bumped to start the form again from the latest settings (after someone else saved them).
  const [generation, setGeneration] = useState(0)
  const mounted = useMounted()
  const reload = async () => {
    await refetch()
    if (mounted()) setGeneration((g) => g + 1)
  }

  return (
    <section aria-labelledby="assistant-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="assistant-heading" className="text-lg font-semibold tracking-tight">
          Assistant
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          A language model that writes queries from plain-language questions and explains query errors, events and
          traces. Off until you turn it on; event and trace data is only sent with data sharing on, after redaction.
        </p>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading assistant settings…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load assistant settings. Check that the server is running, then reload.
        </p>
      ) : (
        <AssistantForm key={generation} settings={data} onReload={() => void reload()} />
      )}
    </section>
  )
}

function AssistantForm({ settings, onReload }: { settings: AssistantSettings; onReload: () => void }) {
  const queryClient = useQueryClient()
  const id = useId()
  const [provider, setProvider] = useState<AssistantProvider>(settings.provider)
  const [baseUrl, setBaseUrl] = useState(settings.baseUrl ?? '')
  const [model, setModel] = useState(settings.model ?? '')
  const [apiKey, setApiKey] = useState('')
  const [removeKey, setRemoveKey] = useState(false)
  const [enabled, setEnabled] = useState(settings.enabled)
  const [dataSharing, setDataSharing] = useState(settings.dataSharing)
  // The version this edit started from: a save over someone else's newer one is refused (409), not mixed with it.
  const [version, setVersion] = useState(settings.version)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [conflict, setConflict] = useState(false)
  const mounted = useMounted()
  const anthropic = provider === 'anthropic'

  const save = useMutation({
    mutationFn: saveAssistantSettings,
    onSuccess: (saved) => {
      if (mounted()) {
        setErrors({})
        setApiKey('')
        setRemoveKey(false)
        setVersion(saved.version)
      }
      queryClient.setQueryData(assistantSettingsQuery.queryKey, saved)
      void queryClient.invalidateQueries({ queryKey: assistantStatusQuery.queryKey, exact: true })
    },
    onError: (error) => {
      if (!mounted()) return
      if (error instanceof ApiError && error.status === 409) {
        setErrors({})
        setConflict(true)
        return
      }
      const fieldErrors = error instanceof ApiError ? error.errors : {}
      setErrors(
        Object.keys(fieldErrors).length > 0
          ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
          : { form: (error instanceof ApiError && error.title) || 'Couldn’t save. Try again.' },
      )
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    save.mutate({
      provider,
      baseUrl: baseUrl.trim(),
      model: model.trim(),
      // Left out: the saved key stays. Empty: it is removed.
      apiKey: removeKey ? '' : apiKey.trim() || undefined,
      enabled,
      dataSharing,
      version,
    })
  }

  const changed = () => save.reset()
  const describedBy = (name: string, hint = true) =>
    [hint && `${id}-${name}-hint`, errors[name] && `${id}-${name}-error`].filter(Boolean).join(' ') || undefined
  const error = (name: string) =>
    errors[name] && (
      <p id={`${id}-${name}-error`} className="text-sm text-destructive">
        {errors[name]}
      </p>
    )

  return (
    <form aria-label="Assistant" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-provider`}>Provider</Label>
        <select
          id={`${id}-provider`}
          value={provider}
          onChange={(e) => {
            setProvider(e.target.value as AssistantProvider)
            changed()
          }}
          className={`${selectClass} w-72`}
          aria-describedby={describedBy('provider')}
        >
          <option value="openai-compatible">Chat completions (OpenAI-compatible)</option>
          <option value="anthropic">Anthropic</option>
        </select>
        <p id={`${id}-provider-hint`} className="text-sm text-muted-foreground">
          {anthropic
            ? 'The Anthropic Messages API.'
            : 'The chat completions API most self-hosted model servers offer (vLLM, llama.cpp, Ollama, LM Studio, ...).'}
        </p>
        {error('provider')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-baseUrl`}>Base URL</Label>
        <Input
          id={`${id}-baseUrl`}
          type="url"
          value={baseUrl}
          onChange={(e) => {
            setBaseUrl(e.target.value)
            changed()
          }}
          placeholder={anthropic ? settings.defaultAnthropicBaseUrl : 'http://models:8000/v1'}
          spellCheck={false}
          aria-invalid={!!errors.baseUrl}
          aria-describedby={describedBy('baseUrl')}
        />
        <p id={`${id}-baseUrl-hint`} className="text-sm text-muted-foreground">
          {anthropic
            ? `Empty: ${settings.defaultAnthropicBaseUrl}. Requests go to <base URL>/v1/messages.`
            : 'Up to and including the version. Requests go to <base URL>/chat/completions.'}
        </p>
        {error('baseUrl')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-model`}>Model</Label>
        <Input
          id={`${id}-model`}
          value={model}
          onChange={(e) => {
            setModel(e.target.value)
            changed()
          }}
          placeholder={anthropic ? settings.defaultAnthropicModel : 'The model name the server serves'}
          spellCheck={false}
          aria-invalid={!!errors.model}
          aria-describedby={describedBy('model', anthropic)}
        />
        {anthropic && (
          <p id={`${id}-model-hint`} className="text-sm text-muted-foreground">
            Empty: {settings.defaultAnthropicModel}.
          </p>
        )}
        {error('model')}
      </div>

      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-apiKey`}>API key</Label>
        <Input
          id={`${id}-apiKey`}
          type="password"
          autoComplete="off"
          value={apiKey}
          disabled={removeKey}
          onChange={(e) => {
            setApiKey(e.target.value)
            changed()
          }}
          placeholder={settings.hasApiKey ? 'Saved; type a new one to replace it' : anthropic ? 'Required' : 'Optional'}
          aria-invalid={!!errors.apiKey}
          aria-describedby={describedBy('apiKey')}
        />
        <p id={`${id}-apiKey-hint`} className="text-sm text-muted-foreground">
          Write-only: never shown again. Changing the provider or the URL’s address needs it entered again.
        </p>
        {settings.hasApiKey && (
          <label className="flex items-center gap-2 text-sm">
            <input
              type="checkbox"
              checked={removeKey}
              onChange={(e) => {
                setRemoveKey(e.target.checked)
                changed()
              }}
              className="size-4"
            />
            Remove the saved key
          </label>
        )}
        {error('apiKey')}
      </div>

      <fieldset className="flex flex-col gap-2">
        <legend className="text-sm leading-none font-medium">Use</legend>
        <label className="mt-2 flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={enabled}
            onChange={(e) => {
              setEnabled(e.target.checked)
              changed()
            }}
            className="size-4"
          />
          Turn on the assistant
        </label>
        <p className="text-sm text-muted-foreground">
          Shows Ask in the query box and Explain this error to everyone who can search. Sends questions, queries and
          property names, never stored data.
        </p>
        {error('enabled')}
        <label className="flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={dataSharing}
            onChange={(e) => {
              setDataSharing(e.target.checked)
              changed()
            }}
            className="size-4"
          />
          Share event and trace data
        </label>
        <p className="text-sm text-muted-foreground">
          Shows Explain on events and traces, which sends that event or trace, with the default redaction rules
          applied, to this endpoint. Check the redaction rules first.
        </p>
        {error('dataSharing')}
      </fieldset>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      {conflict && (
        <div role="alert" className="flex flex-wrap items-center gap-3 text-sm text-destructive">
          <p>Someone else saved these settings since you opened them, so yours weren’t saved. Reload to see theirs, then make your changes again.</p>
          <Button type="button" variant="outline" size="sm" onClick={onReload}>
            Reload
          </Button>
        </div>
      )}

      <div className="flex items-center gap-3">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        {save.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved.
          </p>
        )}
      </div>
    </form>
  )
}
