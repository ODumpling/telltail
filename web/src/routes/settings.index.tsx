import { createFileRoute, redirect } from '@tanstack/react-router'
import { authStateQuery } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { settingsSections } from '@/lib/settings'

export const Route = createFileRoute('/settings/')({
  // The first section the user's role can use.
  beforeLoad: async ({ context }) => {
    const auth = await context.queryClient.ensureQueryData(authStateQuery).catch(() => null)
    const section = settingsSections.find(({ minimum }) => hasRole(auth, minimum)) ?? settingsSections[settingsSections.length - 1]
    throw redirect({ to: section.to })
  },
})
