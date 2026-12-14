import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react'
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
        assignedCrew: 'Crew2',
        createdAt,
      },
    ]

    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: mockWorkOrders,
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    // Scope to the table so the filter bar's option lists (which repeat these same
    // strings) don't count as matches for the row-cell assertions.
    const table = screen.getByRole('table')
    expect(within(table).getByText('DownedLine')).toBeInTheDocument()
    expect(within(table).getByText('Reported')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '123 Main St' })).toBeInTheDocument()
    expect(within(table).getByText('—')).toBeInTheDocument()
    expect(within(table).getByText('Crew2')).toBeInTheDocument()
    expect(within(table).getAllByText(new Date(createdAt).toLocaleString())).toHaveLength(2)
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
          assignedCrew: 'Crew1',
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    expect(screen.getByText('Location unknown')).toBeInTheDocument()
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Expand row details' })).not.toBeInTheDocument()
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

  it('expands a row to reveal its description, independently of other rows', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'DownedLine',
          status: 'Reported',
          streetNumber: 123,
          streetName: 'Main St',
          description: 'Line down across the road near 123 Main St.',
          assignedCrew: null,
          createdAt: '2024-01-01T00:00:00Z',
        },
        {
          id: '2',
          hazardType: 'TransformerFire',
          status: 'Dispatched',
          streetNumber: 456,
          streetName: 'Oak Ave',
          description: 'Transformer housing fire at 456 Oak Ave.',
          assignedCrew: 'Crew2',
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    const expandButtons = screen.getAllByRole('button', { name: 'Expand row details' })
    expect(expandButtons).toHaveLength(2)
    // Nothing is expanded yet.
    expect(screen.queryByText('Line down across the road near 123 Main St.')).not.toBeInTheDocument()

    fireEvent.click(expandButtons[0])
    // The first row expands and shows its own description only.
    expect(screen.getByText('Line down across the road near 123 Main St.')).toBeInTheDocument()
    expect(screen.queryByText('Transformer housing fire at 456 Oak Ave.')).not.toBeInTheDocument()
    // The first control now reads as expanded; the second is untouched.
    expect(screen.getAllByRole('button', { name: 'Expand row details' })[0]).toHaveAttribute(
      'aria-expanded',
      'true',
    )
    expect(screen.getAllByRole('button', { name: 'Expand row details' })[1]).toHaveAttribute(
      'aria-expanded',
      'false',
    )
  })

  it('collapses an expanded row when its control is clicked again', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'DownedLine',
          status: 'Reported',
          streetNumber: 123,
          streetName: 'Main St',
          description: 'Line down across the road near 123 Main St.',
          assignedCrew: null,
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    const { rerender } = render(<WorkOrdersList />)
    fireEvent.click(screen.getByRole('button', { name: 'Expand row details' }))
    expect(screen.getByText('Line down across the road near 123 Main St.')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Expand row details' }))
    expect(screen.queryByText('Line down across the road near 123 Main St.')).not.toBeInTheDocument()
    // Re-render to confirm the collapse is not an artifact of a stale tree.
    rerender(<WorkOrdersList />)
    expect(screen.queryByText('Line down across the road near 123 Main St.')).not.toBeInTheDocument()
  })

  it('shows a fallback description when the work order has none', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [
        {
          id: '1',
          hazardType: 'DownedLine',
          status: 'Reported',
          streetNumber: 123,
          streetName: 'Main St',
          description: '',
          assignedCrew: null,
          createdAt: '2024-01-01T00:00:00Z',
        },
      ],
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    fireEvent.click(screen.getByRole('button', { name: 'Expand row details' }))
    expect(screen.getByText('No description.')).toBeInTheDocument()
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

  const filterFixture = [
    {
      id: '1',
      hazardType: 'DownedLine',
      status: 'Reported',
      streetNumber: 123,
      streetName: 'Main St',
      assignedCrew: 'Crew1',
      createdAt: '2024-01-01T00:00:00Z',
    },
    {
      id: '2',
      hazardType: 'TransformerFire',
      status: 'Dispatched',
      streetNumber: 456,
      streetName: 'Oak Ave',
      assignedCrew: 'Crew2',
      createdAt: '2024-01-01T00:00:00Z',
    },
  ]

  it('renders the three filter selects and shows every row by default', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: filterFixture,
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    expect(screen.getByLabelText('Status')).toBeInTheDocument()
    expect(screen.getByLabelText('Hazard type')).toBeInTheDocument()
    expect(screen.getByLabelText('Crew')).toBeInTheDocument()
    // No filter is active, so no "Clear filters" affordance and both rows are visible.
    expect(screen.queryByRole('button', { name: 'Clear filters' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: '123 Main St' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: '456 Oak Ave' })).toBeInTheDocument()
  })

  it('narrows the table when a status filter is chosen, and resets with "Clear filters"', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: filterFixture,
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    fireEvent.change(screen.getByLabelText('Status'), { target: { value: 'Dispatched' } })

    // Only the Dispatched row remains; the status select now reports the choice.
    expect(screen.queryByText('123 Main St')).not.toBeInTheDocument()
    expect(screen.getByText('456 Oak Ave')).toBeInTheDocument()
    expect((screen.getByLabelText('Status') as HTMLSelectElement).value).toBe('Dispatched')
    expect(screen.getByRole('button', { name: 'Clear filters' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Clear filters' }))
    expect(screen.getByText('123 Main St')).toBeInTheDocument()
    expect(screen.getByText('456 Oak Ave')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Clear filters' })).not.toBeInTheDocument()
  })

  it('shows an empty-match row when no work order satisfies the filters', () => {
    ;(useGetWorkOrdersQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: filterFixture,
      isLoading: false,
      error: null,
    })

    render(<WorkOrdersList />)
    // Pick a crew that no fixture row carries.
    fireEvent.change(screen.getByLabelText('Crew'), { target: { value: 'Crew5' } })

    expect(screen.getByText('No work orders match the current filters.')).toBeInTheDocument()
    expect(screen.queryByText('123 Main St')).not.toBeInTheDocument()
    expect(screen.queryByText('456 Oak Ave')).not.toBeInTheDocument()
  })
})
