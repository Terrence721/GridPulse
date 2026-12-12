/// <reference types="vite/client" />

// Build-time environment for the console. Every VITE_* value Vite replaces at
// build time is typed here, so a misspelled name fails `tsc` at build time
// (without this, vite/client's `readonly [key: string]: any` index signature
// lets any typo compile silently and the app ships `undefined`).
//
// The two runtime defaults are mirrored in the source (gatewayApi.ts and
// oidcConfig.ts) and documented in .env.example. They exist so the console
// still works when a host sets neither variable - the Aspire AppHost always
// sets both for the dev server, so the defaults only ever cover ad-hoc
// local builds.

interface ImportMetaEnv {
  /**
   * Base URL of the Grid Operations Gateway REST API (no trailing slash).
   * Set by the Aspire AppHost in dev; must be set in any real deployment.
   * Falls back to http://localhost:5106 (the gateway's launchSettings
   * address) when absent, matching the dev-server layout.
   */
  VITE_GATEWAY_URL: string
  /**
   * Base URL of the Duende Identity server (no trailing slash). Set by the
   * Aspire AppHost in dev; must be set in any real deployment. Falls back
   * to https://localhost:7105 when absent.
   */
  VITE_IDENTITY_URL: string
  /**
   * Base URL of the Grid Operations Console SPA (the origin used for
   * callback/redirect URIs and CORS). Set by the Aspire AppHost in dev;
   * must be set in any real deployment. Falls back to
   * http://localhost:5107 when absent, matching the dev-server port.
   */
  VITE_CONSOLE_ORIGIN: string
}

interface ImportMeta {
  readonly env: ImportMetaEnv
}
