import { useId, useState } from 'react'
import { useNavigate } from '@tanstack/react-router'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { isTraceId } from '@/lib/api'

/** Opens a trace by id (the trace list comes later). */
export function TracesPage() {
  const navigate = useNavigate()
  const [draft, setDraft] = useState('')
  const [invalid, setInvalid] = useState(false)
  const errorId = useId()

  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold tracking-tight">Traces</h1>
      <p className="mt-1 text-sm text-muted-foreground">Open a trace by its id to see its spans as a waterfall.</p>
      <form
        className="mt-4 flex max-w-xl flex-col gap-2"
        onSubmit={(e) => {
          e.preventDefault()
          const traceId = draft.trim()
          if (!isTraceId(traceId)) return setInvalid(true)
          void navigate({ to: '/traces/$traceId', params: { traceId: traceId.toLowerCase() } })
        }}
      >
        <div className="flex gap-2">
          <Input
            aria-label="Trace ID"
            className="font-mono"
            placeholder="4bf92f3577b34da6a3ce929d0e0e4736"
            value={draft}
            onChange={(e) => {
              setDraft(e.target.value)
              setInvalid(false)
            }}
            spellCheck={false}
            autoComplete="off"
            aria-invalid={invalid || undefined}
            aria-describedby={invalid ? errorId : undefined}
          />
          <Button type="submit">Open</Button>
        </div>
        {invalid && (
          <p id={errorId} role="alert" className="text-sm text-destructive">
            A trace id is 32 hexadecimal digits.
          </p>
        )}
      </form>
    </div>
  )
}
