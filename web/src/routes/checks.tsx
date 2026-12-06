import { createFileRoute } from '@tanstack/react-router'
import { HttpChecksPage } from '@/components/http-checks-page'

export const Route = createFileRoute('/checks')({
  component: HttpChecksPage,
})
