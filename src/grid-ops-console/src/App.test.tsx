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

vi.mock('./app/gatewayApi.ts', () => ({
  useGetWorkOrdersQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetOutagesQuery: () => ({ data: [], isLoading: false, error: null }),
  useGetWorkOrderQuery: (id: string) => ({
    data: {
      workOrder: {
        id,
        hazardType: 'DownedLine',
        meterId: null,
        accountId: null,
        streetName: 'Main St',
        streetNumber: 100,
        description: 'Line down',
        assignedCrew: null,
        status: 'Reported',
        outageId: null,
        createdAt: '2026-09-17T10:00:00Z',
        updatedAt: '2026-09-17T10:00:00Z',
      },
      outage: null,
    },
    isLoading: false,
    error: null,
  }),
  useLazyGeocodeAddressQuery: () => [vi.fn()],
  useSetWorkOrderSessionMutation: () => [
    vi.fn(() => ({ unwrap: () => Promise.resolve() })),
    { isLoading: false, error: null },
  ],
  useUpdateWorkOrderStatusMutation: () => [
    vi.fn(() => ({ unwrap: () => Promise.resolve() })),
    { isLoading: false, error: null },
  ],
}))

// Keep hub connections out of routing tests: the Outages view consumes this hook.
vi.mock('./features/outages/useAnomalyFeed.ts', () => ({
  useAnomalyFeed: () => ({ events: [], status: 'connected' }),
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

    expect(screen.getByText('Grid Operations Console')).toBeInTheDocument()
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

  it('allows any authenticated user to view /outages', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/outages']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Detected')).toBeInTheDocument()
  })

  it('denies non-dispatchers on /work-orders', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Customer User', role: 'customer' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/work-orders']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'Access denied' })).toBeInTheDocument()
  })

  it('renders WorkOrdersList for dispatchers on /work-orders', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Dispatcher', role: 'dispatcher' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/work-orders']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Hazard')).toBeInTheDocument()
  })

  it('renders WorkOrderDetail for dispatchers on /work-orders/:id', () => {
    mockUseAuth.mockReturnValue({
      isLoading: false,
      isAuthenticated: true,
      user: { profile: { name: 'Dispatcher', role: 'dispatcher' } },
      error: null,
      signoutRedirect: vi.fn(),
    })

    render(
      <MemoryRouter initialEntries={['/work-orders/wo-123']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'DownedLine' })).toBeInTheDocument()
    expect(screen.getByText('100 Main St')).toBeInTheDocument()
  })
})

describe('ErrorBoundary', () => {
  it('renders children when no error has occurred', () => {
    render(
      <MemoryRouter initialEntries={['/']}>
        <App />
      </MemoryRouter>,
    )

    expect(screen.getByText('Grid Operations Console')).toBeInTheDocument()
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