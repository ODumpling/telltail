import { useId, useState, type ReactNode } from 'react'
import { Plus, Trash2 } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import {
  panelColorNames,
  panelMaxColors,
  panelMaxThresholds,
  panelMaxUnitLength,
  type PanelOptions,
  type PanelThreshold,
  type PanelVisualization,
} from '@/lib/api'
import { compactOptions, cssColor, defaultLimit } from '@/lib/panels'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

/** Which settings each visualization reads. `colors`: several (one per series), or `color`: only the first. */
const settings: Record<PanelVisualization, readonly string[]> = {
  chart: ['colors'],
  table: [],
  value: ['unit', 'thresholds'],
  pie: ['donut', 'limit', 'colors'],
  bar: ['orientation', 'limit', 'color', 'thresholds'],
  heatmap: ['color'],
  gauge: ['min', 'max', 'unit', 'color', 'thresholds'],
  map: ['color'],
}

/** Default colours for new threshold steps, in order. */
const stepColors = ['green', 'yellow', 'red', 'orange', 'purple']

/**
 * The drawing options a panel's visualization reads (colours, thresholds, a gauge's range, ...). Every setting is
 * kept when the visualization changes, so switching back restores them. `errors` are keyed like the server's, under
 * the panel's `options` (`limit`, `thresholds[1].value`).
 */
export function PanelOptionsEditor({
  visualization,
  options,
  onChange,
  errors,
  panel,
}: {
  visualization: PanelVisualization
  options: PanelOptions | null | undefined
  onChange: (options: PanelOptions | null) => void
  errors: Record<string, string>
  /** Names the panel in labels (`Panel 2`). */
  panel: string
}) {
  const id = useId()
  const uses = settings[visualization]
  if (uses.length === 0) return null
  const set = (changes: Partial<PanelOptions>) => onChange(compactOptions({ ...options, ...changes }))
  const colors = options?.colors ?? []
  const thresholds = options?.thresholds ?? []
  const error = (field: string) =>
    errors[field] ? (
      <p id={`${id}-${field}-error`} className="text-xs text-destructive">
        {errors[field]}
      </p>
    ) : null
  const describedBy = (field: string) => (errors[field] ? `${id}-${field}-error` : undefined)
  const listErrors = (prefix: string) =>
    Object.entries(errors)
      .filter(([key]) => key === prefix || key.startsWith(`${prefix}[`))
      .map(([key, message]) => (
        <p key={key} className="text-xs text-destructive">
          {message}
        </p>
      ))

  return (
    <fieldset className="flex flex-col gap-2 rounded-md border border-dashed p-2">
      <legend className="px-1 text-xs font-medium">Options</legend>
      <div className="flex flex-wrap items-end gap-2">
        {uses.includes('donut') && (
          <label className="flex h-9 items-center gap-2 text-sm">
            <input type="checkbox" checked={!!options?.donut} onChange={(e) => set({ donut: e.target.checked || null })} />
            Donut
          </label>
        )}
        {uses.includes('orientation') && (
          <Field id={`${id}-orientation`} label="Bars">
            <select
              id={`${id}-orientation`}
              className={selectClass}
              value={options?.orientation ?? 'horizontal'}
              onChange={(e) => set({ orientation: e.target.value === 'vertical' ? 'vertical' : null })}
            >
              <option value="horizontal">Horizontal</option>
              <option value="vertical">Vertical</option>
            </select>
          </Field>
        )}
        {uses.includes('limit') && (
          <Field id={`${id}-limit`} label="Categories">
            <NumberInput
              id={`${id}-limit`}
              value={options?.limit ?? null}
              placeholder={String(defaultLimit[visualization as keyof typeof defaultLimit] ?? '')}
              onChange={(limit) => set({ limit })}
              describedBy={describedBy('limit')}
            />
          </Field>
        )}
        {uses.includes('min') && (
          <Field id={`${id}-min`} label="Minimum">
            <NumberInput id={`${id}-min`} value={options?.min ?? null} placeholder="0" onChange={(min) => set({ min })} describedBy={describedBy('min')} />
          </Field>
        )}
        {uses.includes('max') && (
          <Field id={`${id}-max`} label="Maximum">
            <NumberInput id={`${id}-max`} value={options?.max ?? null} placeholder="Auto" onChange={(max) => set({ max })} describedBy={describedBy('max')} />
          </Field>
        )}
        {uses.includes('unit') && (
          <Field id={`${id}-unit`} label="Unit">
            <Input
              id={`${id}-unit`}
              className="w-24"
              value={options?.unit ?? ''}
              maxLength={panelMaxUnitLength}
              placeholder="ms, %"
              autoComplete="off"
              onChange={(e) => set({ unit: e.target.value || null })}
              aria-describedby={describedBy('unit')}
            />
          </Field>
        )}
        {uses.includes('color') && (
          <Field id={`${id}-color`} label="Colour">
            <ColorPicker
              id={`${id}-color`}
              label={`${panel} colour`}
              value={colors[0] ?? null}
              allowDefault
              onChange={(color) => set({ colors: color ? [color, ...colors.slice(1)] : colors.slice(1) })}
            />
          </Field>
        )}
      </div>
      {error('limit')}
      {error('min')}
      {error('max')}
      {error('unit')}
      {error('orientation')}

      {uses.includes('colors') && (
        <div className="flex flex-col gap-1.5">
          <span className="text-xs font-medium">Series colours</span>
          {colors.length === 0 && <p className="text-xs text-muted-foreground">The default palette, in order.</p>}
          {colors.map((color, i) => (
            <div key={i} className="flex items-center gap-2">
              <ColorPicker
                id={`${id}-series-${i}`}
                label={`${panel} series ${i + 1} colour`}
                value={color}
                onChange={(next) => set({ colors: colors.map((c, j) => (j === i ? next! : c)) })}
              />
              <Button
                type="button"
                variant="ghost"
                size="icon-xs"
                aria-label={`Remove series ${i + 1} colour`}
                onClick={() => set({ colors: colors.filter((_, j) => j !== i) })}
              >
                <Trash2 aria-hidden />
              </Button>
            </div>
          ))}
          {colors.length < panelMaxColors && (
            <Button
              type="button"
              variant="ghost"
              size="sm"
              className="self-start"
              onClick={() => set({ colors: [...colors, panelColorNames[colors.length % panelColorNames.length]] })}
            >
              <Plus aria-hidden />
              Add colour
            </Button>
          )}
          {listErrors('colors')}
        </div>
      )}
      {uses.includes('color') && listErrors('colors')}

      {uses.includes('thresholds') && (
        <div className="flex flex-col gap-1.5">
          <span className="text-xs font-medium">Thresholds</span>
          {thresholds.length === 0 && <p className="text-xs text-muted-foreground">None: values take the panel’s colour.</p>}
          {thresholds.map((threshold, i) => (
            <div key={i} className="flex flex-wrap items-center gap-2">
              <span aria-hidden className="text-xs font-medium">
                From
              </span>
              <NumberInput
                id={`${id}-threshold-${i}`}
                label={`${panel} threshold ${i + 1} value`}
                value={threshold.value}
                onChange={(value) => set({ thresholds: replace(thresholds, i, { ...threshold, value: value ?? 0 }) })}
              />
              <ColorPicker
                id={`${id}-threshold-${i}-color`}
                label={`${panel} threshold ${i + 1} colour`}
                value={threshold.color}
                onChange={(color) => set({ thresholds: replace(thresholds, i, { ...threshold, color: color! }) })}
              />
              <Button
                type="button"
                variant="ghost"
                size="icon-xs"
                aria-label={`Remove threshold ${i + 1}`}
                onClick={() => set({ thresholds: thresholds.filter((_, j) => j !== i) })}
              >
                <Trash2 aria-hidden />
              </Button>
            </div>
          ))}
          {thresholds.length < panelMaxThresholds && (
            <Button
              type="button"
              variant="ghost"
              size="sm"
              className="self-start"
              onClick={() => {
                const last = thresholds.at(-1)
                const value = last ? last.value + Math.max(1, Math.abs(last.value)) : 0
                set({ thresholds: [...thresholds, { value, color: stepColors[thresholds.length % stepColors.length] }] })
              }}
            >
              <Plus aria-hidden />
              Add threshold
            </Button>
          )}
          {listErrors('thresholds')}
        </div>
      )}
    </fieldset>
  )
}

const replace = (list: PanelThreshold[], index: number, item: PanelThreshold) => list.map((t, i) => (i === index ? item : t))

function Field({ id, label, children }: { id: string; label: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id} className="text-xs">
        {label}
      </Label>
      {children}
    </div>
  )
}

const parse = (text: string) => (text.trim() === '' ? null : Number(text))

/** A number field that keeps what's typed (`-`, `1e`) while it isn't a number yet; empty is null. */
function NumberInput({
  id,
  label,
  value,
  onChange,
  placeholder,
  describedBy,
}: {
  id: string
  label?: string
  value: number | null
  onChange: (value: number | null) => void
  placeholder?: string
  describedBy?: string
}) {
  const [text, setText] = useState(value === null ? '' : String(value))
  const [shown, setShown] = useState(value)
  // Changed from outside (a row removed above, a reload): show the new value.
  if (value !== shown) {
    setShown(value)
    if (parse(text) !== value) setText(value === null ? '' : String(value))
  }
  const parsed = parse(text)
  return (
    <Input
      id={id}
      type="text"
      inputMode="decimal"
      className="w-24"
      value={text}
      placeholder={placeholder}
      aria-label={label}
      aria-invalid={parsed !== null && !Number.isFinite(parsed) ? true : undefined}
      aria-describedby={describedBy}
      autoComplete="off"
      onChange={(e) => {
        setText(e.target.value)
        const next = parse(e.target.value)
        if (next === null || Number.isFinite(next)) {
          setShown(next)
          onChange(next)
        }
      }}
    />
  )
}

/** A palette colour (with its light and dark variants), or a custom one; `allowDefault` adds "Default" (null). */
function ColorPicker({
  id,
  label,
  value,
  onChange,
  allowDefault = false,
}: {
  id: string
  label: string
  value: string | null
  onChange: (color: string | null) => void
  allowDefault?: boolean
}) {
  const named = value !== null && (panelColorNames as readonly string[]).includes(value)
  const choice = value === null ? '' : named ? value : 'custom'
  return (
    <span className="flex items-center gap-1.5">
      <span aria-hidden className="size-4 shrink-0 rounded-sm border" style={{ background: value ? cssColor(value) : 'var(--series-1)' }} />
      <select
        id={id}
        aria-label={label}
        className={selectClass}
        value={choice}
        onChange={(e) => {
          const next = e.target.value
          onChange(next === '' ? null : next === 'custom' ? (value && !named ? value : '#257de0') : next)
        }}
      >
        {allowDefault && <option value="">Default</option>}
        {panelColorNames.map((name) => (
          <option key={name} value={name}>
            {name[0].toUpperCase() + name.slice(1)}
          </option>
        ))}
        <option value="custom">Custom…</option>
      </select>
      {choice === 'custom' && (
        <input
          type="color"
          aria-label={`${label} (custom)`}
          className="h-9 w-10 cursor-pointer rounded-md border bg-transparent p-1"
          value={value!}
          onChange={(e) => onChange(e.target.value)}
        />
      )}
    </span>
  )
}
