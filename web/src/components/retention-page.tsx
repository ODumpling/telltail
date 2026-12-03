import { useId, useState, type FormEvent } from 'react'
import { useIsMutating, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Play } from 'lucide-react'
import { RetentionRunSummary } from '@/components/retention-run'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { ApiError, retentionQuery, runRetention, saveRetention, storageQuery, type Retention } from '@/lib/api'

const maxDays = 36_500

const saveKey = ['retention', 'save']

export function RetentionPage() {
  const { data, isPending, isError } = useQuery(retentionQuery)

  return (
    <section aria-labelledby="retention-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="retention-heading" className="text-lg font-semibold tracking-tight">
          Retention
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Data older than this is deleted. Disk space is freed a whole segment at a time, once its newest event is past
          the limit, so some older events stay a little longer. Retention runs every hour.
        </p>
      </div>

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading retention settings…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load retention settings. Check that the server is running, then reload.
        </p>
      ) : (
        <>
          <RetentionForm retention={data} />
          <LastRun retention={data} />
        </>
      )}
    </section>
  )
}

/** Text field value → days, `null` (keep forever) or an error message. */
function parseDays(text: string): number | null | string {
  const trimmed = text.trim()
  if (trimmed === '') return null
  const days = Number(trimmed)
  return Number.isInteger(days) && days >= 1 && days <= maxDays
    ? days
    : `Enter a whole number of days from 1 to ${maxDays.toLocaleString()}, or leave it empty.`
}

function RetentionForm({ retention }: { retention: Retention }) {
  const queryClient = useQueryClient()
  const id = useId()
  const [events, setEvents] = useState(retention.eventsDays?.toString() ?? '')
  const [spans, setSpans] = useState(retention.spansDays?.toString() ?? '')
  const [audit, setAudit] = useState(retention.auditDays?.toString() ?? '')
  const [errors, setErrors] = useState<Record<string, string>>({})

  const save = useMutation({
    mutationKey: saveKey,
    mutationFn: saveRetention,
    onSuccess: (saved) => queryClient.setQueryData(retentionQuery.queryKey, saved),
    onError: (error) => {
      const fieldErrors = error instanceof ApiError ? error.errors : {}
      setErrors(
        Object.keys(fieldErrors).length > 0
          ? Object.fromEntries(Object.entries(fieldErrors).map(([field, messages]) => [field, messages.join(' ')]))
          : { form: 'Couldn’t save. Try again.' },
      )
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const eventsDays = parseDays(events)
    const spansDays = parseDays(spans)
    const auditDays = parseDays(audit)
    const next: Record<string, string> = {}
    if (typeof eventsDays === 'string') next.eventsDays = eventsDays
    if (typeof spansDays === 'string') next.spansDays = spansDays
    if (typeof auditDays === 'string') next.auditDays = auditDays
    setErrors(next)
    if (typeof eventsDays === 'string' || typeof spansDays === 'string' || typeof auditDays === 'string') return
    save.mutate({ eventsDays, spansDays, auditDays })
  }

  const field = (name: 'eventsDays' | 'spansDays' | 'auditDays', label: string, value: string, set: (v: string) => void, hint: string) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      <div className="flex items-center gap-2">
        <Input
          id={`${id}-${name}`}
          inputMode="numeric"
          value={value}
          onChange={(e) => {
            set(e.target.value)
            save.reset()
          }}
          placeholder="Keep forever"
          className="w-40 tabular-nums"
          aria-invalid={!!errors[name]}
          aria-describedby={`${id}-${name}-hint${errors[name] ? ` ${id}-${name}-error` : ''}`}
        />
        <span className="text-sm text-muted-foreground">days</span>
      </div>
      <p id={`${id}-${name}-hint`} className="text-sm text-muted-foreground">
        {hint}
      </p>
      {errors[name] && (
        <p id={`${id}-${name}-error`} className="text-sm text-destructive">
          {errors[name]}
        </p>
      )}
    </div>
  )

  return (
    <form aria-label="Retention" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      {field('eventsDays', 'Events', events, setEvents, 'Log events, by their timestamp. Leave empty to keep everything.')}
      {field('spansDays', 'Spans', spans, setSpans, 'Trace spans.')}
      {field('auditDays', 'Audit log', audit, setAudit, 'Sign-ins and changes to users, API keys and settings. Default 365.')}

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex items-center gap-3">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        {save.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved. The next run applies it.
          </p>
        )}
      </div>
    </form>
  )
}

function LastRun({ retention }: { retention: Retention }) {
  const queryClient = useQueryClient()
  // A run during a save could still apply the old, possibly shorter, limit.
  const saving = useIsMutating({ mutationKey: saveKey }) > 0
  const run = useMutation({
    mutationFn: runRetention,
    onSuccess: (lastRun) => {
      queryClient.setQueryData(retentionQuery.queryKey, { ...retention, lastRun })
      void queryClient.invalidateQueries({ queryKey: storageQuery.queryKey })
    },
  })

  return (
    <div className="flex max-w-xl flex-col gap-2">
      <div className="flex items-center justify-between gap-4">
        <h3 className="text-base font-semibold tracking-tight">Last run</h3>
        <Button variant="outline" size="sm" onClick={() => run.mutate()} disabled={run.isPending || saving}>
          <Play aria-hidden />
          {run.isPending ? 'Running…' : 'Run now'}
        </Button>
      </div>
      <RetentionRunSummary run={retention.lastRun} />
      {run.isError && (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t start a run. Try again.
        </p>
      )}
    </div>
  )
}
