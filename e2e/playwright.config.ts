import { defineConfig, devices } from '@playwright/test'

// The suite assumes the GridPulse Aspire graph is already running locally
// (console dev server + Identity + Gateway). globalSetup waits for the live
// console, discovers the per-session Identity/Gateway ports from the served
// Vite module, and verifies OIDC discovery before any test runs. It does NOT
// boot the Aspire graph itself - that is intentionally left to the developer
// (`dotnet run --project src/AppHost/GridPulse.AppHost.csproj`) because standing up the full stack from
// the test runner OOMs a 16 GB host.
const CONSOLE_URL = process.env.E2E_CONSOLE_URL ?? 'http://ops.localhost:5107'

export default defineConfig({
  testDir: './tests',
  globalSetup: './src/global-setup.ts',
  outputDir: './test-results',
  // sessionStorage is per-tab, so every test logs in its own way; keep the
  // suite serial against a live dev server rather than hammering it.
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  timeout: 60_000,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: CONSOLE_URL,
    // The Identity dev endpoint serves an untrusted self-signed certificate.
    ignoreHTTPSErrors: true,
    // Keep the browser's own TLS trust in sync with the ignored errors so the
    // OIDC round-trip never dies on a cert check.
    ...devices['Desktop Chrome'],
  },
})
