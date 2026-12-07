import { useId, useState } from 'react'
import { Clock } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import {
  describeTimeRange,
  fromLocalInput,
  rangePresets,
  resolveTimeRange,
  toLocalInput,
  type TimeRange,
} from '@/lib/time-range'

/**
 * Relative presets (incl. all time, unless `allTime` is false) plus an absolute from/to form, in a popover. Without a
 * range, the button says `emptyLabel` (by default, all time).
 */
export function TimeRangePicker({
  value,
  onChange,
  allTime = true,
  emptyLabel,
}: {
  value: TimeRange
  onChange: (range: TimeRange) => void
  allTime?: boolean
  emptyLabel?: string
}) {
  const [open, setOpen] = useState(false)
  const choose = (range: TimeRange) => {
    onChange(range)
    setOpen(false)
  }
  const isAll = !value.range && !value.from && !value.to
  const label = isAll && emptyLabel !== undefined ? emptyLabel : describeTimeRange(value)

  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button variant="outline" size="sm" aria-label={`Time range: ${label}`}>
          <Clock aria-hidden />
          {label}
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="flex w-80 flex-col gap-4">
        <div role="group" aria-label="Relative ranges" className="grid grid-cols-2 gap-1">
          {allTime && (
            <PresetButton pressed={isAll} onClick={() => choose({})}>
              All time
            </PresetButton>
          )}
          {rangePresets.map((preset) => (
            <PresetButton key={preset.key} pressed={value.range === preset.key} onClick={() => choose({ range: preset.key })}>
              {preset.label}
            </PresetButton>
          ))}
        </div>
        <AbsoluteRangeForm value={value} onApply={choose} />
      </PopoverContent>
    </Popover>
  )
}

function PresetButton({ pressed, onClick, children }: { pressed: boolean; onClick: () => void; children: string }) {
  return (
    <Button
      type="button"
      variant={pressed ? 'secondary' : 'ghost'}
      size="sm"
      className="justify-start"
      aria-pressed={pressed}
      onClick={onClick}
    >
      {children}
    </Button>
  )
}

function AbsoluteRangeForm({ value, onApply }: { value: TimeRange; onApply: (range: TimeRange) => void }) {
  // Start from the current bounds; a relative range shows what it means right now.
  const [initial] = useState(() => resolveTimeRange(value))
  const [from, setFrom] = useState(toLocalInput(initial.from))
  const [to, setTo] = useState(toLocalInput(initial.to))
  const [error, setError] = useState<string | null>(null)
  const errorId = useId()

  return (
    <form
      aria-label="Absolute range"
      className="flex flex-col gap-3 border-t pt-4"
      onSubmit={(e) => {
        e.preventDefault()
        const range = { from: fromLocalInput(from), to: fromLocalInput(to) }
        if (range.from && range.to && range.from >= range.to) {
          setError('Start must be before end.')
          return
        }
        onApply({ ...(range.from && { from: range.from }), ...(range.to && { to: range.to }) })
      }}
    >
      <TimeField label="From" value={from} onChange={setFrom} errorId={error ? errorId : undefined} />
      <TimeField label="To" value={to} onChange={setTo} errorId={error ? errorId : undefined} />
      {error && (
        <p id={errorId} role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
      <Button type="submit" size="sm">
        Apply range
      </Button>
    </form>
  )
}

function TimeField({
  label,
  value,
  onChange,
  errorId,
}: {
  label: string
  value: string
  onChange: (value: string) => void
  errorId?: string
}) {
  const id = useId()
  return (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      <Input
        id={id}
        type="datetime-local"
        value={value}
        onChange={(e) => onChange(e.target.value)}
        aria-invalid={errorId ? true : undefined}
        aria-describedby={errorId}
      />
    </div>
  )
}
