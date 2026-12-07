import { createFileRoute } from '@tanstack/react-router'
import { LoginPage } from '@/components/auth-pages'
import { safeRedirect } from '@/lib/auth'

/** `error`: why single sign-on came back without a session (`denied`, `failed`, or `busy`: too many SAML sign-ins). */
export type LoginSearch = { redirect?: string; error?: 'denied' | 'failed' | 'busy' }

export const Route = createFileRoute('/login')({
  validateSearch: ({ redirect, error }: Record<string, unknown>): LoginSearch => {
    const target = safeRedirect(redirect)
    return {
      ...(target ? { redirect: target } : {}),
      ...(error === 'denied' || error === 'failed' || error === 'busy' ?{ error } : {}),
    }
  },
  component: LoginPage,
})
