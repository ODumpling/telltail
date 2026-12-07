import { createFileRoute } from '@tanstack/react-router'
import { LoginPage } from '@/components/auth-pages'
import { safeRedirect } from '@/lib/auth'

/**
 * `error`: why single sign-on came back without a session: `denied`, `failed`, `busy` (too many SAML or Windows
 * sign-ins), `windows` (the browser didn't answer the Windows sign-in challenge) or `ntlm` (it used NTLM, which isn't
 * allowed).
 */
export type LoginSearch = { redirect?: string; error?: LoginError }

const loginErrors = ['denied', 'failed', 'busy', 'windows', 'ntlm'] as const

type LoginError = (typeof loginErrors)[number]

export const Route = createFileRoute('/login')({
  validateSearch: ({ redirect, error }: Record<string, unknown>): LoginSearch => {
    const target = safeRedirect(redirect)
    return {
      redirect: target,
      error: loginErrors.includes(error as LoginError) ? (error as LoginError) : undefined,
    }
  },
  component: LoginPage,
})
