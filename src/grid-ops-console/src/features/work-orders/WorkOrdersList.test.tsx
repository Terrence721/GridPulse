import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { render, screen, fireEvent, waitFor } from '@testing-library/react'
import WorkOrdersList from './WorkOrdersList'

// Mock the gateway API
vi.mock('../../app/gatewayApi.ts', () => ({
  useGetWorkOrdersQuery: vi.fn(),
  useLazyGeocodeAddressQuery: vi.fn(),
}))

const { useGetWorkOrdersQuery, useLazyGeocodeAddressQuery } = await import('../../app/gatewayApi.ts')

describe('WorkOrdersList', () => {
  const mockGeocodeTrigger = vi.fn()

  beforeEach(() => {
    vi.clearAllMocks()
    ;(useLazyGeocodeAddressQuery as ReturnType<typeof vi.fn>).mockReturnValue([mockGeocodeTrigger])
  })

  afterEach(() => {
    vi.restoreAllMocks()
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

  it('renders work orders table with headers, crew fallback, and formatted date', () => {
    const createdAt = '2024-01-01T00:00:00Z'
    const mockWorkOrders = [
      {
        id: '1',
        hazardType: 'DownedLine',
        status: 'Reported',
        streetNumber: 123,
        streetName: 'Main St',
        assignedCrew: null,
        createdAt,
      },
      {
        id: '2',
        hazardType: 'TransformerFire',
        status: 'Dispatched',
        streetNumber: 456,
        streetName: 'Oak Ave',
        assignedCrew: 'Crew B',
        createdAt,
      },
    ]

    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: mockWorkOrders,
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    expect(screen.getByText('DownedLine')).toBeInTheDocument()
    expect(screen.getByText('Reported')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '123 Main St' })).toBeInTheDocument()
    expect(screen.getByText('—')).toBeInTheDocument()
    expect(screen.getByText('Crew B')).toBeInTheDocument()
    expect(screen.getAllByText(new Date(createdAt).toLocaleString())).toHaveLength(2)
  })

  it.each([
    { streetNumber: null, streetName: null },
    { streetNumber: 123, streetName: 'Unknown' },
    { streetNumber: 123, streetName: null },
    { streetNumber: null, streetName: 'Main St' },
  ])('shows location unknown when address is incomplete or Unknown (%o)', ({ streetNumber, streetName }) => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'TreeDown',
          status: 'In Progress',
          streetNumber,
          streetName,
          assignedCrew: 'Crew A',
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    expect(screen.getByText('Location unknown')).toBeInTheDocument()
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })

  it('renders an empty table when workOrders is empty', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [],
      isLoading: false,
      error: null,
    })

    const { container } = render(<WorkOrdersList />)
    expect(container.querySelectorAll('tbody tr')).toHaveLength(0)
  })

  it('geocodes the address, opens MapModal, and closes it when Close is clicked', async () => {
    mockGeocodeTrigger.mockReturnValue({
      unwrap: vi.fn().mockResolvedValue({ latitude: 42.3314, longitude: -83.0458 }),
    })
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'DownedLine',
          status: 'Reported',
          streetNumber: 123,
          streetName: 'Main St',
          assignedCrew: null,
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    fireEvent.click(screen.getByRole('button', { name: '123 Main St' }))

    expect(mockGeocodeTrigger).toHaveBeenCalledWith({ streetNumber: 123, streetName: 'Main St' })
    const iframe = await screen.findByTitle('Location map')
    expect(iframe).toHaveAttribute(
      'src',
      'https://www.google.com/maps?q=42.3314,-83.0458&output=embed',
    )

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))
    expect(screen.queryByTitle('Location map')).not.toBeInTheDocument()
  })

  it('alerts when geocoding fails', async () => {
    const alertSpy = vi.spyOn(window, 'alert').mockImplementation(() => {})
    mockGeocodeTrigger.mockReturnValue({
      unwrap: vi.fn().mockRejectedValue(new Error('not found')),
    })
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'DownedLine',
          status: 'Reported',
          streetNumber: 123,
          streetName: 'Main St',
          assignedCrew: null,
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    fireEvent.click(screen.getByRole('button', { name: '123 Main St' }))

    await waitFor(() => {
      expect(alertSpy).toHaveBeenCalledWith('Could not locate that address on the map.')
    })
    expect(screen.queryByTitle('Location map')).not.toBeInTheDocument()
  })
})
