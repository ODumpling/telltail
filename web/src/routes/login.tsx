import { createFileRoute } from '@tanstack/react-router'
import { LoginPage } from '@/components/auth-pages'
import { safeRedirect } from '@/lib/auth'

export type LoginSearch = { redirect?: string }

export const Route = createFileRoute('/login')({
  validateSearch: ({ redirect }: Record<string, unknown>): LoginSearch => {
    const target = safeRedirect(redirect)
    return target ? { redirect: target } : {}
  },
  component: LoginPage,
})
