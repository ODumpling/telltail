import { useState } from 'react'
import { Download } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuLabel, DropdownMenuSeparator, DropdownMenuTrigger } from '@/components/ui/dropdown-menu'
import type { ExportOption } from '@/lib/export'
import { useMounted } from '@/lib/use-mounted'

/**
 * An **Export** menu of download formats. `onExport` may be async (a server download): the button shows progress
 * meanwhile and a failure shows `errorMessage(error)` beside it. `compact` is an icon button, for panel headers.
 */
export function ExportMenu<F extends string>({
  options,
  onExport,
  note,
  label = 'Export',
  compact = false,
  disabled = false,
  errorMessage = () => 'Couldn’t export. Try again.',
}: {
  options: ExportOption<F>[]
  onExport: (format: F) => void | Promise<void>
  note?: string
  label?: string
  compact?: boolean
  disabled?: boolean
  errorMessage?: (error: Error) => string
}) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const mounted = useMounted()

  async function run(format: F) {
    setBusy(true)
    setError(null)
    try {
      await onExport(format)
    } catch (e) {
      if (mounted()) setError(errorMessage(e instanceof Error ? e : new Error(String(e))))
    } finally {
      if (mounted()) setBusy(false)
    }
  }

  return (
    <div className="flex min-w-0 items-center gap-2">
      {error && (
        <p role="alert" className="truncate text-xs text-destructive" title={error}>
          {error}
        </p>
      )}
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          {compact ? (
            <Button variant="ghost" size="icon-xs" aria-label={label} title={label} disabled={disabled || busy}>
              <Download aria-hidden />
            </Button>
          ) : (
            <Button variant="outline" size="sm" disabled={disabled || busy}>
              <Download aria-hidden />
              {busy ? 'Exporting…' : label}
            </Button>
          )}
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end">
          {note && (
            <>
              <DropdownMenuLabel className="max-w-64 text-xs font-normal text-muted-foreground">{note}</DropdownMenuLabel>
              <DropdownMenuSeparator />
            </>
          )}
          {options.map((o) => (
            <DropdownMenuItem key={o.format} onSelect={() => void run(o.format)}>
              {o.label}
            </DropdownMenuItem>
          ))}
        </DropdownMenuContent>
      </DropdownMenu>
    </div>
  )
}
