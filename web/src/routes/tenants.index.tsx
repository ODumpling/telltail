import { createFileRoute } from '@tanstack/react-router'
import { TenantsPage } from '@/components/tenants-page'

/** The super-admins' console, on its own host: the root route sends every other host away from here. */
export const Route = createFileRoute('/tenants/')({ component: TenantsPage })
