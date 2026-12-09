// The tests run in Node; the app's types leave out Node's globals.
type RejectionListener = (reason: unknown) => void
const node = (globalThis as unknown as { process: { on(event: 'unhandledRejection', listener: RejectionListener): void; off(event: 'unhandledRejection', listener: RejectionListener): void } }).process

/**
 * Runs `settle` (which resolves or rejects something an unmounted component was waiting on) the way it would run
 * after a test file's teardown, with no jsdom `window`, and returns the unhandled rejections it led to. A state setter
 * called after unmount reads `window.event` and throws one (#306). Puts back only `window`: the test's other stubs
 * (`fetch`, `navigator`) stay.
 */
export async function settleWithoutWindow(settle: () => void): Promise<unknown[]> {
  const errors: unknown[] = []
  const record = (error: unknown) => errors.push(error)
  const window = Object.getOwnPropertyDescriptor(globalThis, 'window')
  node.on('unhandledRejection', record)
  Object.defineProperty(globalThis, 'window', { value: undefined, configurable: true, writable: true })
  try {
    settle()
    // Node reports a rejection nobody handled once the microtasks have run; a timer runs after that.
    await new Promise((resolve) => setTimeout(resolve, 0))
  } finally {
    if (window) Object.defineProperty(globalThis, 'window', window)
    else delete (globalThis as { window?: unknown }).window
    node.off('unhandledRejection', record)
  }
  return errors
}
