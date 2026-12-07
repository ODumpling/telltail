import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { Sparkles, X } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import {
  askAssistant,
  assistantErrorMessage,
  assistantStatusQuery,
  explainQueryError,
  explainWithAssistant,
  type AssistantTarget,
} from '@/lib/api'

/** Whether the assistant is on (and, with `needsData`, whether data sharing is too); false while loading. */
function useAssistant(needsData = false): boolean {
  const { data } = useQuery(assistantStatusQuery)
  return Boolean(data?.enabled && (!needsData || data.dataSharing))
}

/** The query box's Ask button: opens {@link AskPanel}. Hidden while the assistant is off. */
export function AskButton({ open, onToggle, controls }: { open: boolean; onToggle: () => void; controls: string }) {
  if (!useAssistant()) return null
  return (
    <Button type="button" variant="outline" aria-expanded={open} aria-controls={controls} onClick={onToggle} title="Describe what you’re looking for, and the assistant writes the query">
      <Sparkles aria-hidden />
      Ask
    </Button>
  )
}

/**
 * Turns a question into a query: the proposed query (checked by the server's parser) is shown with its explanation, to
 * use or discard. Using it only puts it in the query box; it runs when the user runs it.
 */
export function AskPanel({
  id,
  target,
  current,
  onUse,
  onClose,
}: {
  id: string
  target: AssistantTarget
  /** The query in the box, sent for context. */
  current: string
  onUse: (query: string) => void
  onClose: () => void
}) {
  const inputId = useId()
  const [question, setQuestion] = useState('')
  const ask = useMutation({ mutationFn: (text: string) => askAssistant(text, target, current) })

  function submit(event: FormEvent) {
    event.preventDefault()
    const text = question.trim()
    if (text) ask.mutate(text)
  }

  return (
    <section id={id} aria-label="Ask the assistant" className="flex flex-col gap-2 rounded-md border p-3 text-sm">
      <form onSubmit={submit} className="flex flex-col gap-2">
        <div className="flex items-center justify-between gap-2">
          <label htmlFor={inputId} className="font-medium">
            Describe what you’re looking for
          </label>
          <Button type="button" variant="ghost" size="icon-sm" aria-label="Close the assistant" onClick={onClose}>
            <X aria-hidden />
          </Button>
        </div>
        <div className="flex gap-2">
          <Input
            id={inputId}
            autoFocus
            value={question}
            maxLength={2000}
            onChange={(e) => {
              setQuestion(e.target.value)
              ask.reset()
            }}
            placeholder={target === 'spans' ? 'Slow checkout requests that failed' : 'Errors from checkout in the last hour, counted by service'}
          />
          <Button type="submit" disabled={!question.trim() || ask.isPending}>
            Write query
          </Button>
        </div>
        <p className="text-xs text-muted-foreground">
          Your question, the query in the box and property names (not their values) are sent to the assistant’s model endpoint.
        </p>
      </form>
      {ask.isPending && (
        <p role="status" className="text-muted-foreground">
          Writing a query…
        </p>
      )}
      {ask.isError && (
        <p role="alert" className="text-destructive">
          {assistantErrorMessage(ask.error)}
        </p>
      )}
      {ask.data && (
        <div className="flex flex-col gap-2" aria-label="Proposed query" role="group">
          <pre className="overflow-x-auto rounded-md bg-muted/50 p-2 font-mono text-xs whitespace-pre-wrap" data-testid="proposed-query">
            {ask.data.query}
          </pre>
          {ask.data.explanation && <p className="text-muted-foreground">{ask.data.explanation}</p>}
          <p className="text-xs text-muted-foreground">Check it before you run it: it goes in the query box, and runs when you press Enter or Apply.</p>
          <div className="flex gap-2">
            <Button type="button" size="sm" onClick={() => onUse(ask.data.query)}>
              Use this query
            </Button>
            <Button type="button" size="sm" variant="outline" onClick={() => ask.reset()}>
              Discard
            </Button>
          </div>
        </div>
      )}
    </section>
  )
}

/** "Explain this error" under a query the server couldn't parse: sends the query (the server adds its own error). */
export function ExplainQueryError({ query, target }: { query: string; target: AssistantTarget }) {
  const explain = useMutation({ mutationFn: () => explainQueryError(query, target) })
  if (!useAssistant()) return null
  return (
    <div className="flex flex-col gap-1 text-sm">
      {!explain.data && (
        <Button type="button" variant="outline" size="sm" className="self-start" disabled={explain.isPending} onClick={() => explain.mutate()}>
          <Sparkles aria-hidden />
          {explain.isPending ? 'Explaining…' : 'Explain this error'}
        </Button>
      )}
      {explain.isError && (
        <p role="alert" className="text-destructive">
          {assistantErrorMessage(explain.error)}
        </p>
      )}
      {explain.data && (
        <p role="status" className="rounded-md border p-2 whitespace-pre-wrap">
          {explain.data}
        </p>
      )}
    </div>
  )
}

/**
 * Explain for an event's details or a trace's page: sends it, redacted, to the assistant's model endpoint and shows the
 * answer. Hidden unless the assistant is on and an Admin turned on data sharing.
 */
export function ExplainWithAssistant({ subject }: { subject: { eventId: string } | { traceId: string } }) {
  const explain = useMutation({ mutationFn: () => explainWithAssistant(subject) })
  if (!useAssistant(true)) return null
  const what = 'eventId' in subject ? 'event' : 'trace'
  return (
    <section aria-label={`Explain this ${what}`} className="mt-3 flex flex-col gap-2 text-sm">
      {!explain.data && (
        <div className="flex flex-wrap items-center gap-2">
          <Button type="button" variant="outline" size="sm" disabled={explain.isPending} onClick={() => explain.mutate()}>
            <Sparkles aria-hidden />
            {explain.isPending ? 'Explaining…' : `Explain this ${what}`}
          </Button>
          <span className="text-xs text-muted-foreground">
            Sends this {what}, with redaction applied, to the assistant’s model endpoint.
          </span>
        </div>
      )}
      {explain.isError && (
        <p role="alert" className="text-destructive">
          {assistantErrorMessage(explain.error)}
        </p>
      )}
      {explain.data && (
        <div className="rounded-md border p-3">
          <p className="mb-1 text-xs font-medium text-muted-foreground">Assistant’s explanation (generated, may be wrong)</p>
          <p className="whitespace-pre-wrap">{explain.data}</p>
        </div>
      )}
    </section>
  )
}
