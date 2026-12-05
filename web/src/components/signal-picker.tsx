import { useId } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Filter } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { signalsQuery, type Signal } from '@/lib/api'
import { arrangeSignals, describeSignals, maxSelectedSignals, toggleSignalId } from '@/lib/signals'

/**
 * Checkboxes for every signal, ungrouped ones first, then under each group's heading: checked signals in one group
 * match any of them, the groups (and each ungrouped signal) all of them. At most {@link maxSelectedSignals} can be
 * checked. Ids with no signal (deleted meanwhile) stay selected until unchecked elsewhere, so nothing changes silently.
 */
export function SignalChecklist({
  signals,
  selected,
  onChange,
  label,
}: {
  signals: Signal[]
  selected: number[]
  onChange: (ids: number[]) => void
  label: string
}) {
  const id = useId()
  const { ungrouped, groups } = arrangeSignals(signals)
  const full = selected.length >= maxSelectedSignals
  const box = (signal: Signal) => {
    const checked = selected.includes(signal.id)
    return (
      <li key={signal.id}>
        <label className="flex items-center gap-2 text-sm" title={signal.filter}>
          <input
            type="checkbox"
            className="size-4 shrink-0 accent-primary"
            checked={checked}
            disabled={full && !checked}
            onChange={() => onChange(toggleSignalId(selected, signal.id))}
          />
          <span className="truncate">{signal.title}</span>
        </label>
      </li>
    )
  }

  return (
    <div role="group" aria-label={label} className="flex flex-col gap-2">
      {ungrouped.length > 0 && <ul className="flex flex-col gap-1">{ungrouped.map(box)}</ul>}
      {groups.map((group) => (
        <section key={group.key} aria-labelledby={`${id}-${group.key}`} className="flex flex-col gap-1">
          <h4 id={`${id}-${group.key}`} className="text-xs font-medium text-muted-foreground">
            {group.name}
          </h4>
          <ul className="flex flex-col gap-1">{group.signals.map(box)}</ul>
        </section>
      ))}
      {full && (
        <p className="text-xs text-muted-foreground">{maxSelectedSignals} signals selected, the most that combine. Clear one to choose another.</p>
      )}
    </div>
  )
}

/**
 * A button that opens {@link SignalChecklist} in a popover (the dashboard toolbar); its label says how the selected
 * signals combine.
 */
export function SignalPicker({ selected, onChange }: { selected: number[]; onChange: (ids: number[]) => void }) {
  const { data: signals, isPending, isError } = useQuery(signalsQuery)
  const combination = signals ? describeSignals(signals.filter((s) => selected.includes(s.id))) : undefined

  return (
    <Popover>
      <PopoverTrigger asChild>
        <Button variant="outline" size="sm" className="max-w-72" title={combination ? `Signals: ${combination}` : 'Narrow every panel by signals'}>
          <Filter aria-hidden />
          <span className="truncate">{selected.length === 0 ? 'Signals' : (combination ?? `${selected.length} signals`)}</span>
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="flex max-h-96 w-72 flex-col gap-2 overflow-y-auto">
        <p className="text-sm font-medium">Narrow every panel by</p>
        {isPending ? (
          <p className="text-sm text-muted-foreground">Loading signals…</p>
        ) : isError ? (
          <p className="text-sm text-destructive">Couldn’t load signals.</p>
        ) : signals.length === 0 ? (
          <p className="text-sm text-muted-foreground">No signals yet. Save one from the Events page.</p>
        ) : (
          <SignalChecklist signals={signals} selected={selected} onChange={onChange} label="Signals" />
        )}
        {selected.length > 0 && (
          <Button variant="ghost" size="sm" className="self-start" onClick={() => onChange([])}>
            Clear signals
          </Button>
        )}
      </PopoverContent>
    </Popover>
  )
}
