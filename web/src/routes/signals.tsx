import { createFileRoute, redirect } from '@tanstack/react-router'

/** Signals live in the Events sidebar; old links land there. */
export const Route = createFileRoute('/signals')({
  beforeLoad: () => {
    throw redirect({ to: '/events' })
  },
})
