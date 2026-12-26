import type { ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate } from '@tanstack/react-router'
import { Building2, KeyRound, ScrollText, ShieldCheck, ShieldUser } from 'lucide-react'
import { Shell, SignedInAs, type NavItem } from '@/components/app-shell'
import { authStateQuery, consoleLogout } from '@/lib/api'

const navItems: NavItem[] = [
  { to: '/tenants', label: 'Tenants', icon: Building2 },
  { to: '/tenants/super-admins', label: 'Super-admins', icon: ShieldUser },
  { to: '/tenants/access-tokens', label: 'Access tokens', icon: KeyRound },
  { to: '/tenants/audit-log', label: 'Audit log', icon: ScrollText },
]

const twoFactorItem: NavItem = { to: '/tenants/two-factor', label: 'Two-factor sign-in', icon: ShieldCheck }

/** The shell of the super-admins' console (`admin.<base domain>`): tenants and who manages them, nobody's events. */
export function ConsoleShell({ children }: { children: ReactNode }) {
  const { data } = useQuery(authStateQuery)
  const user = data?.console?.user
  // Single sign-on's super-admins have their identity provider's second factor; one who must set it up has nothing else yet.
  const items = user?.twoFactorSetupRequired ? [twoFactorItem] : user?.external ? navItems : [...navItems, twoFactorItem]
  return (
    <Shell items={items} exact account={<SignedInSuperAdmin />}>
      <div className="p-6">{children}</div>
    </Shell>
  )
}

function SignedInSuperAdmin() {
  const { data } = useQuery(authStateQuery)
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  if (!data?.console?.user) return null
  const { console } = data

  const signedOut = async () => {
    // Cached data is dropped at the next sign-in, as in the app's own shell.
    queryClient.setQueryData(authStateQuery.queryKey, { ...data, console: { ...console, user: null } })
    await navigate({ to: '/login' })
  }
  return <SignedInAs name={data.console.user.userName} role="Super-admin" signOut={consoleLogout} onSignedOut={signedOut} />
}
