import { createFileRoute } from '@tanstack/react-router'
import { HttpChecksPage } from '@/components/http-checks-page'
import { AccessGate } from '@/components/role-gate'

export const Route = createFileRoute('/checks')({
  // Check results are events too: hidden from a user whose access policy filters events.
  component: () => (
    <AccessGate need="unfiltered">
      <HttpChecksPage />
    </AccessGate>
  ),
})
