import { Badge } from '@/components/ui/badge'

/** An event's level; errors stand out, warnings are amber. */
export function LevelBadge({ level }: { level: string }) {
  if (level === 'Error' || level === 'Fatal') return <Badge variant="destructive">{level}</Badge>
  if (level === 'Warning')
    return <Badge className="bg-amber-500/15 text-amber-700 dark:text-amber-400">{level}</Badge>
  return <Badge variant="outline">{level}</Badge>
}
