import { cleanup } from '@testing-library/react'
import { afterEach } from 'vitest'

// Vitest runs without globals, so Testing Library cannot register its own cleanup.
afterEach(() => {
  cleanup()
  document.documentElement.removeAttribute('data-theme')
})

// jsdom 31.1 added matchMedia over a fixed 1024 px viewport, which is below the wide breakpoint, so every test that
// stubs nothing would lay out as a narrow window. Without matchMedia the layout reads as a desktop window, so a test
// that needs another width stubs it.
window.matchMedia = undefined as unknown as typeof window.matchMedia

// jsdom lays nothing out; React Aria scrolls the focused row or option into view.
if (!Element.prototype.scrollIntoView) {
  Element.prototype.scrollIntoView = () => undefined
}
