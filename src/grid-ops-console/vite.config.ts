import { defineConfig, loadEnv } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

// base: the public root the built bundle is served from. Defaults to '/' (the
// app lives at the host root, which is what the dev server, the e2e suite
// (E2E_CONSOLE_URL defaults to http://localhost:5107), and the Dockerfile's
// nginx `location /` all assume) - so nothing about the dev or test layout
// changes unless BASE_PATH is deliberately set.
//
// Set BASE_PATH to serve the bundle under a prefix instead, e.g.
// `BASE_PATH=/console yarn build`. Vite bakes that prefix into the asset URLs in
// index.html at build time, and the same value must drive the matching
// `location ${BASE_PATH}/` block in nginx.conf.template, so the Dockerfile takes
// BASE_PATH as a build arg. Trailing slashes are normalized away first because
// Vite requires base to both start and end with exactly one.
const baseInput = process.env.BASE_PATH ?? ''
const base = baseInput.replace(/^\/+|\/+$/g, '')
const basePath = base ? `/${base}/` : '/'

export default defineConfig(({ command, mode }) => {
  const env = loadEnv(mode, process.cwd(), '')

  // Warn when a *build* ships without build-time URLs: the runtime fallbacks
  // (gatewayApi.ts -> :5106, oidcConfig.ts -> :7105) only make sense for a
  // local dev layout. Aspire's dev server always has both injected, and the
  // e2e suite discovers them from the served module, so only a standalone
  // `yarn build` reaches here with neither set.
  if (command === 'build' && !env.VITE_GATEWAY_URL && !env.VITE_IDENTITY_URL) {
    console.warn(
      'grid-ops-console: building without VITE_GATEWAY_URL or VITE_IDENTITY_URL — ' +
        'the bundled app will fall back to the localhost dev addresses at runtime.',
    )
  }

  return {
    base: basePath,
    plugins: [react(), tailwindcss()],
    server: {
      port: 5107,
      strictPort: true,
      // Allow ops.localhost for hostname-isolated dev runs
      ...(command === 'serve' && {
        allowedHosts: ['.localhost', '.127.0.0.1', 'host.docker.internal'],
      }),
    },
  }
})
