import type { AuthProviderNoUserManagerProps } from 'react-oidc-context'

export const oidcConfig: AuthProviderNoUserManagerProps = {
  authority: import.meta.env.VITE_IDENTITY_URL ?? 'https://localhost:7105',
  client_id: 'grid-ops-console',
  redirect_uri: `${import.meta.env.VITE_CONSOLE_ORIGIN ?? 'http://ops.localhost:5107'}/callback`,
  post_logout_redirect_uri: `${import.meta.env.VITE_CONSOLE_ORIGIN ?? 'http://ops.localhost:5107'}/`,
  scope: 'openid profile roles grid-ops-api offline_access',
  loadUserInfo: true,
}
