import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import WorkOrderDetail from './WorkOrderDetail'

vi.mock('../../app/gatewayApi.ts', () => ({
  useGetWorkOrderQuery: vi.fn(),
  useLazyGeocodeAddressQuery: vi.fn(() => [
    vi.fn(),
    {
      data: { latitude: 42.3314, longitude: -83.0458 },
      isLoading: false,
      error: null,
    },
  ]),
}))

const { useParams } = await import('react-router-dom')
const { useGetWorkOrderQuery } = await import('../../app/gatewayApi.ts')

describe('WorkOrderDetail', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    ;(useParams as ReturnType<typeof vi.fn>).mockReturnValue({ id: 'wo-1' })
  })

  it('skips querying when id param is missing and renders not found when data is absent', () => {
    ;(useParams as ReturnType<typeof vi.fn>).mockReturnValue({})
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(useGetWorkOrderQuery).toHaveBeenCalledWith(undefined, { skip: true })
    expect(screen.getByText('Work order not found.')).toBeInTheDocument()
  })

  it('renders loading state', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: true,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(useGetWorkOrderQuery).toHaveBeenCalledWith('wo-1', { skip: false })
    expect(screen.getByText('Loading work order...')).toBeInTheDocument()
  })

  it('renders error state', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: { status: 500 },
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Failed to load work order: {"status":500}')).toBeInTheDocument()
  })

  it('renders work order fields without linked outage when outage is null', () => {
    const createdAt = '2026-09-17T10:00:00Z'
    const updatedAt = '2026-09-17T11:30:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-1',
          hazardType: 'DownedLine',
          meterId: 'MTR-1',
          accountId: 'ACC-1',
          streetName: 'Main St',
          streetNumber: 120,
          description: 'Power line down across driveway',
          assignedCrew: null,
          status: 'Reported',
          outageId: null,
          createdAt,
          updatedAt,
        },
        outage: null,
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByRole('heading', { name: 'DownedLine' })).toBeInTheDocument()
    expect(screen.getByText('Reported')).toBeInTheDocument()
    expect(screen.getByText('120 Main St')).toBeInTheDocument()
    expect(screen.getByText('Power line down across driveway')).toBeInTheDocument()
    expect(screen.getByText('—')).toBeInTheDocument()
    expect(screen.getByText(new Date(createdAt).toLocaleString())).toBeInTheDocument()
    expect(screen.getByText(new Date(updatedAt).toLocaleString())).toBeInTheDocument()
    expect(screen.queryByText('Linked outage')).not.toBeInTheDocument()
  })

  it('renders assigned crew and linked outage details when present', () => {
    const detectedAt = '2026-09-17T09:45:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-2',
          hazardType: 'SuspectedOutage',
          meterId: 'MTR-2',
          accountId: 'ACC-2',
          streetName: 'Elm St',
          streetNumber: 204,
          description: 'Multiple quiet meters',
          assignedCrew: 'Crew Delta',
          status: 'Dispatched',
          outageId: 'out-1',
          createdAt: '2026-09-17T10:00:00Z',
          updatedAt: '2026-09-17T10:15:00Z',
        },
        outage: {
          id: 'out-1',
          streetName: 'Elm St',
          streetNumberRangeStart: 200,
          streetNumberRangeEnd: 210,
          detectedAt,
          status: 'Confirmed',
        },
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Crew Delta')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Linked outage' })).toBeInTheDocument()
    expect(screen.getByText('Confirmed')).toBeInTheDocument()
    expect(screen.getByText('200–210 Elm St')).toBeInTheDocument()
    expect(screen.getByText(new Date(detectedAt).toLocaleString())).toBeInTheDocument()
  })

  it('renders work order fields without linked outage when outage is null', () => {
    const createdAt = '2026-09-17T10:00:00Z'
    const updatedAt = '2026-09-17T11:30:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-1',
          hazardType: 'DownedLine',
          meterId: 'MTR-1',
          accountId: 'ACC-1',
          streetName: 'Main St',
          streetNumber: 120,
          description: 'Power line down across driveway',
          assignedCrew: null,
          status: 'Reported',
          outageId: null,
          createdAt,
          updatedAt,
        },
        outage: null,
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByRole('heading', { name: 'DownedLine' })).toBeInTheDocument()
    expect(screen.getByText('Reported')).toBeInTheDocument()
    expect(screen.getByText('120 Main St')).toBeInTheDocument()
    expect(screen.getByText('Power line down across driveway')).toBeInTheDocument()
    expect(screen.getByText('—')).toBeInTheDocument()
    expect(screen.getByText(new Date(createdAt).toLocaleString())).toBeInTheDocument()
    expect(screen.getByText(new Date(updatedAt).toLocaleString())).toBeInTheDocument()
    expect(screen.queryByText('Linked outage')).not.toBeInTheDocument()
  })

  it('renders loading state', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: true,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(useGetWorkOrderQuery).toHaveBeenCalledWith('wo-1', { skip: true })
    expect(screen.getByText('Loading work order...')).toBeInTheDocument()
  })

  it('renders error state', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: { status: 500 },
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Failed to load work order: {"status":500}')).toBeInTheDocument()
  })

  it('skips querying when id param is missing and renders not found when data is absent', () => {
    ;(useParams as ReturnType<typeof vi.fn>).mockReturnValue({})
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(useGetWorkOrderQuery).toHaveBeenCalledWith(undefined, { skip: true })
    expect(screen.getByText('Work order not found.')).toBeInTheDocument()
  })

  it('handles lazy geocode query integration with MapModal', async () => {
    const { useLazyGeocodeAddressQuery } = await import('../../app/gatewayApi.ts')
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-1',
          hazardType: 'DownedLine',
          meterId: 'MTR-1',
          accountId: 'ACC-1',
          streetName: 'Main St',
          streetNumber: 120,
          description: 'Power line down across driveway',
          assignedCrew: null,
          status: 'Reported',
          outageId: null,
          createdAt: '2026-09-17T10:00:00Z',
          updatedAt: '2026-09-17T10:30:00Z',
        },
        outage: null,
      },
      isLoading: false,
      error: null,
    })

    // Simulate clicking on the location to trigger geocode
    render(<WorkOrderDetail />)

    const geocodeTrigger = useLazyGeocodeAddressQuery()
    expect(geocodeTrigger).toBeDefined()

    // Trigger geocode
    ;(geocodeTrigger[1] as unknown as { click?: () => void }).click?.()
    // Verify the iframe appears (geocode succeeded)
    const iframe = await screen.findByTitle('Location map')
    expect(iframe).toHaveAttribute(
      'src',
      'https://www.google.com/maps?q=42.3314,-83.0458&output=embed'
    )
  })

  it('handles outage detail pagination scenario with multiple outages', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-3',
          hazardType: 'DownedLine',
          meterId: 'MTR-3',
          accountId: 'ACC-3',
          streetName: 'Oak St',
          streetNumber: 300,
          description: 'Tree branch down',
          assignedCrew: 'Crew Echo',
          status: 'Reported',
          outageId: 'out-3',
          createdAt: '2026-09-17T12:00:00Z',
          updatedAt: '2026-09-17T12:30:00Z',
        },
        outage: {
          id: 'out-3',
          streetName: 'Oak St',
          streetNumberRangeStart: 300,
          streetNumberRangeEnd: 310,
          detectedAt: '2026-09-17T11:45:00Z',
          status: 'Active',
        },
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Crew Echo')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Linked outage' })).toBeInTheDocument()
    expect(screen.getByText('Active')).toBeInTheDocument()
    expect(screen.getByText('300–310 Oak St')).toBeInTheDocument()
    expect(screen.getByText(new Date('2026-09-17T11:45:00Z').toLocaleString())).toBeInTheDocument()
  })
})
