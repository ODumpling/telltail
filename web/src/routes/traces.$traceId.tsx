import { createFileRoute } from '@tanstack/react-router'
import { TracePage } from '@/components/trace-page'

export const Route = createFileRoute('/traces/$traceId')({
  component: function TraceRoute() {
    const { traceId } = Route.useParams()
    // Keyed so the selected span resets when another trace opens.
    return <TracePage key={traceId} traceId={traceId} />
  },
})
