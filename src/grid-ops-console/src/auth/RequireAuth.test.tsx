import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen, fireEvent } from '@testing-library/react'
import RequireAuth from './RequireAuth'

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
    Outlet: () => <div id="outlet-placeholder">Outlet content</div>,
    Link: ({ to, children }: any) => <a href={to}>{children}</a>,
  }
})

describe('RequireAuth', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('redirects unauthenticated users with current location as state', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false, error: null, signinRedirect })
    mockUseLocation.mockReturnValue({ pathname: '/work-orders/new' })

    render(<RequireAuth />)

    expect(signinRedirect).toHaveBeenCalledWith({ state: '/work-orders/new' })
    expect(screen.getByText('Redirecting to login...')).toBeInTheDocument()
  })

  it('renders outlet and logs out when Log out button is clicked', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Test User', role: 'dispatcher' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireAuth />)

    expect(screen.getByText('Test User')).toBeInTheDocument()
    expect(screen.getByText('Outlet content')).toBeInTheDocument()
    expect(screen.getByText('Work Orders')).toBeInTheDocument()
    expect(screen.getByText('Outages')).toBeInTheDocument()
    expect(screen.queryByText('Redirecting to login...')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /log out/i }))
    expect(signoutRedirect).toHaveBeenCalledTimes(1)
  })

  it('hides Work Orders link for non-dispatcher users and falls back to sub when name is absent', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { sub: 'user-42', role: 'customer' } },
      error: null,
      signoutRedirect,
    })

    render(<RequireAuth />)

    expect(screen.getByText('user-42')).toBeInTheDocument()
    expect(screen.queryByText('Work Orders')).not.toBeInTheDocument()
    expect(screen.getByText('Outages')).toBeInTheDocument()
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
})
