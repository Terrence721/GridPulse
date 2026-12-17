import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import App from './App'
import ErrorBoundary from './features/shared/ErrorBoundary'

vi.unmock('react-router-dom')

const mockUseAuth = vi.fn()
vi.mock('react-oidc-context', () => ({
  useAuth: () => mockUseAuth(),
}))

vi.mock('./app/customerApi.ts', () => ({
  useGetAccountsQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetAccountQuery: () => ({ data: undefined, isLoading: false, error: null }),
  useGetMetersQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetMeterQuery: () => ({ data: undefined, isLoading: false, error: null }),
  useGetInvoicesQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetInvoiceQuery: () => ({ data: undefined, isLoading: false, error: null }),
  useGetUsageQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetUsageSummaryQuery: () => ({ data: undefined, isLoading: false, error: null }),
  useGetMeQuery: () => ({ data: undefined, isLoading: false, error: null }),
  useUpdateAccountWebhookMutation: () => [
    vi.fn(() => Promise.resolve()),
    { isLoading: false, error: null },
  ],
}))

// Keep hub connections out of routing tests: the Usage view consumes this hook.
vi.mock('./features/usage/useUsageFeed.ts', () => ({
  useUsageFeed: () => ({ events: [], status: 'connected' }),
}))

describe('App routing and guards', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders Landing at /', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false })

    render(
      <MemoryRouter initialEntries={['/']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Customer Billing Console')).toBeInTheDocument()
  })

  it('renders Signing in... at /callback', () => {
    mockUseAuth.mockReturnValue({ isLoading: false, isAuthenticated: false })

    render(
      <MemoryRouter initialEntries={['/callback']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Signing in...')).toBeInTheDocument()
  })

  it('denies non-customers on /usage', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Dispatcher', role: 'dispatcher' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/usage']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
  })

  it('renders UsagePage for customers on /usage', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/usage']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'Live usage anomalies' })).toBeInTheDocument()
  })

  it('renders InvoicesList for customers on /invoices', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/invoices']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'Invoices' })).toBeInTheDocument()
  })

  it('renders InvoiceDetail for customers on /invoices/:accountId/:id', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    // The module-level mock returns no invoice, so the page shows its
    // not-found fallback — enough to prove the route mounted the component.
    render(
      <MemoryRouter initialEntries={['/invoices/acc-1/inv-1']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('No invoice found.')).toBeInTheDocument()
  })

  it('renders AccountPage for customers on /account', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/account']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'Meters' })).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Contact webhook' })).toBeInTheDocument()
  })
})

describe('ErrorBoundary', () => {
  it('renders children when no error has occurred', () => {
    render(
      <MemoryRouter initialEntries={['/']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Customer Billing Console')).toBeInTheDocument()
  })

  it('falls back to error message when a child component throws', () => {
    const TestComponent = () => {
      throw new Error('component error')
    }

    render(
      <MemoryRouter initialEntries={['/']}>
        <ErrorBoundary>
          <TestComponent />
        </ErrorBoundary>
      </MemoryRouter>,
    )

    expect(screen.getByText('Something went wrong')).toBeInTheDocument()
  })
})
