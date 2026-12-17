import { describe, it, expect, vi } from 'vitest'
import { act, screen } from '@testing-library/react'

// The global setup mock of react-router-dom only provides useNavigate/useParams/Link,
// but the entry point needs the real router (BrowserRouter/Routes/Route).
vi.unmock('react-router-dom')
// Let the real RTKQ slice back the real store so store.ts runs its real wiring.
vi.unmock('./app/customerApi.ts')
// Keep the mount fast and deterministic: swap the OIDC provider for a passthrough.
vi.mock('react-oidc-context', () => ({
  AuthProvider: ({ children }: { children: React.ReactNode }) => <>{children}</>,
  useAuth: () => ({
    isLoading: false,
    isAuthenticated: false,
    user: null,
    error: null,
    signinRedirect: vi.fn(),
    signoutRedirect: vi.fn(),
  }),
}))

describe('application entry point', () => {
  it('mounts the router and redux provider into #root and renders the landing page', async () => {
    document.body.innerHTML = '<div id="root"></div>'

    // React 19's createRoot renders through the concurrent scheduler, so flush
    // the mount with act() before asserting on the DOM.
    await act(async () => {
      await import('./main')
    })

    expect(screen.getByRole('heading', { name: 'GridPulse' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Usage' })).toHaveAttribute('href', '/usage')
    expect(screen.getByRole('link', { name: 'Invoices' })).toHaveAttribute('href', '/invoices')
    expect(screen.getByRole('link', { name: 'Account' })).toHaveAttribute('href', '/account')
  })
})
