import { defineConfig } from 'vitest/config'

export default defineConfig({
  test: {
    name: 'notifications',
    include: ['test/**/*.test.{ts,tsx}'],
    environment: 'jsdom',
    setupFiles: ['test/setup.ts'],
  },
})
