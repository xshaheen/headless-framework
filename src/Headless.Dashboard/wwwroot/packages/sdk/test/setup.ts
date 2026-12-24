import { cleanup } from '@testing-library/react'
import { afterAll, afterEach } from 'vitest'

// Vitest runs without globals, so Testing Library cannot register its own cleanup.
afterEach(() => {
  cleanup()
})

// Recharts' Redux store queues each batched notification on an animation frame, with a 100 ms timer as a fallback that
// the frame cancels. Vitest closes jsdom after these hooks, which drops a pending frame and deletes the global
// cancelAnimationFrame, so a timer still queued then throws outside any test and fails the run. Frames run in the order
// they were requested, so once one more frame runs, every earlier one has cancelled its timer.
afterAll(async () => {
  await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()))
})

// jsdom 31.1 added matchMedia over a fixed 1024 px viewport, which is below the wide breakpoint, so every test that
// stubs nothing would lay out as a narrow window. Without matchMedia the layout reads as a desktop window, so a test
// that needs another width stubs it.
window.matchMedia = undefined as unknown as typeof window.matchMedia

// jsdom lays nothing out; React Aria scrolls the focused row or option into view.
if (!Element.prototype.scrollIntoView) {
  Element.prototype.scrollIntoView = () => undefined
}
