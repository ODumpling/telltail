import { useId, useRef, useState, type FormEvent, type RefObject } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { Download, Trash2, Upload } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  ApiError,
  deleteLookupTable,
  errorsFrom,
  lookupTableCsvUrl,
  lookupTableQuery,
  lookupTablesQuery,
  uploadLookupTable,
  type LookupTable,
  type LookupTableUse,
} from '@/lib/api'
import { formatBytes, formatCount, formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** The server's limits (`LookupTables`). */
const maxBytes = 10 * 1024 * 1024
const namePattern = /^[a-z0-9][a-z0-9_-]{0,63}$/

/** `Global pipeline, processor 2` or `API key Edge, processor 1`. */
function usedByLabel(use: LookupTableUse) {
  return `${use.keyId === null ? 'Global pipeline' : `API key ${use.keyTitle ?? `#${use.keyId}`}`}, processor ${use.index + 1}`
}

export function LookupTablesPage() {
  const tables = useQuery(lookupTablesQuery)
  const [replacing, setReplacing] = useState<string>()
  const uploadRef = useRef<HTMLInputElement>(null)

  return (
    <section aria-labelledby="lookup-tables-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="lookup-tables-heading" className="text-lg font-semibold tracking-tight">
          Lookup tables
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          CSV files that the lookup processor of a{' '}
          <Link to="/settings/pipelines" className="underline underline-offset-2">
            parsing pipeline
          </Link>{' '}
          matches events against: the row whose key column equals a field’s value has its other columns copied into the
          event. The first row names the columns. When a key is in several rows, the first one is used. Changes reach
          every node within seconds; events already stored keep what they were given.
        </p>
      </div>

      <UploadForm
        key={replacing ?? ''}
        tables={tables.data ?? []}
        initialName={replacing ?? ''}
        fileRef={uploadRef}
        onDone={() => setReplacing(undefined)}
      />

      {tables.isPending ? (
        <p className="text-sm text-muted-foreground">Loading lookup tables…</p>
      ) : tables.isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the lookup tables. Check that the server is running, then reload.
        </p>
      ) : tables.data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No lookup tables yet. Upload a CSV file to add one.</p>
      ) : (
        <TableList
          tables={tables.data}
          onReplace={(name) => {
            setReplacing(name)
            // After the form takes the name (it is keyed by it), go to its file input.
            setTimeout(() => uploadRef.current?.focus())
          }}
        />
      )}
    </section>
  )
}

function UploadForm({
  tables,
  initialName,
  fileRef,
  onDone,
}: {
  tables: LookupTable[]
  initialName: string
  fileRef: RefObject<HTMLInputElement | null>
  onDone: () => void
}) {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const [name, setName] = useState(initialName)
  const [file, setFile] = useState<File | null>(null)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const existing = tables.find((t) => t.name === name.trim())

  const upload = useMutation({
    mutationFn: ({ name, file }: { name: string; file: File }) => uploadLookupTable(name, file),
    onSuccess: async () => {
      if (mounted()) {
        setErrors({})
        setFile(null)
      }
      if (fileRef.current) fileRef.current.value = ''
      await queryClient.invalidateQueries({ queryKey: lookupTablesQuery.queryKey })
    },
    onError: (error) => {
      if (!mounted()) return
      const next = errorsFrom(error, 'Couldn’t upload the table. Try again.')
      // The server's errors are keyed name and file; a refusal (409, 413) comes as a title.
      setErrors(
        error instanceof ApiError && error.status === 413 ? { file: next.form ?? 'The file is too large.' } : next,
      )
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const trimmed = name.trim()
    const next: Record<string, string> = {}
    if (!namePattern.test(trimmed))
      next.name = 'Enter a name of 1–64 lower-case letters, digits, - and _, starting with a letter or digit.'
    if (!file) next.file = 'Choose a CSV file.'
    else if (file.size > maxBytes) next.file = `A lookup table can be at most ${formatBytes(maxBytes)}.`
    setErrors(next)
    if (!file || Object.keys(next).length > 0) return
    if (existing && !window.confirm(`Replace the table ${trimmed}? Pipelines that use it see the new rows at once.`)) return
    upload.mutate({ name: trimmed, file })
  }

  const describedBy = (field: string, hint?: string) =>
    [errors[field] ? `${id}-${field}-error` : null, hint ?? null].filter(Boolean).join(' ') || undefined

  return (
    <form
      aria-labelledby={`${id}-heading`}
      onSubmit={submit}
      noValidate
      className="flex max-w-xl flex-col gap-4 rounded-md border p-4"
    >
      <h3 id={`${id}-heading`} className="text-base font-semibold tracking-tight">
        {existing ? 'Replace a table' : 'Upload a table'}
      </h3>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-name`}>Name</Label>
        <Input
          id={`${id}-name`}
          value={name}
          className="font-mono"
          spellCheck={false}
          autoComplete="off"
          placeholder="teams"
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name', `${id}-name-hint`)}
          onChange={(e) => {
            setName(e.target.value)
            setErrors({})
            upload.reset()
          }}
        />
        <p id={`${id}-name-hint`} className="text-xs text-muted-foreground">
          Lower-case letters, digits, - and _. Pipelines refer to the table by it.
        </p>
        <FieldError id={`${id}-name-error`} error={errors.name} />
      </div>
      <div className="flex flex-col gap-2">
        <Label htmlFor={`${id}-file`}>CSV file</Label>
        <Input
          ref={fileRef}
          id={`${id}-file`}
          type="file"
          accept=".csv,text/csv"
          aria-invalid={!!errors.file}
          aria-describedby={describedBy('file', `${id}-file-hint`)}
          onChange={(e) => {
            setFile(e.target.files?.[0] ?? null)
            setErrors({})
            upload.reset()
          }}
        />
        <p id={`${id}-file-hint`} className="text-xs text-muted-foreground">
          UTF-8, comma-separated, with a header row. At most {formatBytes(maxBytes)}, 200,000 rows and 64 columns.
        </p>
        <FieldError id={`${id}-file-error`} error={errors.file} />
      </div>
      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      <div className="flex items-center gap-3">
        <Button type="submit" disabled={upload.isPending}>
          <Upload aria-hidden />
          {upload.isPending ? 'Uploading…' : existing ? 'Replace' : 'Upload'}
        </Button>
        {initialName && (
          <Button type="button" variant="ghost" onClick={onDone}>
            Cancel
          </Button>
        )}
        {upload.isSuccess && (
          <p role="status" className="text-sm text-muted-foreground">
            Saved {upload.data.name}: {formatCount(upload.data.rows)} {upload.data.rows === 1 ? 'row' : 'rows'}, columns{' '}
            {upload.data.columns.join(', ')}.
          </p>
        )}
      </div>
    </form>
  )
}

function TableList({ tables, onReplace }: { tables: LookupTable[]; onReplace: (name: string) => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [shown, setShown] = useState<string>()
  const [error, setError] = useState<string>()

  const remove = useMutation({
    mutationFn: deleteLookupTable,
    onSuccess: async () => {
      if (mounted()) setError(undefined)
      await queryClient.invalidateQueries({ queryKey: lookupTablesQuery.queryKey })
    },
    onError: (e) => mounted() && setError(errorsFrom(e, 'Couldn’t delete the table. Try again.').form),
  })

  return (
    <div className="flex flex-col gap-3">
      {error && (
        <p role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Name</TableHead>
            <TableHead>Columns</TableHead>
            <TableHead className="text-right">Rows</TableHead>
            <TableHead className="text-right">Size</TableHead>
            <TableHead>Updated</TableHead>
            <TableHead>Used by</TableHead>
            <TableHead>
              <span className="sr-only">Actions</span>
            </TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {tables.map((table) => (
            <TableRow key={table.name}>
              <TableCell className="font-mono">{table.name}</TableCell>
              <TableCell className="max-w-64 truncate font-mono text-xs" title={table.columns.join(', ')}>
                {table.columns.join(', ')}
              </TableCell>
              <TableCell className="text-right tabular-nums">{formatCount(table.rows)}</TableCell>
              <TableCell className="text-right tabular-nums">{formatBytes(table.bytes)}</TableCell>
              <TableCell>{formatDateTime(table.updatedAt)}</TableCell>
              <TableCell className="text-sm">
                {table.usedBy.length === 0 ? (
                  <span className="text-muted-foreground">Not used</span>
                ) : (
                  <ul>
                    {table.usedBy.map((use) => (
                      <li key={`${use.keyId}-${use.index}`}>{usedByLabel(use)}</li>
                    ))}
                  </ul>
                )}
              </TableCell>
              <TableCell>
                <div className="flex items-center justify-end gap-1">
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    aria-expanded={shown === table.name}
                    aria-label={`${shown === table.name ? 'Hide rows' : 'Show rows'} of ${table.name}`}
                    onClick={() => setShown(shown === table.name ? undefined : table.name)}
                  >
                    {shown === table.name ? 'Hide rows' : 'Show rows'}
                  </Button>
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    aria-label={`Replace ${table.name}`}
                    onClick={() => onReplace(table.name)}
                  >
                    Replace
                  </Button>
                  <Button asChild variant="ghost" size="icon">
                    <a href={lookupTableCsvUrl(table.name)} download={`${table.name}.csv`} aria-label={`Download ${table.name}`}>
                      <Download aria-hidden />
                    </a>
                  </Button>
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon"
                    aria-label={`Delete ${table.name}`}
                    disabled={remove.isPending}
                    onClick={() => {
                      if (window.confirm(`Delete the table ${table.name}? This can’t be undone.`)) remove.mutate(table.name)
                    }}
                  >
                    <Trash2 aria-hidden />
                  </Button>
                </div>
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
      {shown && <Preview name={shown} />}
    </div>
  )
}

function Preview({ name }: { name: string }) {
  const table = useQuery(lookupTableQuery(name))
  if (table.isPending) return <p className="text-sm text-muted-foreground">Loading {name}…</p>
  if (table.isError)
    return (
      <p role="alert" className="text-sm text-destructive">
        Couldn’t load {name}.
      </p>
    )
  const rows = table.data.preview ?? []
  return (
    <section aria-label={`Rows of ${name}`} className="flex flex-col gap-2 rounded-md border p-3">
      <p className="text-sm text-muted-foreground">
        {rows.length < table.data.rows
          ? `The first ${formatCount(rows.length)} of ${formatCount(table.data.rows)} rows. Download the file for all of them.`
          : `All ${formatCount(rows.length)} ${rows.length === 1 ? 'row' : 'rows'}.`}
      </p>
      <div className="overflow-x-auto">
        <Table>
          <TableHeader>
            <TableRow>
              {table.data.columns.map((column) => (
                <TableHead key={column} className="font-mono">
                  {column}
                </TableHead>
              ))}
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((row, i) => (
              <TableRow key={i}>
                {row.map((cell, j) => (
                  <TableCell key={j} className="font-mono text-xs">
                    {cell}
                  </TableCell>
                ))}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </div>
    </section>
  )
}

function FieldError({ id, error }: { id: string; error?: string }) {
  return error ? (
    <p id={id} role="alert" className="text-sm text-destructive">
      {error}
    </p>
  ) : null
}
