import '@testing-library/jest-dom/vitest'
import { cleanup } from '@testing-library/react'
import { afterEach, vi } from 'vitest'
import { detachRenderedRouters } from './rendered-routers'

// jsdom lacks scrollTo; the router calls it on navigation.
window.scrollTo = () => {}

afterEach(async () => {
  cleanup()
  detachRenderedRouters()
  // react-query hands its observers' updates to React on a 0 ms timer, which unmount doesn't cancel;
  // let those run now, while jsdom still has a `window`, rather than after the file's teardown (#302).
  if (!vi.isFakeTimers()) await new Promise((resolve) => setTimeout(resolve, 0))
  vi.unstubAllGlobals()
})

// jsdom has no layout; give scroll containers a viewport so virtual lists render rows.
Object.defineProperty(HTMLElement.prototype, 'clientHeight', { configurable: true, get: () => 800 })
Object.defineProperty(HTMLElement.prototype, 'clientWidth', { configurable: true, get: () => 1200 })

// CodeMirror measures text ranges; jsdom has no layout, so report empty boxes.
Range.prototype.getClientRects = () => ({ length: 0, item: () => null, [Symbol.iterator]: [][Symbol.iterator] }) as unknown as DOMRectList
Range.prototype.getBoundingClientRect = () => new DOMRect()
