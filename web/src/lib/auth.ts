/** Pages shown without the app shell, to signed-out users. */
export const publicPaths = ['/login', '/setup']

/** Only same-app paths are followed after sign-in; anything else (other origins, `//host`) goes home. */
export function safeRedirect(target: unknown): string | undefined {
  if (typeof target !== 'string' || !target.startsWith('/') || target.startsWith('//') || target.startsWith('/\\')) return undefined
  return target === '/' || target.startsWith('/login') || target.startsWith('/setup') ? undefined : target
}
