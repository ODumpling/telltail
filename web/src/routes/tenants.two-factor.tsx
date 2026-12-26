import { createFileRoute } from '@tanstack/react-router'
import { TwoFactorPage } from '@/components/two-factor-page'

export const Route = createFileRoute('/tenants/two-factor')({ component: TwoFactorPage })
