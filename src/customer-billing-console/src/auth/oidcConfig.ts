import type { AuthProviderNoUserManagerProps } from 'react-oidc-context'

export const oidcConfig: AuthProviderNoUserManagerProps = {
  authority: import.meta.env.VITE_IDENTITY_URL ?? 'https://localhost:7105',
  client_id: 'customer-billing-console',
  redirect_uri: `${import.meta.env.VITE_CUSTOMER_ORIGIN ?? 'http://billing.localhost:5109'}/callback`,
  post_logout_redirect_uri: `${import.meta.env.VITE_CUSTOMER_ORIGIN ?? 'http://billing.localhost:5109'}/`,
  scope: 'openid profile roles billing-api offline_access',
  loadUserInfo: true,
}
