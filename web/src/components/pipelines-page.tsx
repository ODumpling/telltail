import { useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { ArrowDown, ArrowUp, Play, Plus, Trash2 } from 'lucide-react'
import { QueryEditor } from '@/components/query-editor'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Textarea } from '@/components/ui/textarea'
import {
  apiKeysQuery,
  errorsFrom,
  lookupTablesQuery,
  namedPatternsQuery,
  pipelineQuery,
  saveApiKeyPipeline,
  savePipeline,
  testPipeline,
  type ApiKey,
  type PipelineProcessor,
  type PipelineStep,
  type PipelineTestResult,
  type PipelineWarnings,
  type ProcessorType,
  type StepOutcome,
} from '@/lib/api'
import { useMounted } from '@/lib/use-mounted'

const globalScope = 'global'

/** The server's limits (`Pipeline.MaxGlobalProcessors`, `MaxKeyProcessors`). */
const maxGlobalProcessors = 50
const maxKeyProcessors = 20

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

const processorTypes: readonly { type: ProcessorType; label: string; help: string }[] = [
  { type: 'extract', label: 'Extract', help: 'Extracts fields with a regular expression and named patterns such as %{ip:client}.' },
  { type: 'split', label: 'Split', help: 'Splits text on a delimiter into named columns; the last column takes the rest.' },
  { type: 'json', label: 'Parse JSON', help: 'Parses the JSON object that starts at the first { of the text.' },
  { type: 'kv', label: 'Key/value', help: 'Parses key=value pairs; values may be double-quoted.' },
  { type: 'rename', label: 'Rename', help: 'Moves a field’s value to another field.' },
  { type: 'remove', label: 'Remove', help: 'Removes fields.' },
  { type: 'set', label: 'Set', help: 'Sets a field to a value, or to another field’s value.' },
  { type: 'timestamp', label: 'Timestamp', help: 'Sets @Timestamp from a field, trying each format in turn.' },
  { type: 'level', label: 'Level', help: 'Sets @Level from a field, through a mapping or common spellings.' },
  {
    type: 'geoip',
    label: 'GeoIP',
    help: 'Looks up an IP address’s country, region, city, location and network (ASN) in the server’s GeoIP databases. Private and reserved addresses are left alone.',
  },
  { type: 'useragent', label: 'User agent', help: 'Parses a User-Agent header into browser, operating system and device.' },
  {
    type: 'lookup',
    label: 'Lookup table',
    help: 'Finds the row of an uploaded lookup table whose key column matches the field, and copies its other columns into attributes.',
  },
]

/** Each type's settings, in the order they're shown. */
const settingsOf: Record<ProcessorType, readonly Setting[]> = {
  extract: ['field', 'pattern'],
  split: ['field', 'delimiter', 'columns', 'trim'],
  json: ['field', 'target'],
  kv: ['field', 'pairSeparator', 'valueSeparator', 'prefix'],
  rename: ['field', 'to'],
  remove: ['fields'],
  set: ['field', 'value'],
  timestamp: ['field', 'formats', 'timeZone'],
  level: ['field', 'mapping'],
  geoip: ['field', 'target'],
  useragent: ['field', 'target'],
  lookup: ['field', 'table', 'keyColumn', 'columns', 'prefix', 'ignoreCase'],
}

type Setting =
  | 'field'
  | 'pattern'
  | 'delimiter'
  | 'columns'
  | 'trim'
  | 'target'
  | 'pairSeparator'
  | 'valueSeparator'
  | 'prefix'
  | 'to'
  | 'fields'
  | 'value'
  | 'formats'
  | 'timeZone'
  | 'mapping'
  | 'table'
  | 'keyColumn'
  | 'ignoreCase'

type ValueKind = 'text' | 'json' | 'copy'

/** A processor being edited, its settings as typed; `id` keeps each row's editor and errors while rows move. */
type Draft = {
  id: number
  type: ProcessorType
  condition: string
  ignoreFailure: boolean
  field: string
  pattern: string
  delimiter: string
  columns: string
  trim: boolean
  target: string
  pairSeparator: string
  valueSeparator: string
  prefix: string
  to: string
  fields: string
  valueKind: ValueKind
  value: string
  formats: string
  timeZone: string
  mapping: string
  table: string
  keyColumn: string
  ignoreCase: boolean
  /**
   * A saved processor this server can't read (`type` is the type it was saved with): its stored JSON text, kept and sent
   * back untouched.
   */
  raw?: string
}

/** Errors by setting (`type`, `condition`, a setting, or `row` for the processor as a whole). */
type RowErrors = Record<string, string>

function defaultField(type: ProcessorType) {
  return type === 'level' ? '@Level' : ['extract', 'split', 'json', 'kv'].includes(type) ? '@Message' : ''
}

function newDraft(id: number, type: ProcessorType): Draft {
  return {
    id,
    type,
    condition: '',
    ignoreFailure: false,
    field: defaultField(type),
    pattern: '',
    delimiter: ',',
    columns: '',
    trim: true,
    target: '',
    pairSeparator: '',
    valueSeparator: '=',
    prefix: '',
    to: '',
    fields: '',
    valueKind: 'text',
    value: '',
    formats: 'iso8601',
    timeZone: '',
    mapping: '',
    table: '',
    keyColumn: '',
    ignoreCase: false,
  }
}

/** Stored JSON text, indented to read (only shown: what is sent back is the text as it came). */
function pretty(json: string): string {
  try {
    return JSON.stringify(JSON.parse(json), null, 2)
  } catch {
    return json
  }
}

function fromProcessor(p: PipelineProcessor, id: number): Draft {
  if (p.raw !== undefined) return { ...newDraft(id, 'extract'), type: p.type, raw: p.raw }
  const draft = newDraft(id, p.type)
  const valueKind: ValueKind = p.copyFrom !== undefined ? 'copy' : typeof p.value === 'string' || p.value === undefined ? 'text' : 'json'
  return {
    ...draft,
    condition: p.condition ?? '',
    ignoreFailure: p.ignoreFailure ?? false,
    field: p.field ?? draft.field,
    pattern: p.pattern ?? '',
    delimiter: p.delimiter ?? draft.delimiter,
    columns: (p.columns ?? []).join(', '),
    trim: p.trim ?? true,
    target: p.target ?? '',
    pairSeparator: p.pairSeparator ?? '',
    valueSeparator: p.valueSeparator ?? '=',
    prefix: p.prefix ?? '',
    to: p.to ?? '',
    fields: (p.fields ?? []).join(', '),
    valueKind,
    value: valueKind === 'copy' ? (p.copyFrom ?? '') : valueKind === 'text' ? String(p.value ?? '') : JSON.stringify(p.value),
    formats: (p.formats ?? ['iso8601']).join('\n'),
    timeZone: p.timeZone ?? '',
    table: p.table ?? '',
    keyColumn: p.keyColumn ?? '',
    ignoreCase: p.ignoreCase ?? false,
    mapping: Object.entries(p.mapping ?? {})
      .map(([from, to]) => `${from} = ${to}`)
      .join('\n'),
  }
}

const list = (text: string, separator: string | RegExp) =>
  text.trim() === '' ? [] : text.split(separator).map((part) => part.trim())

/** The processor to send, or the errors that stop it being sent (by setting). */
function toProcessor(d: Draft): { processor: PipelineProcessor } | { errors: RowErrors } {
  if (d.raw !== undefined) return { processor: { type: d.type, raw: d.raw } }
  const p: PipelineProcessor = { type: d.type, ignoreFailure: d.ignoreFailure }
  if (d.condition.trim()) p.condition = d.condition.trim()
  const settings = settingsOf[d.type]
  const has = (setting: Setting) => settings.includes(setting)
  if (has('field')) p.field = d.field.trim()
  if (has('pattern')) p.pattern = d.pattern
  if (has('delimiter')) p.delimiter = d.delimiter
  if (has('columns')) p.columns = list(d.columns, ',')
  if (has('trim')) p.trim = d.trim
  if (has('target') && d.target.trim()) p.target = d.target.trim()
  if (has('pairSeparator')) p.pairSeparator = d.pairSeparator
  if (has('valueSeparator')) p.valueSeparator = d.valueSeparator
  if (has('prefix')) p.prefix = d.prefix
  if (has('to')) p.to = d.to.trim()
  if (has('fields')) p.fields = list(d.fields, ',').filter(Boolean)
  if (has('formats')) p.formats = list(d.formats, /\r?\n/).filter(Boolean)
  if (has('timeZone') && d.timeZone.trim()) p.timeZone = d.timeZone.trim()
  if (has('table')) p.table = d.table.trim()
  if (has('keyColumn')) p.keyColumn = d.keyColumn.trim()
  if (has('ignoreCase')) p.ignoreCase = d.ignoreCase
  if (has('mapping')) {
    const mapping: Record<string, string> = {}
    for (const line of list(d.mapping, /\r?\n/).filter(Boolean)) {
      const at = line.lastIndexOf('=')
      if (at <= 0) return { errors: { mapping: `Write each mapping as value = Level: “${line}”.` } }
      mapping[line.slice(0, at).trim()] = line.slice(at + 1).trim()
    }
    p.mapping = mapping
  }
  if (has('value')) {
    if (d.valueKind === 'copy') p.copyFrom = d.value.trim()
    else if (d.valueKind === 'text') p.value = d.value
    else {
      try {
        p.value = JSON.parse(d.value) as unknown
      } catch {
        return { errors: { value: 'Enter a JSON value: a number, true, false, "text", an object or an array.' } }
      }
    }
  }
  return { processor: p }
}

/** Server errors keyed `processors[i].setting` (or `processors[i]`), moved onto the rows they were sent as. */
function errorsByRow(error: Error, sent: Draft[]): { rows: Record<number, RowErrors>; rest?: string } {
  const rows: Record<number, RowErrors> = {}
  let rest: string | undefined
  for (const [key, message] of Object.entries(errorsFrom(error, 'Couldn’t save. Try again.'))) {
    const match = /^processors\[(\d+)\](?:\.(\w+))?$/.exec(key)
    const row = match ? sent[Number(match[1])] : undefined
    if (row && match) {
      const setting = match[2] === 'copyFrom' ? 'value' : (match[2] ?? 'row')
      rows[row.id] = { ...rows[row.id], [setting]: message }
    } else rest ??= message
  }
  return { rows, rest }
}

/** Warnings keyed `processors[i].setting` (or `processors[i]`), moved onto the rows they were sent as. */
function warningsByRow(warnings: PipelineWarnings | undefined, sent: Draft[]): Record<number, string[]> {
  const rows: Record<number, string[]> = {}
  for (const [key, messages] of Object.entries(warnings ?? {})) {
    const match = /^processors\[(\d+)\]/.exec(key)
    const row = match ? sent[Number(match[1])] : undefined
    if (row) rows[row.id] = [...(rows[row.id] ?? []), ...messages]
  }
  return rows
}

/** The processors to send, or each row's local errors. */
function collect(rows: Draft[]): { processors: PipelineProcessor[] } | { errors: Record<number, RowErrors> } {
  const processors: PipelineProcessor[] = []
  const errors: Record<number, RowErrors> = {}
  for (const row of rows) {
    const result = toProcessor(row)
    if ('errors' in result) errors[row.id] = result.errors
    else processors.push(result.processor)
  }
  return Object.keys(errors).length > 0 ? { errors } : { processors }
}

export function PipelinesPage() {
  const id = useId()
  const pipeline = useQuery(pipelineQuery)
  const keys = useQuery(apiKeysQuery)
  const [scope, setScope] = useState(globalScope)
  // Only keys that send events can have a pipeline (the server refuses the others).
  const activeKeys = (keys.data ?? []).filter((k) => !k.revokedAt && k.permissions.includes('ingest'))
  const key = activeKeys.find((k) => String(k.id) === scope)
  // A selected key that is gone (revoked meanwhile) falls back to the global pipeline, in the selector too.
  const selected = key ? scope : globalScope

  return (
    <section aria-labelledby="pipelines-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="pipelines-heading" className="text-lg font-semibold tracking-tight">
          Parsing pipelines
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Processors turn plain-text messages into fields as events arrive: extract with patterns, parse JSON or
          key=value pairs, set the time and level, rename, remove and set fields, and enrich events with IP locations,
          parsed user agents and values from <Link to="/settings/lookup-tables" className="underline underline-offset-2">lookup tables</Link>. They run in order,
          each on the events its condition matches, after the minimum level and before ingest filters and redaction. A
          processor that fails keeps the event and tags it with <code>PipelineError</code>. Spans are not processed.
        </p>
      </div>

      <div className="flex max-w-3xl flex-col gap-2">
        <Label htmlFor={`${id}-scope`}>Pipeline for</Label>
        <select id={`${id}-scope`} value={selected} onChange={(e) => setScope(e.target.value)} className={selectClass}>
          <option value={globalScope}>All ingest (global pipeline)</option>
          {activeKeys.map((k) => (
            <option key={k.id} value={String(k.id)}>
              API key: {k.title}
            </option>
          ))}
        </select>
        <p className="text-sm text-muted-foreground">
          {key
            ? 'Runs on events sent with this key, after the global pipeline.'
            : 'Runs on every event: every format, with or without a key, including the syslog and GELF listeners.'}
        </p>
        {keys.isError && (
          <p role="alert" className="text-sm text-destructive">
            Couldn’t load API keys, so only the global pipeline can be edited. Reload to try again.
          </p>
        )}
      </div>

      {key ? (
        <PipelineEditor key={`key-${key.id}`} processors={key.pipeline} apiKey={key} />
      ) : pipeline.isPending ? (
        <p className="text-sm text-muted-foreground">Loading the pipeline…</p>
      ) : pipeline.isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the pipeline. Check that the server is running, then reload.
        </p>
      ) : (
        <PipelineEditor key={globalScope} processors={pipeline.data.processors} />
      )}
    </section>
  )
}

function PipelineEditor({ processors: saved, apiKey }: { processors: PipelineProcessor[]; apiKey?: ApiKey }) {
  const mounted = useMounted()
  const id = useId()
  const queryClient = useQueryClient()
  const max = apiKey ? maxKeyProcessors : maxGlobalProcessors
  const nextId = useRef(saved.length)
  const [rows, setRows] = useState<Draft[]>(() => saved.map((p, i) => fromProcessor(p, i)))
  const [rowErrors, setRowErrors] = useState<Record<number, RowErrors>>({})
  const [rowWarnings, setRowWarnings] = useState<Record<number, string[]>>({})
  const [formError, setFormError] = useState<string>()
  const [adding, setAdding] = useState<ProcessorType>('extract')

  const save = useMutation({
    mutationFn: async ({ processors }: { processors: PipelineProcessor[]; sent: Draft[] }) => {
      if (apiKey) {
        const saved = await saveApiKeyPipeline(apiKey.id, processors)
        await queryClient.invalidateQueries({ queryKey: apiKeysQuery.queryKey })
        return saved
      }
      const saved = await savePipeline(processors)
      queryClient.setQueryData(pipelineQuery.queryKey, { processors: saved.processors })
      return saved
    },
    onSuccess: (saved, { sent }) => {
      setRowErrors({})
      setRowWarnings(warningsByRow(saved.warnings, sent))
      setFormError(undefined)
    },
    onError: (error, { sent }) => {
      if (!mounted()) return
      const { rows: byRow, rest } = errorsByRow(error, sent)
      setRowErrors(byRow)
      setFormError(rest)
    },
  })

  function update(next: Draft[], edited?: number, setting?: string) {
    setRows(next)
    save.reset()
    setRowWarnings({})
    if (edited !== undefined && rowErrors[edited]) {
      const { [setting ?? '']: _, row: __, ...others } = rowErrors[edited]
      setRowErrors({ ...rowErrors, [edited]: setting === undefined ? {} : others })
    }
  }

  function change(row: Draft, patch: Partial<Draft>, setting: string) {
    update(
      rows.map((r) => (r.id === row.id ? { ...r, ...patch } : r)),
      row.id,
      setting,
    )
  }

  function move(index: number, by: number) {
    const next = [...rows]
    const [row] = next.splice(index, 1)
    next.splice(index + by, 0, row!)
    update(next)
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    setFormError(undefined)
    const result = collect(rows)
    if ('errors' in result) {
      setRowErrors(result.errors)
      return
    }
    setRowErrors({})
    save.mutate({ processors: result.processors, sent: rows })
  }

  const atLimit = rows.length >= max

  return (
    <div className="flex flex-col gap-6">
      <form aria-label="Pipeline" onSubmit={submit} noValidate className="flex max-w-3xl flex-col gap-4 rounded-md border p-4">
        {rows.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            {apiKey ? 'No processors of its own: only the global pipeline runs.' : 'No processors: events are stored as sent.'}
          </p>
        ) : (
          <ol className="flex flex-col gap-3">
            {rows.map((row, i) => (
              <ProcessorCard
                key={row.id}
                row={row}
                index={i}
                count={rows.length}
                errors={rowErrors[row.id] ?? {}}
                warnings={rowWarnings[row.id] ?? []}
                onChange={(patch, setting) => change(row, patch, setting)}
                onMove={(by) => move(i, by)}
                onRemove={() =>
                  update(
                    rows.filter((r) => r.id !== row.id),
                    row.id,
                  )
                }
              />
            ))}
          </ol>
        )}

        <div className="flex flex-wrap items-center gap-2">
          <select
            aria-label="Processor to add"
            value={adding}
            onChange={(e) => setAdding(e.target.value as ProcessorType)}
            className={selectClass}
            disabled={atLimit}
          >
            {processorTypes.map((t) => (
              <option key={t.type} value={t.type}>
                {t.label}
              </option>
            ))}
          </select>
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={atLimit}
            aria-describedby={atLimit ? `${id}-limit` : undefined}
            onClick={() => update([...rows, newDraft(nextId.current++, adding)])}
          >
            <Plus aria-hidden />
            Add processor
          </Button>
          {atLimit && (
            <p id={`${id}-limit`} className="text-sm text-muted-foreground">
              {apiKey ? `A key’s pipeline can have at most ${max} processors.` : `The global pipeline can have at most ${max} processors.`}
            </p>
          )}
        </div>

        {formError && (
          <p role="alert" className="text-sm text-destructive">
            {formError}
          </p>
        )}

        <div className="flex items-center gap-3">
          <Button type="submit" disabled={save.isPending}>
            {save.isPending ? 'Saving…' : 'Save'}
          </Button>
          {save.isSuccess && (
            <p role="status" className="text-sm text-muted-foreground">
              Saved. New events go through this pipeline; stored events are not changed.
            </p>
          )}
        </div>
      </form>

      <TestPane
        rows={rows}
        keyId={apiKey?.id}
        onErrors={(byRow) => {
          // A failed test's request calls this, maybe after this editor is gone.
          if (!mounted()) return
          setRowErrors(byRow)
          save.reset()
        }}
      />
      <NamedPatterns />
    </div>
  )
}

const settingLabels: Record<Setting, string> = {
  field: 'Field',
  pattern: 'Pattern',
  delimiter: 'Delimiter',
  columns: 'Columns',
  trim: 'Trim white space',
  target: 'Into attribute',
  pairSeparator: 'Pair separator',
  valueSeparator: 'Value separator',
  prefix: 'Key prefix',
  to: 'To',
  fields: 'Fields',
  value: 'Value',
  formats: 'Formats',
  timeZone: 'Time zone',
  mapping: 'Mapping',
  table: 'Lookup table',
  keyColumn: 'Key column',
  ignoreCase: 'Ignore case',
}

/** Labels and hints that differ for one type (a lookup's prefix names attributes, not keys). */
const typeLabels: Partial<Record<ProcessorType, Partial<Record<Setting, string>>>> = {
  lookup: { prefix: 'Attribute prefix', columns: 'Columns to copy' },
}

const typeHints: Partial<Record<ProcessorType, Partial<Record<Setting, string>>>> = {
  geoip: {
    field: 'An attribute holding an IP address (IPv4 or IPv6, a port after it is fine).',
    target: 'An object attribute; dotted names such as client_geo.city query its keys. Empty: the field’s name + _geo.',
  },
  useragent: {
    field: 'An attribute holding a User-Agent header.',
    target: 'An object attribute; dotted names such as user_agent_ua.browser query its keys. Empty: the field’s name + _ua.',
  },
  lookup: {
    field: 'The attribute (or built-in) whose value is looked up.',
    keyColumn: 'The table’s column the value must match.',
    columns: 'Comma-separated. Empty: every column but the key column.',
    prefix: 'Put before each column’s name, such as team_.',
  },
}

const labelOf = (type: ProcessorType, setting: Setting) => typeLabels[type]?.[setting] ?? settingLabels[setting]

const settingHints: Partial<Record<Setting, string>> = {
  field: 'A built-in such as @Message, or an attribute name.',
  pattern: 'Named groups (?<name>…) and named patterns %{name:field} set fields.',
  columns: 'Comma-separated; leave a name empty to skip that part.',
  target: 'Empty: the object’s keys become attributes.',
  pairSeparator: 'Empty: white space.',
  fields: 'Comma-separated.',
  formats: 'One per line: iso8601, unix, unix_ms, unix_us, unix_ns, or a custom format such as dd/MMM/yyyy:HH:mm:ss zzz.',
  timeZone: 'For times without an offset, such as Europe/Oslo. Empty: UTC.',
  mapping: 'One per line: value = Level (Verbose, Debug, Information, Warning, Error, Fatal).',
}

function ProcessorCard({
  row,
  index,
  count,
  errors,
  warnings,
  onChange,
  onMove,
  onRemove,
}: {
  row: Draft
  index: number
  count: number
  errors: RowErrors
  warnings: string[]
  onChange: (patch: Partial<Draft>, setting: string) => void
  onMove: (by: number) => void
  onRemove: () => void
}) {
  const id = useId()
  const n = index + 1
  const help = processorTypes.find((t) => t.type === row.type)?.help
  const errorId = (setting: string) => `${id}-${setting}-error`
  const tables = useQuery({ ...lookupTablesQuery, enabled: row.type === 'lookup' })

  function text(
    setting: Exclude<Setting, 'trim' | 'value' | 'ignoreCase'>,
    options: { multiline?: boolean; placeholder?: string; choices?: readonly string[]; choose?: string } = {},
  ): ReactNode {
    const error = errors[setting]
    const hint = typeHints[row.type]?.[setting] ?? settingHints[setting]
    const inputId = `${id}-${setting}`
    const describedBy = [error ? errorId(setting) : null, hint ? `${inputId}-hint` : null].filter(Boolean).join(' ') || undefined
    const props = {
      id: inputId,
      value: row[setting],
      'aria-invalid': error ? true : undefined,
      'aria-describedby': describedBy,
      placeholder: options.placeholder,
      spellCheck: false,
    }
    return (
      <div key={setting} className="flex flex-col gap-1">
        <Label htmlFor={inputId}>
          {labelOf(row.type, setting)} {n}
        </Label>
        {options.choices ? (
          <select
            id={inputId}
            value={row[setting]}
            aria-invalid={error ? true : undefined}
            aria-describedby={describedBy}
            className={selectClass}
            onChange={(e) => onChange({ [setting]: e.target.value }, setting)}
          >
            <option value="">{options.choose}</option>
            {/* A saved value that isn't there (any more) stays selectable, so it isn't changed unseen. */}
            {[...(row[setting] && !options.choices.includes(row[setting]) ? [row[setting]] : []), ...options.choices].map((choice) => (
              <option key={choice} value={choice}>
                {choice}
              </option>
            ))}
          </select>
        ) : options.multiline ? (
          <Textarea {...props} rows={3} className="font-mono" onChange={(e) => onChange({ [setting]: e.target.value }, setting)} />
        ) : (
          <Input {...props} className="font-mono" onChange={(e) => onChange({ [setting]: e.target.value }, setting)} />
        )}
        {hint && (
          <p id={`${inputId}-hint`} className="text-xs text-muted-foreground">
            {hint}
          </p>
        )}
        <FieldError id={errorId(setting)} error={error} />
      </div>
    )
  }

  function setting(name: Setting): ReactNode {
    switch (name) {
      case 'trim':
        return (
          <label key={name} className="flex items-center gap-2 text-sm">
            <input type="checkbox" checked={row.trim} onChange={(e) => onChange({ trim: e.target.checked }, 'trim')} className="size-4" />
            {settingLabels.trim} {n}
          </label>
        )
      case 'ignoreCase':
        return (
          <label key={name} className="flex items-center gap-2 text-sm">
            <input
              type="checkbox"
              checked={row.ignoreCase}
              onChange={(e) => onChange({ ignoreCase: e.target.checked }, 'ignoreCase')}
              className="size-4"
            />
            {settingLabels.ignoreCase} {n} <span className="text-muted-foreground">(when matching the key)</span>
          </label>
        )
      case 'value':
        return <ValueSetting key={name} row={row} n={n} error={errors.value} errorId={errorId('value')} onChange={onChange} />
      case 'pattern':
        return text(name, { placeholder: '^%{ip:client} %{word:method} %{uripath:path} %{int:status}' })
      case 'table':
        // While the tables load (or if they can't), the name can still be typed.
        return tables.data
          ? text(name, { choices: tables.data.map((t) => t.name), choose: tables.data.length ? 'Choose a table' : 'No tables: upload one first' })
          : text(name, { placeholder: 'teams' })
      case 'keyColumn': {
        const columns = tables.data?.find((t) => t.name === row.table)?.columns
        return columns ? text(name, { choices: columns, choose: 'Choose a column' }) : text(name, { placeholder: 'service' })
      }
      case 'columns':
        return text(name, { placeholder: row.type === 'lookup' ? 'team, owner' : 'client, , path' })
      case 'prefix':
        return text(name, { placeholder: row.type === 'lookup' ? 'team_' : undefined })
      case 'target':
        return text(name, {
          placeholder: row.type === 'geoip' ? 'client_geo' : row.type === 'useragent' ? 'browser' : undefined,
        })
      case 'formats':
      case 'mapping':
        return text(name, { multiline: true, placeholder: name === 'mapping' ? 'notice = Information' : undefined })
      default:
        return text(name)
    }
  }

  const unread = row.raw !== undefined
  return (
    <li className="flex flex-col gap-3 rounded-md border p-3" aria-label={`Processor ${n}`}>
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-sm font-medium text-muted-foreground">{n}.</span>
        {unread ? (
          <span className="font-mono text-sm">{row.type}</span>
        ) : (
          <select
            aria-label={`Type ${n}`}
            value={row.type}
            onChange={(e) => {
              const type = e.target.value as ProcessorType
              onChange({ type, field: row.field || defaultField(type) }, 'type')
            }}
            className={selectClass}
          >
            {processorTypes.map((t) => (
              <option key={t.type} value={t.type}>
                {t.label}
              </option>
            ))}
          </select>
        )}
        <div className="ml-auto flex items-center gap-1">
          <Button type="button" variant="ghost" size="icon" aria-label={`Move processor ${n} up`} disabled={index === 0} onClick={() => onMove(-1)}>
            <ArrowUp aria-hidden />
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="icon"
            aria-label={`Move processor ${n} down`}
            disabled={index === count - 1}
            onClick={() => onMove(1)}
          >
            <ArrowDown aria-hidden />
          </Button>
          <Button type="button" variant="ghost" size="icon" aria-label={`Remove processor ${n}`} onClick={onRemove}>
            <Trash2 aria-hidden />
          </Button>
        </div>
      </div>
      {warnings.length > 0 && (
        <ul role="status" aria-label={`Warnings ${n}`} className="flex flex-col gap-1 text-sm text-amber-700 dark:text-amber-400">
          {warnings.map((warning) => (
            <li key={warning}>{warning}</li>
          ))}
        </ul>
      )}
      {unread ? (
        <>
          <p className="text-sm text-muted-foreground">
            This server can’t read this processor: a newer version may have added its type or a setting. It is kept as it is and
            saved back unchanged, but doesn’t run here. Move or remove it, or edit it on a server that knows its type.
          </p>
          <FieldError id={errorId('type')} error={errors.type ?? errors.row} />
          <pre className="overflow-x-auto rounded-md bg-muted p-3 text-xs">{pretty(row.raw ?? '')}</pre>
        </>
      ) : (
        <ProcessorSettings row={row} n={n} help={help} errors={errors} errorId={errorId} index={index} setting={setting} onChange={onChange} />
      )}
    </li>
  )
}

function ProcessorSettings({
  row,
  n,
  help,
  errors,
  errorId,
  index,
  setting,
  onChange,
}: {
  row: Draft
  n: number
  help?: string
  errors: RowErrors
  errorId: (setting: string) => string
  index: number
  setting: (name: Setting) => ReactNode
  onChange: (patch: Partial<Draft>, setting: string) => void
}) {
  return (
    <>
      {help && <p className="text-sm text-muted-foreground">{help}</p>}
      <FieldError id={errorId('type')} error={errors.type ?? errors.row} />

      <div className="flex flex-col gap-1">
        {/* The editor takes its label once: a row that moves gets a new one, seeded with its text. */}
        <QueryEditor
          key={index}
          label={`Condition ${n}`}
          value={row.condition}
          onChange={(condition) => onChange({ condition }, 'condition')}
          onSubmit={() => undefined}
          error={null}
          invalid={errors.condition !== undefined}
          placeholder="Every event (no condition)"
          describedBy={errors.condition ? errorId('condition') : undefined}
        />
        <FieldError id={errorId('condition')} error={errors.condition} />
      </div>

      <div className="grid gap-3 sm:grid-cols-2">{settingsOf[row.type].map(setting)}</div>

      <label className="flex items-center gap-2 text-sm">
        <input
          type="checkbox"
          checked={row.ignoreFailure}
          onChange={(e) => onChange({ ignoreFailure: e.target.checked }, 'ignoreFailure')}
          className="size-4"
        />
        Ignore failures {n} <span className="text-muted-foreground">(count them, but don’t tag the event)</span>
      </label>
    </>
  )
}

function ValueSetting({
  row,
  n,
  error,
  errorId,
  onChange,
}: {
  row: Draft
  n: number
  error?: string
  errorId: string
  onChange: (patch: Partial<Draft>, setting: string) => void
}) {
  const id = useId()
  return (
    <div className="flex flex-col gap-1">
      <Label htmlFor={`${id}-value`}>
        {row.valueKind === 'copy' ? `Copy from ${n}` : `Value ${n}`}
      </Label>
      <div className="flex gap-2">
        <select
          aria-label={`Value kind ${n}`}
          value={row.valueKind}
          onChange={(e) => onChange({ valueKind: e.target.value as ValueKind }, 'value')}
          className={selectClass}
        >
          <option value="text">Text</option>
          <option value="json">JSON</option>
          <option value="copy">Copy from field</option>
        </select>
        <Input
          id={`${id}-value`}
          value={row.value}
          className="font-mono"
          spellCheck={false}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? errorId : undefined}
          placeholder={row.valueKind === 'json' ? '42' : row.valueKind === 'copy' ? 'svc' : 'production'}
          onChange={(e) => onChange({ value: e.target.value }, 'value')}
        />
      </div>
      <FieldError id={errorId} error={error} />
    </div>
  )
}

function FieldError({ id, error }: { id: string; error?: string }) {
  return error ? (
    <p id={id} role="alert" className="text-sm text-destructive">
      {error}
    </p>
  ) : null
}

const outcomeLabels: Record<StepOutcome, string> = {
  applied: 'Applied',
  nothing: 'Nothing to do',
  skipped: 'Skipped',
  failed: 'Failed',
}

function TestPane({ rows, keyId, onErrors }: { rows: Draft[]; keyId?: number; onErrors: (byRow: Record<number, RowErrors>) => void }) {
  const mounted = useMounted()
  const id = useId()
  const asKey = keyId !== undefined
  const [kind, setKind] = useState<'line' | 'event'>('line')
  const [sample, setSample] = useState('')
  const [localError, setLocalError] = useState<string>()

  const run = useMutation({
    mutationFn: async ({ processors, event }: { processors: PipelineProcessor[]; sent: Draft[]; event?: unknown }) =>
      testPipeline({ processors, scope: asKey ? 'key' : 'global', keyId, ...(kind === 'line' ? { line: sample } : { event }) }),
    onError: (error, { sent }) => {
      const { rows: byRow, rest } = errorsByRow(error, sent)
      onErrors(byRow)
      if (mounted()) setLocalError(rest ?? (Object.keys(byRow).length > 0 ? 'Fix the processors marked above, then run the test again.' : undefined))
    },
    onSuccess: () => setLocalError(undefined),
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    setLocalError(undefined)
    if (!sample.trim()) {
      setLocalError(kind === 'line' ? 'Enter a line to test.' : 'Enter an event to test.')
      return
    }
    let parsed: unknown
    if (kind === 'event') {
      try {
        parsed = JSON.parse(sample)
      } catch {
        setLocalError('The event must be a JSON object.')
        return
      }
    }
    const result = collect(rows)
    if ('errors' in result) {
      onErrors(result.errors)
      setLocalError('Fix the processors marked above, then run the test again.')
      return
    }
    run.mutate({ processors: result.processors, sent: rows, event: parsed })
  }

  return (
    <section aria-labelledby={`${id}-heading`} className="flex max-w-3xl flex-col gap-3 rounded-md border p-4">
      <div>
        <h3 id={`${id}-heading`} className="font-semibold">
          Test
        </h3>
        <p className="text-sm text-muted-foreground">
          Runs the processors above, unsaved, on a sample{asKey ? ', after the saved global pipeline' : ''}. Nothing is stored.
        </p>
      </div>
      <form aria-label="Test the pipeline" onSubmit={submit} noValidate className="flex flex-col gap-3">
        <div className="flex flex-wrap gap-4 text-sm" role="radiogroup" aria-label="Sample kind">
          <label className="flex items-center gap-2">
            <input type="radio" name={`${id}-kind`} checked={kind === 'line'} onChange={() => setKind('line')} />
            A line of text
          </label>
          <label className="flex items-center gap-2">
            <input type="radio" name={`${id}-kind`} checked={kind === 'event'} onChange={() => setKind('event')} />
            An event (JSON or CLEF)
          </label>
        </div>
        <Label htmlFor={`${id}-sample`}>Sample</Label>
        <Textarea
          id={`${id}-sample`}
          value={sample}
          rows={3}
          className="font-mono"
          spellCheck={false}
          placeholder={kind === 'line' ? '203.0.113.9 GET /orders 200 0.25' : '{"@t": "2026-12-07T10:30:00Z", "@m": "user=ada status=ok"}'}
          onChange={(e) => setSample(e.target.value)}
        />
        {localError && (
          <p role="alert" className="text-sm text-destructive">
            {localError}
          </p>
        )}
        <div>
          <Button type="submit" variant="outline" disabled={run.isPending}>
            <Play aria-hidden />
            {run.isPending ? 'Running…' : 'Run test'}
          </Button>
        </div>
      </form>
      {run.data && !run.isPending && <TestResult result={run.data} />}
    </section>
  )
}

function json(value: unknown) {
  return value === null || value === undefined ? '(missing)' : JSON.stringify(value)
}

function TestResult({ result }: { result: PipelineTestResult }) {
  const output = result.output
  const shown = {
    timestamp: output.timestamp,
    level: output.level,
    message: output.message,
    ...(output.messageTemplate !== output.message ? { messageTemplate: output.messageTemplate } : {}),
    ...(output.service ? { service: output.service } : {}),
    ...(output.environment ? { environment: output.environment } : {}),
    ...(output.exception ? { exception: output.exception } : {}),
    ...(output.traceId ? { traceId: output.traceId } : {}),
    ...(output.spanId ? { spanId: output.spanId } : {}),
    attributes: output.attributes,
  }
  const warnings = Object.entries(result.warnings ?? {})
  return (
    <div className="flex flex-col gap-3" aria-label="Test result" role="region">
      {warnings.length > 0 && (
        <ul aria-label="Warnings" className="flex flex-col gap-1 text-sm text-amber-700 dark:text-amber-400">
          {warnings.map(([key, messages]) => (
            <li key={key}>
              {rowName(key)}: {messages.join(' ')}
            </li>
          ))}
        </ul>
      )}
      {result.steps.length === 0 ? (
        <p className="text-sm text-muted-foreground">No processors ran.</p>
      ) : (
        <ol className="flex flex-col gap-2">
          {result.steps.map((step) => (
            <StepRow key={`${step.pipeline}-${step.index}`} step={step} />
          ))}
        </ol>
      )}
      <div>
        <h4 className="text-sm font-medium">Result</h4>
        <pre className="mt-1 overflow-x-auto rounded-md bg-muted p-3 text-xs">{JSON.stringify(shown, null, 2)}</pre>
      </div>
    </div>
  )
}

/** `processors[2].to` → `Processor 3`. */
function rowName(key: string) {
  const match = /^processors\[(\d+)\]/.exec(key)
  return match ? `Processor ${Number(match[1]) + 1}` : key
}

function StepRow({ step }: { step: PipelineStep }) {
  const variant = step.outcome === 'failed' ? 'destructive' : step.outcome === 'applied' ? 'default' : 'secondary'
  const label = processorTypes.find((t) => t.type === step.type)?.label ?? step.type
  return (
    <li className="flex flex-col gap-1 rounded-md border p-2 text-sm">
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-medium">
          {step.pipeline === 'global' ? 'Global' : 'Key'} {step.index + 1}. {label}
        </span>
        <Badge variant={variant}>{outcomeLabels[step.outcome]}</Badge>
        {step.error && <span className="text-destructive">{step.error}</span>}
      </div>
      {step.changes.length > 0 && (
        <ul className="flex flex-col gap-0.5 font-mono text-xs">
          {step.changes.map((change) => (
            <li key={change.field}>
              <span className="font-semibold">{change.field}</span>: {json(change.before)} → {json(change.after)}
            </li>
          ))}
        </ul>
      )}
    </li>
  )
}

function NamedPatterns() {
  const patterns = useQuery(namedPatternsQuery)
  return (
    <details className="max-w-3xl rounded-md border p-4 text-sm">
      <summary className="cursor-pointer font-semibold">Named patterns</summary>
      <p className="mt-2 text-muted-foreground">
        Use them in extraction patterns as <code>{'%{name}'}</code> (match only), <code>{'%{name:field}'}</code> or{' '}
        <code>{'%{name:field:number}'}</code>.
      </p>
      {patterns.isError ? (
        <p role="alert" className="mt-2 text-destructive">
          Couldn’t load the named patterns.
        </p>
      ) : (
        <dl className="mt-2 grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
          {(patterns.data ?? []).map((p) => (
            <div key={p.name} className="contents">
              <dt className="font-mono">{p.name}</dt>
              <dd className="text-muted-foreground">
                {p.description}
                {p.type === 'number' ? ' (stored as a number)' : ''}
              </dd>
            </div>
          ))}
        </dl>
      )}
    </details>
  )
}
