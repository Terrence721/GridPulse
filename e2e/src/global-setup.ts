// Global setup: wait for the already-running console dev server, discover the
// per-session Identity + Gateway ports it was configured with, and verify
// OIDC discovery. Ports are read from the Vite-transformed oidcConfig.ts the
// console serves, so nothing here is hardcoded to a session.

async function fetchTextWithRetry(
  url: string,
  timeoutMs: number,
  label: string,
): Promise<string | undefined> {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    try {
      const res = await fetch(url, { cache: 'no-store' })
      if (res.ok) {
        return await res.text()
      }
    } catch {
      // Not reachable yet; keep waiting until the deadline.
    }
    await new Promise((r) => setTimeout(r, 1_000))
  }
  throw new Error(`Console did not become healthy (could not fetch ${label} from ${url}) within ${timeoutMs}ms`)
}

async function verifyOidcDiscovery(identityUrl: string): Promise<void> {
  try {
    const res = await fetch(`${identityUrl}/.well-known/openid-configuration`, { cache: 'no-store' })
    if (!res.ok) {
      throw new Error(`OIDC discovery at ${identityUrl} returned HTTP ${res.status}`)
    }
  } catch (error) {
    throw new Error(`Identity at ${identityUrl} is not reachable: ${(error as Error).message}`)
  }
}

export default async function setup() {
  const consoleUrl = (process.env.E2E_CONSOLE_URL ?? 'http://localhost:5107').replace(/\/$/, '')
  const timeoutMs = Number(process.env.E2E_CONSOLE_READY_TIMEOUT_MS ?? 120_000)

  // 1) Wait for the console to be up.
  const root = await fetchTextWithRetry(`${consoleUrl}/`, timeoutMs, 'the console root page')
  if (root === undefined) {
    throw new Error('Console root fetch timed out')
  }

  // 2) Discover the Identity + Gateway URLs from the Vite-transformed oidcConfig
  //    module. The transformed source carries an `import.meta.env` literal with
  //    every VITE_* value, so both URLs are readable here with no hardcoding.
  const oidcSource = await fetchTextWithRetry(
    `${consoleUrl}/src/auth/oidcConfig.ts`,
    10_000,
    'the served oidcConfig module',
  )
  const envBlock = oidcSource?.match(/import\.meta\.env\s*=\s*(\{[\s\S]*?\})/)?.[1] ?? ''
  const identityUrl = (envBlock.match(/"VITE_IDENTITY_URL"\s*:\s*"([^"]+)"/)?.[1] ?? 'https://localhost:7105').replace(/\/$/, '')
  const gatewayUrl = (envBlock.match(/"VITE_GATEWAY_URL"\s*:\s*"([^"]+)"/)?.[1] ?? 'http://localhost:5106').replace(/\/$/, '')

  // 3) Confirm the discovered Identity endpoint actually serves OIDC discovery.
  await verifyOidcDiscovery(identityUrl)

  // 4) Expose the discovered URLs to the test workers. Playwright reads env at
  // import time, so these must be set before the specs' helpers capture them.
  process.env.E2E_CONSOLE_URL = consoleUrl
  process.env.E2E_IDENTITY_URL = identityUrl
  process.env.E2E_GATEWAY_URL = gatewayUrl
  console.log(`[e2e] console=${consoleUrl} identity=${identityUrl} gateway=${gatewayUrl}`)
}
