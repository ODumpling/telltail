import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Check, ChevronDown, EyeOff, RotateCcw } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuLabel, DropdownMenuSeparator, DropdownMenuTrigger } from '@/components/ui/dropdown-menu'
import { setErrorGroupStatus, type ErrorGroup, type ErrorGroupStatus } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** Occurrences per bucket as bars, scaled to the busiest; the label says the total. */
export function Sparkline({ trend, label, className }: { trend: readonly number[]; label: string; className?: string }) {
  const max = Math.max(1, ...trend)
  const width = Math.max(1, trend.length)
  return (
    <svg
      role="img"
      aria-label={label}
      viewBox={`0 0 ${width} 20`}
      preserveAspectRatio="none"
      className={className ?? 'h-6 w-32 text-destructive'}
    >
      {trend.map((count, i) =>
        count > 0 ? (
          // At least a sliver for any occurrence, so a single one shows.
          <rect key={i} x={i + 0.1} width={0.8} y={20 - Math.max(1.5, (count / max) * 20)} height={Math.max(1.5, (count / max) * 20)} fill="currentColor" />
        ) : null,
      )}
    </svg>
  )
}

/** A group's status, with regressed shown apart from plain unresolved. */
export function StatusBadge({ group }: { group: Pick<ErrorGroup, 'status' | 'regressed' | 'ignoredUntil'> }) {
  if (group.regressed) return <Badge variant="destructive">Regressed</Badge>
  if (group.status === 'resolved') return <Badge variant="secondary">Resolved</Badge>
  if (group.status === 'ignored')
    return (
      <Badge variant="outline" title={group.ignoredUntil ? `Until ${formatDateTime(group.ignoredUntil)}` : 'Until reopened'}>
        Ignored
      </Badge>
    )
  return <Badge variant="outline">Unresolved</Badge>
}

const ignoreFor = [
  { label: 'For 1 hour', ms: 60 * 60_000 },
  { label: 'For 24 hours', ms: 24 * 60 * 60_000 },
  { label: 'For 7 days', ms: 7 * 24 * 60 * 60_000 },
  { label: 'Until reopened', ms: null },
] as const

/**
 * Resolve, ignore or reopen (Editors; callers hide it from others). A resolved group regresses when it occurs
 * again; an ignored one stays out of the unresolved list until its end.
 */
export function StatusActions({ group, size = 'sm' }: { group: Pick<ErrorGroup, 'fingerprint' | 'status'>; size?: 'sm' | 'xs' }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [failed, setFailed] = useState(false)
  const change = useMutation({
    mutationFn: ({ status, ignoredUntil }: { status: ErrorGroupStatus; ignoredUntil?: string }) =>
      setErrorGroupStatus(group.fingerprint, status, ignoredUntil),
    onMutate: () => {
      if (mounted()) setFailed(false)
    },
    onError: () => mounted() && setFailed(true),
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['errors'] }),
  })
  const set = (status: ErrorGroupStatus, ignoredUntil?: string) => change.mutate({ status, ignoredUntil })

  return (
    <div className="flex items-center gap-2" onClick={(e) => e.stopPropagation()}>
      {group.status === 'unresolved' ? (
        <>
          <Button variant="outline" size={size} disabled={change.isPending} onClick={() => set('resolved')}>
            <Check aria-hidden />
            Resolve
          </Button>
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="outline" size={size} disabled={change.isPending}>
                <EyeOff aria-hidden />
                Ignore
                <ChevronDown aria-hidden />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end">
              <DropdownMenuLabel className="max-w-64 text-xs font-normal text-muted-foreground">
                Hidden from Unresolved; it comes back when the time is up.
              </DropdownMenuLabel>
              <DropdownMenuSeparator />
              {ignoreFor.map((o) => (
                <DropdownMenuItem
                  key={o.label}
                  onSelect={() => set('ignored', o.ms === null ? undefined : new Date(Date.now() + o.ms).toISOString())}
                >
                  {o.label}
                </DropdownMenuItem>
              ))}
            </DropdownMenuContent>
          </DropdownMenu>
        </>
      ) : (
        <Button variant="outline" size={size} disabled={change.isPending} onClick={() => set('unresolved')}>
          <RotateCcw aria-hidden />
          Reopen
        </Button>
      )}
      {failed && (
        <span role="alert" className="text-xs text-destructive">
          Couldn’t change the status. Try again.
        </span>
      )}
    </div>
  )
}
