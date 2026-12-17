import { UserManager, WebStorageStateStore } from 'oidc-client-ts'
import { oidcConfig } from './oidcConfig.ts'

export const userManager = new UserManager({
  ...oidcConfig,
  userStore:
    typeof window !== 'undefined'
      ? new WebStorageStateStore({ store: window.sessionStorage })
      : undefined,
  automaticSilentRenew: false,
})