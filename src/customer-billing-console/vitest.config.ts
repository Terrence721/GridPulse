import { defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test-setup.ts'],
    globals: true,
    coverage: {
      include: ['src/**/*'],
      exclude: ['src/test-setup.ts', 'src/vite-env.d.ts', '**/*.test.*', '**/*.d.ts'],
    },
  },
})
