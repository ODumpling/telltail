import { createFileRoute } from '@tanstack/react-router'
import { ConsoleAuditPage } from '@/components/audit-log-page'

export const Route = createFileRoute('/tenants/audit-log')({ component: ConsoleAuditPage })
