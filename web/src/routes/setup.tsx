import { createFileRoute } from '@tanstack/react-router'
import { SetupPage } from '@/components/auth-pages'

export const Route = createFileRoute('/setup')({
  component: SetupPage,
})
