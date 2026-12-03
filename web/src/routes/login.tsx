import { createFileRoute } from '@tanstack/react-router'
import { LoginPage } from '@/components/auth-pages'
import { safeRedirect } from '@/lib/auth'

/** `error`: why single sign-on came back without a session (`denied` or `failed`). */
export type LoginSearch = { redirect?: string; error?: 'denied' | 'failed' }

export const Route = createFileRoute('/login')({
  validateSearch: ({ redirect, error }: Record<string, unknown>): LoginSearch => {
    const target = safeRedirect(redirect)
    return {
      ...(target ? { redirect: target } : {}),
      ...(error === 'denied' || error === 'failed' ? { error } : {}),
    }
  },
  component: LoginPage,
})
