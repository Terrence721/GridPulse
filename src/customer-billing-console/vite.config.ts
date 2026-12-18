import { defineConfig, loadEnv } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

// base: the public root the built bundle is served from. Defaults to '/' (the
// app lives at the host root, which is what the dev server and the Dockerfile's
// nginx `location /` all assume) - so nothing about the dev or test layout
// changes unless BASE_PATH is deliberately set.
//
// Set BASE_PATH to serve the bundle under a prefix instead, e.g.
// `BASE_PATH=/customer yarn build`. Vite bakes that prefix into the asset URLs in
// index.html at build time, and the same value must drive the matching
// `location ${BASE_PATH}/` block in default.conf.template, so the Dockerfile takes
// BASE_PATH as a build arg. Trailing slashes are normalized away first because
// Vite requires base to both start and end with exactly one.
const baseInput = process.env.BASE_PATH ?? ''
const base = baseInput.replace(/^\/+|\/+$/g, '')
const basePath = base ? `/${base}/` : '/'

export default defineConfig(({ command, mode }) => {
  const env = loadEnv(mode, process.cwd(), '')

  // Warn when a *build* ships without build-time URLs: the runtime fallbacks
  // (customerApi.ts -> :5108, oidcConfig.ts -> :7105/:5109) only make sense
  // for a local dev layout. Aspire's dev server always has them injected,
  // so only a standalone `yarn build` reaches here with none set.
  if (command === 'build' && !env.VITE_GATEWAY_URL && !env.VITE_IDENTITY_URL) {
    console.warn(
      'customer-billing-console: building without VITE_GATEWAY_URL or VITE_IDENTITY_URL — ' +
        'the bundled app will fall back to the localhost dev addresses at runtime.',
    )
  }

  return {
    base: basePath,
    plugins: [react(), tailwindcss()],
    server: {
      port: 5109,
      strictPort: true,
      // Allow billing.localhost for hostname-isolated dev runs
      ...(command === 'serve' && {
        allowedHosts: ['.localhost', '.127.0.0.1', 'host.docker.internal'],
      }),
    },
  }
})
