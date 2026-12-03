import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render } from '@testing-library/react'
import WorkOrdersList from './WorkOrdersList'

// Mock the gateway API
vi.mock('../../app/gatewayApi.ts', () => ({
  useGetWorkOrdersQuery: vi.fn(),
  useLazyGeocodeAddressQuery: vi.fn(() => [vi.fn()]),
}))

const { useGetWorkOrdersQuery } = await import('../../app/gatewayApi.ts')

describe('WorkOrdersList', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders loading state', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: true,
      error: null,
    })

    const { getByText } = render(<WorkOrdersList />)
    expect(getByText(/loading work orders/i)).toBeInTheDocument()
  })

  it('renders error state', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: new Error('Failed to load'),
    })

    const { getByText } = render(<WorkOrdersList />)
    expect(getByText(/failed to load work orders/i)).toBeInTheDocument()
  })

  it('renders work orders table', () => {
    const mockWorkOrders = [
      {
        id: '1',
        hazardType: 'DownedLine',
        status: 'Reported',
        streetNumber: 123,
        streetName: 'Main St',
        assignedCrew: null,
        createdAt: '2024-01-01T00:00:00Z',
      },
    ]

    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: mockWorkOrders,
      isLoading: false,
      error: null,
    })

    const { getByText } = render(<WorkOrdersList />)
    expect(getByText('DownedLine')).toBeInTheDocument()
    expect(getByText('Reported')).toBeInTheDocument()
    expect(getByText('123 Main St')).toBeInTheDocument()
  })

  it('shows location unknown when address is missing', () => {
    const mockWorkOrders = [
      {
        id: '1',
        hazardType: 'TreeDown',
        status: 'In Progress',
        streetNumber: null,
        streetName: null,
        assignedCrew: 'Crew A',
        createdAt: '2024-01-01T00:00:00Z',
      },
    ]

    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: mockWorkOrders,
      isLoading: false,
      error: null,
    })

    const { getByText } = render(<WorkOrdersList />)
    expect(getByText('Location unknown')).toBeInTheDocument()
  })
})
