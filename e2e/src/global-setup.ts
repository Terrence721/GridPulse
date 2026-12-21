// Global setup: wait for the already-running console dev server, discover the
// per-session Identity + Gateway ports it was configured with, and verify
// OIDC discovery. Ports are read from the Vite-transformed oidcConfig.ts the
// console serves, so nothing here is hardcoded to a session.
//
// All probes go through httpGet() below rather than global fetch(): the local
// Identity dev cert is self-signed and untrusted, so undici's fetch() rejects
// it ("self-signed certificate"). This is a dev-only connectivity check, so we
// tolerate an untrusted chain (rejectUnauthorized: false) for the probe; the
// real auth round-trip happens in the browser, which opts out via
// ignoreHTTPSErrors.

import http from 'node:http'
import https from 'node:https'

// Single GET of an http(s) URL, tolerant of self-signed certs. Resolves the
// body on 2xx/3xx, rejects on other statuses or transport errors.
function httpGet(url: string, timeoutMs = 10_000): Promise<string> {
  return new Promise((resolve, reject) => {
    const lib = url.startsWith('https:') ? https : http
    const req = lib.get(
      url,
      // Intentionally tolerates the untrusted self-signed dev cert served by the
      // local Aspire/DCP stack (no stable CA to trust across local + CI). This file
      // is excluded from CodeQL analysis via .github/code-scanning/codeql/codeql-config.yml
      // (paths-ignore) so the accepted-risk rejectUnauthorized: false does not trip
      // js/disabling-certificate-validation; the rule stays active for all other code.
      { rejectUnauthorized: false, timeout: timeoutMs },
      (res) => {
        const chunks: Buffer[] = []
        res.on('data', (c: Buffer) => chunks.push(c))
        res.on('end', () => {
          const status = res.statusCode ?? 0
          if (status >= 200 && status < 400) {
            resolve(Buffer.concat(chunks).toString('utf8'))
          } else {
            reject(new Error(`HTTP ${status} for ${url}`))
          }
        })
      },
    )
    req.on('error', (err) => reject(err))
    req.on('timeout', () => {
      req.destroy()
      reject(new Error(`timed out after ${timeoutMs}ms fetching ${url}`))
    })
  })
}

// Poll GET until the URL responds or the deadline passes. Returns the body,
// or throws a "did not become healthy" error naming the URL and label.
async function getTextWithRetry(
  url: string,
  timeoutMs: number,
  label: string,
): Promise<string> {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    try {
      return await httpGet(url)
    } catch {
      // Not reachable yet; keep waiting until the deadline.
    }
    await new Promise((r) => setTimeout(r, 1_000))
  }
  throw new Error(`Console did not become healthy (could not fetch ${label} from ${url}) within ${timeoutMs}ms`)
}

async function verifyOidcDiscovery(identityUrl: string): Promise<void> {
  const body = await httpGet(`${identityUrl}/.well-known/openid-configuration`)
  // The Duende discovery document is a JSON object; confirm it parsed as JSON.
  JSON.parse(body)
}

export default async function setup() {
  const consoleUrl = (process.env.E2E_CONSOLE_URL ?? 'http://ops.localhost:5107').replace(/\/$/, '')
  const timeoutMs = Number(process.env.E2E_CONSOLE_READY_TIMEOUT_MS ?? 120_000)

  // 1) Wait for the console to be up.
  await getTextWithRetry(`${consoleUrl}/`, timeoutMs, 'the console root page')

  // 2) Discover the Identity + Gateway URLs from the Vite-transformed oidcConfig
  //    module. The transformed source carries an `import.meta.env` literal with
  //    every VITE_* value, so both URLs are readable here with no hardcoding.
  const oidcSource = await getTextWithRetry(
    `${consoleUrl}/src/auth/oidcConfig.ts`,
    10_000,
    'the served oidcConfig module',
  )
  const envBlock = oidcSource.match(/import\.meta\.env\s*=\s*(\{[\s\S]*?\})/)?.[1] ?? ''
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
