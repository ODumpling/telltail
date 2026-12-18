import { createFileRoute } from '@tanstack/react-router'
import { SuperAdminsPage } from '@/components/super-admins-page'

export const Route = createFileRoute('/tenants/super-admins')({ component: SuperAdminsPage })
