import { createFileRoute } from '@tanstack/react-router'
import { ConsoleTokensPage } from '@/components/access-tokens-page'

export const Route = createFileRoute('/tenants/access-tokens')({ component: ConsoleTokensPage })
