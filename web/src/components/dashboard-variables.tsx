import { useId, useState, type FormEvent } from 'react'
import { ArrowDown, ArrowUp, ChevronDown, Plus, Trash2, X } from 'lucide-react'
import { QueryEditor } from '@/components/query-editor'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Textarea } from '@/components/ui/textarea'
import {
  filterOperators,
  filterText,
  maxFilters,
  maxValueLength,
  maxVariables,
  type AdHocFilter,
  type FilterOperator,
  type VariableKind,
} from '@/lib/api'
import { describeValue, variableLabel, type DraftVariable, type VariableState } from '@/lib/dashboard-variables'

const selectClass =
  'h-8 rounded-md border border-input bg-transparent px-2 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** A control per variable, above the panels; a choice goes into the URL (`onChange`, `[]` for All). */
export function VariableControls({ states, onChange }: { states: VariableState[]; onChange: (name: string, values: string[]) => void }) {
  if (states.length === 0) return null
  return (
    <div role="group" aria-label="Dashboard variables" className="flex flex-wrap items-end gap-3">
      {states.map((state) => (
        <VariableControl key={state.variable.name} state={state} onChange={(values) => onChange(state.variable.name, values)} />
      ))}
    </div>
  )
}

function VariableControl({ state, onChange }: { state: VariableState; onChange: (values: string[]) => void }) {
  const id = useId()
  const { variable, value, options, error } = state
  const label = variableLabel(variable)
  // A failed load (or reload, keeping the last values), or a query that gave nothing to pick.
  const note = error ? (
    <p id={`${id}-note`} className="text-xs text-destructive" title={error.message}>
      {state.loaded || (options && options.length > 0) ? 'Couldn’t refresh values.' : 'Couldn’t load values.'}
    </p>
  ) : variable.kind === 'query' && options?.length === 0 ? (
    <p id={`${id}-note`} className="text-xs text-muted-foreground">
      No values to pick.
    </p>
  ) : null
  const describedBy = note ? `${id}-note` : undefined

  let control
  if (variable.kind === 'text') {
    // Keyed by the value, so a new URL value replaces what was typed.
    // An empty box is All: [] in the URL (so a default doesn't come back).
    control = <TextControl key={value?.[0] ?? ''} id={id} value={value?.[0] ?? ''} onCommit={(text) => onChange(text === '' ? [] : [text])} />
  } else if (variable.multi) {
    control = <MultiControl id={id} label={label} state={state} onChange={onChange} describedBy={describedBy} />
  } else {
    // A value the URL gives that isn't (or isn't yet) among the options still shows.
    const shown = options ?? []
    const choices = value && value.length > 0 && !shown.includes(value[0]) ? [value[0], ...shown] : shown
    control = (
      <select
        id={id}
        className={`${selectClass} max-w-64`}
        value={value === null ? 'all' : value === undefined ? 'loading' : `v:${value[0] ?? ''}`}
        disabled={value === undefined}
        onChange={(e) => onChange(e.target.value === 'all' ? [] : [e.target.value.slice(2)])}
        aria-describedby={describedBy}
      >
        {value === undefined && <option value="loading">Loading…</option>}
        {(variable.includeAll || value === null) && <option value="all">All</option>}
        {choices.map((option) => (
          <option key={option} value={`v:${option}`}>
            {option}
          </option>
        ))}
      </select>
    )
  }

  return (
    <div className="flex flex-col gap-1">
      <Label htmlFor={id} className="text-xs text-muted-foreground">
        {label}
      </Label>
      {control}
      {note}
    </div>
  )
}

/** Typed in; applied on Enter or on leaving the box. Empty: All (no comparison). */
function TextControl({ id, value, onCommit }: { id: string; value: string; onCommit: (text: string) => void }) {
  const [text, setText] = useState(value)
  const commit = () => {
    if (text !== value) onCommit(text)
  }
  return (
    <Input
      id={id}
      className="h-8 w-48"
      value={text}
      maxLength={maxValueLength}
      placeholder="All"
      autoComplete="off"
      onChange={(e) => setText(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => {
        if (e.key === 'Enter') {
          e.preventDefault()
          commit()
        }
      }}
    />
  )
}

/** Several values, checked in a popover; with All, unchecking the last leaves All, without it the last can't be unchecked. */
function MultiControl({
  id,
  label,
  state,
  onChange,
  describedBy,
}: {
  id: string
  label: string
  state: VariableState
  onChange: (values: string[]) => void
  describedBy?: string
}) {
  const { variable, value, options } = state
  const selected = value ?? []
  const shown = options ?? []
  const choices = [...selected.filter((v) => !shown.includes(v)), ...shown]
  const toggle = (option: string) =>
    onChange(selected.includes(option) ? selected.filter((v) => v !== option) : [...selected, option])

  return (
    <Popover>
      <PopoverTrigger asChild>
        <Button
          id={id}
          variant="outline"
          size="sm"
          className="max-w-64 justify-between"
          aria-label={`${label}: ${describeValue(value)}`}
          disabled={value === undefined}
          aria-describedby={describedBy}
        >
          <span className="truncate">{describeValue(value)}</span>
          <ChevronDown aria-hidden className="opacity-60" />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="flex max-h-96 w-64 flex-col gap-2 overflow-y-auto">
        <div role="group" aria-label={label} className="flex flex-col gap-1">
          {variable.includeAll && (
            <label className="flex items-center gap-2 text-sm">
              <input type="checkbox" className="size-4 shrink-0 accent-primary" checked={value === null} onChange={() => onChange([])} />
              All
            </label>
          )}
          {choices.length === 0 && <p className="text-sm text-muted-foreground">No values to pick.</p>}
          {choices.map((option) => {
            const checked = selected.includes(option)
            return (
              <label key={option} className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  className="size-4 shrink-0 accent-primary"
                  checked={checked}
                  disabled={checked && selected.length === 1 && !variable.includeAll}
                  onChange={() => toggle(option)}
                />
                <span className="truncate">{option}</span>
              </label>
            )
          })}
        </div>
      </PopoverContent>
    </Popover>
  )
}

const operatorLabels: Record<FilterOperator, string> = {
  '=': 'equals',
  '!=': 'does not equal',
  '<': 'less than',
  '<=': 'at most',
  '>': 'greater than',
  '>=': 'at least',
  like: 'like',
  ci_contains: 'contains (any case)',
  matches: 'matches regex',
  search: 'has words',
}

/**
 * The ad-hoc filters: `property operator value` conditions ANDed with every event panel's query (metric panels
 * aren't narrowed). Each can be removed; Add filter opens a small form.
 */
export function FilterBar({ filters, onChange }: { filters: AdHocFilter[]; onChange: (filters: AdHocFilter[]) => void }) {
  const [open, setOpen] = useState(false)
  return (
    <div role="group" aria-label="Ad-hoc filters" className="flex flex-wrap items-center gap-2">
      {filters.length > 0 && (
        <ul className="flex flex-wrap items-center gap-2">
          {filters.map((filter, i) => (
            <li key={i} className="flex items-center gap-1 rounded-md border bg-muted/40 py-0.5 pr-0.5 pl-2 text-sm">
              <code className="max-w-80 truncate font-mono text-xs" title={filterText(filter)}>
                {filter.property} <span className="text-muted-foreground">{filter.operator}</span> {JSON.stringify(filter.value)}
              </code>
              <Button
                variant="ghost"
                size="icon-xs"
                aria-label={`Remove filter ${filterText(filter)}`}
                onClick={() => onChange(filters.filter((_, j) => j !== i))}
              >
                <X aria-hidden />
              </Button>
            </li>
          ))}
        </ul>
      )}
      {filters.length < maxFilters && (
        <Popover open={open} onOpenChange={setOpen}>
          <PopoverTrigger asChild>
            <Button variant="outline" size="sm">
              <Plus aria-hidden />
              Add filter
            </Button>
          </PopoverTrigger>
          <PopoverContent align="start" className="w-80">
            <AddFilterForm
              onAdd={(filter) => {
                onChange([...filters, filter])
                setOpen(false)
              }}
            />
          </PopoverContent>
        </Popover>
      )}
      {filters.length > 0 && (
        <Button variant="ghost" size="sm" onClick={() => onChange([])}>
          Clear filters
        </Button>
      )}
    </div>
  )
}

function AddFilterForm({ onAdd }: { onAdd: (filter: AdHocFilter) => void }) {
  const id = useId()
  const [property, setProperty] = useState('')
  const [operator, setOperator] = useState<FilterOperator>('=')
  const [value, setValue] = useState('')
  const [error, setError] = useState<string | null>(null)

  function submit(event: FormEvent) {
    event.preventDefault()
    // Inside the dashboard's own page, never its editor form; stop it reaching any form around the portal.
    event.stopPropagation()
    if (!property.trim()) {
      setError('Enter a property, such as @Service or Http.Route.')
      return
    }
    onAdd({ property: property.trim(), operator, value })
  }

  return (
    <form aria-label="Add filter" onSubmit={submit} noValidate className="flex flex-col gap-3">
      <p className="text-sm font-medium">Narrow every event panel by</p>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor={`${id}-property`} className="text-xs">
          Property
        </Label>
        <Input
          id={`${id}-property`}
          value={property}
          placeholder="@Service"
          autoComplete="off"
          onChange={(e) => {
            setProperty(e.target.value)
            setError(null)
          }}
          aria-invalid={!!error}
          aria-describedby={error ? `${id}-error` : undefined}
        />
        {error && (
          <p id={`${id}-error`} className="text-sm text-destructive">
            {error}
          </p>
        )}
      </div>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor={`${id}-operator`} className="text-xs">
          Operator
        </Label>
        <select id={`${id}-operator`} className={selectClass} value={operator} onChange={(e) => setOperator(e.target.value as FilterOperator)}>
          {filterOperators.map((op) => (
            <option key={op} value={op}>
              {op} ({operatorLabels[op]})
            </option>
          ))}
        </select>
      </div>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor={`${id}-value`} className="text-xs">
          Value
        </Label>
        <Input id={`${id}-value`} value={value} maxLength={maxValueLength} autoComplete="off" onChange={(e) => setValue(e.target.value)} />
        <p className="text-xs text-muted-foreground">Compared as written: numbers match numbers and text.</p>
      </div>
      <Button type="submit" size="sm" className="self-start">
        Add filter
      </Button>
    </form>
  )
}

const kindLabels: Record<VariableKind, string> = { text: 'Text box', list: 'List of values', query: 'Values from a query' }

/** The dashboard's variables in its editor: add, remove, reorder, and each one's settings. */
export function VariablesEditor({
  variables,
  errors,
  onChange,
  onAdd,
  onMove,
  onRemove,
}: {
  variables: DraftVariable[]
  errors: Record<string, string>
  onChange: (key: number, changes: Partial<DraftVariable>) => void
  onAdd: () => void
  onMove: (index: number, by: number) => void
  onRemove: (key: number) => void
}) {
  return (
    <section aria-labelledby="dashboard-variables-heading" className="flex flex-col gap-3">
      <div className="flex flex-col gap-1">
        <h2 id="dashboard-variables-heading" className="text-sm font-medium">
          Variables
        </h2>
        <p className="text-xs text-muted-foreground">
          Panel queries use a variable as <code>{'{{name}}'}</code>, such as <code>{'@Service = {{service}}'}</code> or{' '}
          <code>{'@Service in {{service}}'}</code>; its value is always a value, never query text. All leaves the comparison out.
        </p>
      </div>
      {variables.map((variable, i) => (
        <VariableEditor
          key={variable.key}
          variable={variable}
          index={i}
          count={variables.length}
          errors={errors}
          onChange={(changes) => onChange(variable.key, changes)}
          onMove={(by) => onMove(i, by)}
          onRemove={() => onRemove(variable.key)}
        />
      ))}
      {variables.length < maxVariables && (
        <Button type="button" variant="outline" size="sm" className="self-start" onClick={onAdd}>
          <Plus aria-hidden />
          Add variable
        </Button>
      )}
    </section>
  )
}

function VariableEditor({
  variable,
  index,
  count,
  errors,
  onChange,
  onMove,
  onRemove,
}: {
  variable: DraftVariable
  index: number
  count: number
  errors: Record<string, string>
  onChange: (changes: Partial<DraftVariable>) => void
  onMove: (by: number) => void
  onRemove: () => void
}) {
  const id = useId()
  const prefix = `variables[${index}].`
  // A field's errors, its items' too (`options[2]`, `default[0]`).
  const message = (field: string) =>
    Object.entries(errors)
      .filter(([key]) => key === prefix + field || key.startsWith(`${prefix}${field}[`))
      .map(([key, text]) => (key === prefix + field ? text : `${key.slice(prefix.length)}: ${text}`))
      .join(' ') || undefined
  const error = (field: string) => {
    const text = message(field)
    return text ? (
      <p id={`${id}-${field}-error`} className="text-sm text-destructive">
        {text}
      </p>
    ) : null
  }
  const describedBy = (field: string) => (message(field) ? `${id}-${field}-error` : undefined)
  const title = `Variable ${index + 1}${variable.name.trim() ? ` (${variable.name.trim()})` : ''}`
  const choices = variable.kind !== 'text'

  return (
    <fieldset aria-label={title} className="flex flex-col gap-3 rounded-md border p-3">
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs font-medium text-muted-foreground">{title}</span>
        <div className="flex gap-1">
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Move ${title} up`} disabled={index === 0} onClick={() => onMove(-1)}>
            <ArrowUp aria-hidden />
          </Button>
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Move ${title} down`} disabled={index === count - 1} onClick={() => onMove(1)}>
            <ArrowDown aria-hidden />
          </Button>
          <Button type="button" variant="ghost" size="icon-xs" aria-label={`Remove ${title}`} onClick={onRemove}>
            <Trash2 aria-hidden />
          </Button>
        </div>
      </div>
      <div className="flex flex-wrap gap-3">
        <div className="flex w-48 flex-col gap-1.5">
          <Label htmlFor={`${id}-name`} className="text-xs">
            Name
          </Label>
          <Input
            id={`${id}-name`}
            value={variable.name}
            autoComplete="off"
            spellCheck={false}
            onChange={(e) => onChange({ name: e.target.value })}
            aria-invalid={!!message('name')}
            aria-describedby={describedBy('name')}
          />
          {error('name')}
        </div>
        <div className="flex w-48 flex-col gap-1.5">
          <Label htmlFor={`${id}-label`} className="text-xs">
            Label (optional)
          </Label>
          <Input
            id={`${id}-label`}
            value={variable.label}
            autoComplete="off"
            onChange={(e) => onChange({ label: e.target.value })}
            aria-invalid={!!message('label')}
            aria-describedby={describedBy('label')}
          />
          {error('label')}
        </div>
        <div className="flex flex-col gap-1.5">
          <Label htmlFor={`${id}-kind`} className="text-xs">
            Values
          </Label>
          <select
            id={`${id}-kind`}
            className={`${selectClass} h-9`}
            value={variable.kind}
            onChange={(e) => onChange({ kind: e.target.value as VariableKind })}
            aria-describedby={describedBy('kind')}
          >
            {(Object.keys(kindLabels) as VariableKind[]).map((kind) => (
              <option key={kind} value={kind}>
                {kindLabels[kind]}
              </option>
            ))}
          </select>
          {error('kind')}
        </div>
      </div>
      {variable.kind === 'list' && (
        <div className="flex flex-col gap-1.5">
          <Label htmlFor={`${id}-options`} className="text-xs">
            Options, one per line
          </Label>
          <Textarea
            id={`${id}-options`}
            value={variable.optionsText}
            rows={3}
            className="max-w-md font-mono text-xs"
            onChange={(e) => onChange({ optionsText: e.target.value })}
            aria-invalid={!!message('options')}
            aria-describedby={describedBy('options')}
          />
          {error('options')}
        </div>
      )}
      {variable.kind === 'query' && (
        <div className="flex flex-col gap-1.5">
          <span className="text-xs font-medium">Query</span>
          <QueryEditor
            label={`${title} query`}
            value={variable.query}
            onChange={(query) => onChange({ query })}
            onSubmit={() => undefined}
            error={null}
            invalid={!!message('query')}
            placeholder="select count(*) group by @Service"
            describedBy={[describedBy('query'), `${id}-query-hint`].filter(Boolean).join(' ')}
          />
          <p id={`${id}-query-hint`} className="text-xs text-muted-foreground">
            Its first column’s values (up to 100) are the choices; it may use the variables above this one.
          </p>
          {error('query')}
        </div>
      )}
      <div className="flex flex-wrap items-start gap-4">
        {choices && (
          <>
            <label className="flex items-center gap-2 text-sm">
              <input type="checkbox" className="size-4 accent-primary" checked={variable.multi} onChange={(e) => onChange({ multi: e.target.checked })} />
              Several values
            </label>
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                className="size-4 accent-primary"
                checked={variable.includeAll}
                onChange={(e) => onChange({ includeAll: e.target.checked })}
              />
              Offer All
            </label>
          </>
        )}
      </div>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor={`${id}-default`} className="text-xs">
          {variable.multi && choices ? 'Default values, one per line (optional)' : 'Default value (optional)'}
        </Label>
        {variable.multi && choices ? (
          <Textarea
            id={`${id}-default`}
            value={variable.defaultText}
            rows={2}
            className="max-w-md font-mono text-xs"
            onChange={(e) => onChange({ defaultText: e.target.value })}
            aria-invalid={!!message('default')}
            aria-describedby={[describedBy('default'), `${id}-default-hint`].filter(Boolean).join(' ')}
          />
        ) : (
          <Input
            id={`${id}-default`}
            className="max-w-md"
            value={variable.defaultText.split('\n')[0]}
            autoComplete="off"
            onChange={(e) => onChange({ defaultText: e.target.value })}
            aria-invalid={!!message('default')}
            aria-describedby={[describedBy('default'), `${id}-default-hint`].filter(Boolean).join(' ')}
          />
        )}
        <p id={`${id}-default-hint`} className="text-xs text-muted-foreground">
          {variable.kind === 'text'
            ? 'Empty: All, until a value is typed.'
            : variable.includeAll
              ? 'None: All.'
              : 'None: the first value.'}
        </p>
        {error('default')}
      </div>
    </fieldset>
  )
}
