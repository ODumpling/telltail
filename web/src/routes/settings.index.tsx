import { createFileRoute, redirect } from '@tanstack/react-router'
import { authStateQuery } from '@/lib/api'
import { accessAllows, hasRole } from '@/lib/auth'
import { settingsSections } from '@/lib/settings'

export const Route = createFileRoute('/settings/')({
  // The first section the user's role (and access policies) can use.
  beforeLoad: async ({ context }) => {
    const auth = await context.queryClient.ensureQueryData(authStateQuery).catch(() => null)
    const section = settingsSections.find(({ minimum, need }) => hasRole(auth, minimum) && (!need || accessAllows(auth, need))) ?? settingsSections[settingsSections.length - 1]
    throw redirect({ to: section.to })
  },
})
