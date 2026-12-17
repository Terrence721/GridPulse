/// <reference types="vite/client" />

// Build-time environment for the customer console. Every VITE_* value Vite
// replaces at build time is typed here, so a misspelled name fails `tsc` at
// build time (without this, vite/client's `readonly [key: string]: any` index
// signature lets any typo compile silently and the app ships `undefined`).
//
// The three runtime defaults are mirrored in the source (customerApi.ts and
// oidcConfig.ts) and documented in .env.example. They exist so the console
// still works when a host sets none of the variables - the Aspire AppHost
// always injects them for the dev server, so the defaults only ever cover
// ad-hoc local builds.

interface ImportMetaEnv {
  /**
   * Base URL of the Customer Billing Gateway (REST API + SignalR hub, no
   * trailing slash). Set by the Aspire AppHost in dev; must be set in any
   * real deployment. Falls back to http://localhost:5108 (the gateway's
   * launchSettings address) when absent, matching the dev-server layout.
   */
  VITE_GATEWAY_URL: string
  /**
   * Base URL of the Duende Identity server (no trailing slash). Set by the
   * Aspire AppHost in dev; must be set in any real deployment. Falls back
   * to https://localhost:7105 when absent.
   */
  VITE_IDENTITY_URL: string
  /**
   * Base URL of the Customer Billing Console SPA (the origin used for
   * callback/redirect URIs and CORS). Set by the Aspire AppHost in dev;
   * must be set in any real deployment. Falls back to
   * http://localhost:5109 when absent, matching the dev-server port.
   */
  VITE_CUSTOMER_ORIGIN: string
}

interface ImportMeta {
  readonly env: ImportMetaEnv
}
