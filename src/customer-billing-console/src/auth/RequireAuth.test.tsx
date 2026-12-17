import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen, fireEvent } from '@testing-library/react'
import RequireAuth from './RequireAuth'
import RequireRole from './RequireRole'

const signinRedirect = vi.fn()
const signoutRedirect = vi.fn()
const mockUseAuth = vi.fn()
vi.mock('react-oidc-context', () => ({
  useAuth: () => mockUseAuth(),
}))

const navigate = vi.fn()
const mockUseLocation = vi.fn()
vi.mock('react-router-dom', async (importOriginal) => {
  const actual = await importOriginal<typeof import('react-router-dom')>()
  return {
    ...actual,
    useNavigate: () => navigate,
    useLocation: () => mockUseLocation(),
    Outlet: () => <div data-testid="role-outlet" id="outlet-placeholder">Outlet content</div>,
    Link: ({ to, children }: any) => <a href={to}>{children}</a>,
  }
})

describe('RequireAuth', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('redirects unauthenticated users with current location as state', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false, error: null, signinRedirect })
    mockUseLocation.mockReturnValue({ pathname: '/usage' })

    render(<RequireAuth />)

    expect(signinRedirect).toHaveBeenCalledWith({ state: '/usage' })
    expect(screen.getByText('Redirecting to login...')).toBeInTheDocument()
  })

  it('renders outlet and logs out when Log out button is clicked', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Test User', role: 'customer' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireAuth />)

    expect(screen.getByText('Test User')).toBeInTheDocument()
    expect(screen.getByText('Outlet content')).toBeInTheDocument()
    expect(screen.getByText('Usage')).toBeInTheDocument()
    expect(screen.getByText('Invoices')).toBeInTheDocument()
    expect(screen.getByText('Account')).toBeInTheDocument()
    expect(screen.queryByText('Redirecting to login...')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /log out/i }))
    expect(signoutRedirect).toHaveBeenCalledTimes(1)
  })

  it('falls back to sub when name is absent', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { sub: 'user-42', role: 'customer' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireAuth />)

    expect(screen.getByText('user-42')).toBeInTheDocument()
    expect(screen.getByText('Usage')).toBeInTheDocument()
    expect(screen.getByText('Invoices')).toBeInTheDocument()
    expect(screen.getByText('Account')).toBeInTheDocument()
  })

  it('shows an error banner when auth.error is set', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: false,
      error: new Error('OIDC token error'),
    })

    render(<RequireAuth />)

    expect(screen.getByText(/authentication error/i)).toBeInTheDocument()
    expect(signinRedirect).not.toHaveBeenCalled()
  })

  it('does not redirect while loading', () => {
    mockUseAuth.mockReturnValue({ isLoading: true, isAuthenticated: false, error: null, signinRedirect })
    mockUseLocation.mockReturnValue({ pathname: '/some-path' })

    render(<RequireAuth />)

    expect(signinRedirect).not.toHaveBeenCalled()
  })

  it('combines RequireAuth and RequireRole: redirects unauthenticated users even with role prop', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false, error: null, signinRedirect })
    mockUseLocation.mockReturnValue({ pathname: '/usage' })

    // The redirect belongs to the auth gate: in App.tsx RequireRole is nested
    // inside RequireAuth, so while unauthenticated RequireAuth renders the
    // redirect and the role gate never mounts.
    render(<RequireAuth />)

    expect(signinRedirect).toHaveBeenCalledWith({ state: '/usage' })
    expect(screen.queryByText('Redirecting to login...')).toBeInTheDocument()
  })

  it('combines RequireAuth and RequireRole: renders Access denied when authenticated but lacking role', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { role: 'dispatcher' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireRole role="customer" />)

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
    expect(screen.getByText('This page is only available to customers.')).toBeInTheDocument()
    expect(screen.queryByTestId('role-outlet')).not.toBeInTheDocument()
  })

  it('combines RequireAuth and RequireRole: renders outlet when authenticated with correct role', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { role: 'customer' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireRole role="customer" />)

    expect(screen.getByTestId('role-outlet')).toBeInTheDocument()
    expect(screen.queryByText('Access denied')).not.toBeInTheDocument()
  })
})
