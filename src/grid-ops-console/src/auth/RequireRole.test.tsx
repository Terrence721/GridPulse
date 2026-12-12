import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import RequireRole from './RequireRole'

const mockUseAuth = vi.fn()
vi.mock('react-oidc-context', () => ({
  useAuth: () => mockUseAuth(),
}))

vi.mock('react-router-dom', async (importOriginal) => {
  const actual = await importOriginal<typeof import('react-router-dom')>()
  return {
    ...actual,
    Outlet: () => <div data-testid="role-outlet">Protected content</div>,
  }
})

describe('RequireRole', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders Outlet when the user has the required role', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { role: 'dispatcher' } },
    })

    render(<RequireRole role="dispatcher" />)

    expect(screen.getByTestId('role-outlet')).toBeInTheDocument()
    expect(screen.queryByText('Access denied')).not.toBeInTheDocument()
  })

  it.each([
    { label: 'different role', user: { profile: { role: 'customer' } } },
    { label: 'missing role claim', user: { profile: {} } },
    { label: 'null user', user: null },
  ])('renders Access denied when user has $label', ({ user }) => {
    mockUseAuth.mockReturnValue({ user })

    render(<RequireRole role="dispatcher" />)

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
    expect(screen.getByText('This page is only available to dispatchers.')).toBeInTheDocument()
    expect(screen.queryByTestId('role-outlet')).not.toBeInTheDocument()
  })

  it('renders Access denied when user is loading', () => {
    mockUseAuth.mockReturnValue({ isLoading: true, user: { profile: { role: 'dispatcher' } } })

    render(<RequireRole role="dispatcher" />)

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
    expect(screen.queryByTestId('role-outlet')).not.toBeInTheDocument()
  })

  it('renders Access denied when user is unauthenticated', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false, error: null })

    render(<RequireRole role="dispatcher" />)

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
    expect(screen.queryByTestId('role-outlet')).not.toBeInTheDocument()
  })
})
