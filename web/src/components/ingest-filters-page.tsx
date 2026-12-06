import { useId, useRef, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, Trash2 } from 'lucide-react'
import { QueryEditor } from '@/components/query-editor'
import { Button } from '@/components/ui/button'
import { Label } from '@/components/ui/label'
import {
  apiKeysQuery,
  errorsFrom,
  ingestFiltersQuery,
  saveApiKeyIngestFilters,
  saveIngestFilters,
  type ApiKey,
  type IngestFilter,
  type IngestFilterMode,
} from '@/lib/api'

const globalScope = 'global'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

export function IngestFiltersPage() {
  const id = useId()
  const filters = useQuery(ingestFiltersQuery)
  const keys = useQuery(apiKeysQuery)
  const [scope, setScope] = useState(globalScope)
  const activeKeys = (keys.data ?? []).filter((k) => !k.revokedAt)
  const key = activeKeys.find((k) => String(k.id) === scope)

  return (
    <section aria-labelledby="ingest-filters-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="ingest-filters-heading" className="text-lg font-semibold tracking-tight">
          Ingest filters
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Filters drop noisy events as they arrive, before they are stored, written like a search on the Events page.
          Events that match a <strong>Drop</strong> filter are dropped; with any <strong>Keep</strong> filters, only events
          that match one of them are kept. They run after the minimum level and before redaction. Spans are not filtered.
        </p>
      </div>

      <div className="flex max-w-2xl flex-col gap-2">
        <Label htmlFor={`${id}-scope`}>Filters for</Label>
        <select id={`${id}-scope`} value={scope} onChange={(e) => setScope(e.target.value)} className={selectClass}>
          <option value={globalScope}>All ingest (global filters)</option>
          {activeKeys.map((k) => (
            <option key={k.id} value={String(k.id)}>
              API key: {k.title}
            </option>
          ))}
        </select>
        <p className="text-sm text-muted-foreground">
          {key
            ? 'Filters for events sent with this key, tested after the global filters: an event is stored only if both keep it.'
            : 'Applied to every event: every format, with or without a key, including the syslog and GELF listeners.'}
        </p>
      </div>

      {filters.isPending ? (
        <p className="text-sm text-muted-foreground">Loading ingest filters…</p>
      ) : filters.isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load ingest filters. Check that the server is running, then reload.
        </p>
      ) : key ? (
        <FiltersForm key={`key-${key.id}`} filters={key.ingestFilters} apiKey={key} />
      ) : (
        <FiltersForm key={globalScope} filters={filters.data.filters} />
      )}
    </section>
  )
}

/** A filter being edited; `id` keeps each row's editor while rows are added and removed. */
type Row = IngestFilter & { id: number }

function FiltersForm({ filters: saved, apiKey }: { filters: IngestFilter[]; apiKey?: ApiKey }) {
  const id = useId()
  const queryClient = useQueryClient()
  const nextId = useRef(saved.length)
  const [rows, setRows] = useState<Row[]>(() => saved.map((f, i) => ({ ...f, id: i })))
  const [errors, setErrors] = useState<Record<string, string>>({})

  const save = useMutation({
    mutationFn: async (next: IngestFilter[]) => {
      if (apiKey) {
        await saveApiKeyIngestFilters(apiKey.id, next)
        await queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey })
      } else {
        queryClient.setQueryData(ingestFiltersQuery.queryKey, await saveIngestFilters(next))
      }
    },
    onSuccess: () => setErrors({}),
    onError: (error) => setErrors(errorsFrom(error, 'Couldn’t save. Try again.')),
  })

  function update(next: Row[]) {
    setRows(next)
    save.reset()
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    const next = rows.map(({ filter, mode }) => ({ filter: filter.trim(), mode }))
    const local: Record<string, string> = {}
    next.forEach((f, i) => {
      if (!f.filter) local[`filters[${i}]`] = 'Enter a filter.'
    })
    setErrors(local)
    if (Object.keys(local).length === 0) save.mutate(next)
  }

  return (
    <form aria-label="Ingest filters" onSubmit={submit} noValidate className="flex max-w-2xl flex-col gap-4 rounded-md border p-4">
      {rows.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          {apiKey ? 'No filters of its own: only the global filters apply.' : 'No filters: every event is stored.'}
        </p>
      ) : (
        <ul className="flex flex-col gap-2">
          {rows.map((row, i) => {
            const error = errors[`filters[${i}]`]
            return (
              <li key={row.id} className="flex flex-col gap-1">
                <div className="flex items-center gap-2">
                  <div className="min-w-0 flex-1">
                    {/* The editor takes its label once: a row that moves gets a new one, seeded with its text. */}
                    <QueryEditor
                      key={i}
                      label={`Filter ${i + 1}`}
                      value={row.filter}
                      onChange={(filter) => update(rows.map((r) => (r.id === row.id ? { ...r, filter } : r)))}
                      onSubmit={() => undefined}
                      error={null}
                      placeholder="RequestPath = '/health'"
                      describedBy={error ? `${id}-filter-${row.id}-error` : undefined}
                    />
                  </div>
                  <select
                    aria-label={`Mode ${i + 1}`}
                    value={row.mode}
                    onChange={(e) =>
                      update(rows.map((r) => (r.id === row.id ? { ...r, mode: e.target.value as IngestFilterMode } : r)))
                    }
                    className={selectClass}
                  >
                    <option value="drop">Drop</option>
                    <option value="keep">Keep</option>
                  </select>
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon"
                    aria-label={`Remove filter ${i + 1}`}
                    onClick={() => update(rows.filter((r) => r.id !== row.id))}
                  >
                    <Trash2 aria-hidden />
                  </Button>
                </div>
                {error && (
                  <p id={`${id}-filter-${row.id}-error`} className="text-sm text-destructive">
                    {error}
                  </p>
                )}
              </li>
            )
          })}
        </ul>
      )}

      <div className="flex flex-wrap gap-2">
        <Button
          type="button"
          variant="outline"
          size="sm"
          onClick={() => update([...rows, { id: nextId.current++, filter: '', mode: 'drop' }])}
        >
          <Plus aria-hidden />
          Add filter
        </Button>
      </div>

      {(errors.form ?? errors.filters) && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form ?? errors.filters}
        </p>
      )}

      <div className="flex items-center gap-3">
        <Button type="submit" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        {save.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved. New events use these filters; stored events are not changed.
          </p>
        )}
      </div>
    </form>
  )
}
