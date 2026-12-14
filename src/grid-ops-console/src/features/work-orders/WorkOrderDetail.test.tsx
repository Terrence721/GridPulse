import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen, fireEvent } from '@testing-library/react'
import WorkOrderDetail from './WorkOrderDetail'

vi.mock('../../app/gatewayApi.ts', () => ({
  useGetWorkOrderQuery: vi.fn(),
  useUpdateWorkOrderStatusMutation: vi.fn(),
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
const { useGetWorkOrderQuery, useUpdateWorkOrderStatusMutation } = await import(
  '../../app/gatewayApi.ts'
)

// The mutation hook defaults to a no-op success; individual tests override both halves.
function defaultMutation() {
  return [vi.fn(() => ({ unwrap: () => Promise.resolve() })), { isLoading: false, error: null }]
}

describe('WorkOrderDetail', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    ;(useParams as ReturnType<typeof vi.fn>).mockReturnValue({ id: 'wo-1' })
    ;(useUpdateWorkOrderStatusMutation as ReturnType<typeof vi.fn>).mockImplementation(defaultMutation)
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

  it('renders error state', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: { status: 500 },
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Failed to load work order: {"status":500}')).toBeInTheDocument()
  })

  it('renders work order with linked outage but no assigned crew', () => {
    const detectedAt = '2026-09-17T09:45:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-3',
          hazardType: 'DownedLine',
          meterId: 'MTR-3',
          accountId: 'ACC-3',
          streetName: 'Cedar St',
          streetNumber: 305,
          description: 'Tree branch on wire',
          assignedCrew: null,
          status: 'Reported',
          outageId: 'out-1',
          createdAt: '2026-09-17T10:00:00Z',
          updatedAt: '2026-09-17T10:15:00Z',
        },
        outage: {
          id: 'out-1',
          streetName: 'Cedar St',
          streetNumberRangeStart: 300,
          streetNumberRangeEnd: 310,
          detectedAt,
          status: 'Confirmed',
        },
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByRole('heading', { name: 'DownedLine' })).toBeInTheDocument()
    expect(screen.getByText('Reported')).toBeInTheDocument()
    expect(screen.getByText('305 Cedar St')).toBeInTheDocument()
    expect(screen.getByText('Tree branch on wire')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Linked outage' })).toBeInTheDocument()
    expect(screen.getByText('Confirmed')).toBeInTheDocument()
    expect(screen.getByText('300–310 Cedar St')).toBeInTheDocument()
    expect(screen.getByText(new Date(detectedAt).toLocaleString())).toBeInTheDocument()
  })

  it('handles outage detail pagination scenario with multiple outages', () => {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-4',
          hazardType: 'DownedLine',
          meterId: 'MTR-4',
          accountId: 'ACC-4',
          streetName: 'Oak St',
          streetNumber: 300,
          description: 'Tree branch down',
          assignedCrew: 'Crew Echo',
          status: 'Reported',
          outageId: 'out-4',
          createdAt: '2026-09-17T12:00:00Z',
          updatedAt: '2026-09-17T12:30:00Z',
        },
        outage: {
          id: 'out-4',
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

  it('renders work order with hazard type and street details', () => {
    const createdAt = '2026-09-17T08:00:00Z'
    const updatedAt = '2026-09-17T09:00:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-5',
          hazardType: 'TransformerIssue',
          meterId: 'MTR-5',
          accountId: 'ACC-5',
          streetName: 'Maple Ave',
          streetNumber: 440,
          description: 'Overheating transformer',
          assignedCrew: 'Crew Zeta',
          status: 'Dispatched',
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

    expect(screen.getByRole('heading', { name: 'TransformerIssue' })).toBeInTheDocument()
    expect(screen.getByText('Dispatched')).toBeInTheDocument()
    expect(screen.getByText('440 Maple Ave')).toBeInTheDocument()
    expect(screen.getByText('Overheating transformer')).toBeInTheDocument()
    expect(screen.getByText(new Date(createdAt).toLocaleString())).toBeInTheDocument()
    expect(screen.getByText(new Date(updatedAt).toLocaleString())).toBeInTheDocument()
    expect(screen.queryByText('Linked outage')).not.toBeInTheDocument()
  })

  it('renders work order with outage detected at specific time', () => {
    const detectedAt = '2026-09-17T14:30:00Z'
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-6',
          hazardType: 'DownedLine',
          meterId: 'MTR-6',
          accountId: 'ACC-6',
          streetName: 'Pine St',
          streetNumber: 550,
          description: 'Live wire on sidewalk',
          assignedCrew: 'Crew Eta',
          status: 'Dispatched',
          outageId: 'out-6',
          createdAt: '2026-09-17T15:00:00Z',
          updatedAt: '2026-09-17T15:30:00Z',
        },
        outage: {
          id: 'out-6',
          streetName: 'Pine St',
          streetNumberRangeStart: 540,
          streetNumberRangeEnd: 560,
          detectedAt,
          status: 'Confirmed',
        },
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)

    expect(screen.getByText('Crew Eta')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: 'Linked outage' })).toBeInTheDocument()
    expect(screen.getByText('Confirmed')).toBeInTheDocument()
    expect(screen.getByText('540–560 Pine St')).toBeInTheDocument()
    expect(screen.getByText(new Date(detectedAt).toLocaleString())).toBeInTheDocument()
  })

  function renderWorkOrder(status: string) {
    ;(useGetWorkOrderQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: {
        workOrder: {
          id: 'wo-9',
          hazardType: 'DownedLine',
          meterId: 'MTR-9',
          accountId: 'ACC-9',
          streetName: 'Main St',
          streetNumber: 120,
          description: 'Line down',
          assignedCrew: null,
          status,
          outageId: null,
          createdAt: '2026-09-17T10:00:00Z',
          updatedAt: '2026-09-17T10:00:00Z',
        },
        outage: null,
      },
      isLoading: false,
      error: null,
    })

    render(<WorkOrderDetail />)
  }

  it('offers only the legal next statuses from a Reported work order', () => {
    renderWorkOrder('Reported')

    expect(screen.getByRole('button', { name: 'Dispatched' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Ignored' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Closed' })).not.toBeInTheDocument()
  })

  it('sends the dispatched status change to the gateway', async () => {
    const updateStatus = vi.fn(() => ({ unwrap: () => Promise.resolve() }))
    ;(useUpdateWorkOrderStatusMutation as ReturnType<typeof vi.fn>).mockImplementation(
      () => [updateStatus, { isLoading: false, error: null }],
    )
    renderWorkOrder('Reported')

    fireEvent.click(screen.getByRole('button', { name: 'Dispatched' }))

    expect(updateStatus).toHaveBeenCalledWith({ id: 'wo-9', status: 'Dispatched' })
  })

  it('shows the gateway rejection reason when a transition fails', () => {
    ;(useUpdateWorkOrderStatusMutation as ReturnType<typeof vi.fn>).mockImplementation(
      () => [
        vi.fn(),
        {
          isLoading: false,
          error: { status: 'PARSING_ERROR', originalStatus: 400, data: "Cannot transition from 'Reported' to 'Closed'." },
        },
      ],
    )
    renderWorkOrder('Reported')

    expect(
      screen.getByRole('alert'),
    ).toHaveTextContent("Cannot transition from 'Reported' to 'Closed'.")
  })

  it('offers no actions for a terminal work order', () => {
    renderWorkOrder('Closed')

    expect(
      screen.getByText('No further status changes are available for a closed work order.'),
    ).toBeInTheDocument()
  })
})
