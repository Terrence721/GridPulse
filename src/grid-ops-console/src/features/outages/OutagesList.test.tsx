import { describe, it, expect, vi, beforeEach } from 'vitest'
import { render, screen } from '@testing-library/react'
import OutagesList from './OutagesList'

// Mock the gateway API
vi.mock('../../app/gatewayApi.ts', () => ({
  useGetOutagesQuery: vi.fn(),
}))

// The live feed hook would otherwise build a real hub connection.
vi.mock('./useAnomalyFeed.ts', () => ({
  useAnomalyFeed: () => ({ events: [], status: 'connected' }),
}))

const { useGetOutagesQuery } = await import('../../app/gatewayApi.ts')

describe('OutagesList', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders loading state', () => {
    ;(useGetOutagesQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: true,
      error: null,
    })

    render(<OutagesList />)
    expect(screen.getByText(/loading outages/i)).toBeInTheDocument()
  })

  it('renders error state', () => {
    ;(useGetOutagesQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: undefined,
      isLoading: false,
      error: new Error('Failed to load'),
    })

    render(<OutagesList />)
    expect(screen.getByText(/failed to load outages/i)).toBeInTheDocument()
  })

  it('renders outages table with headers and detected timestamp', () => {
    const detectedAt = '2024-01-01T00:00:00Z'
    const mockOutages = [
      {
        id: '1',
        streetName: 'Main St',
        streetNumberRangeStart: 100,
        streetNumberRangeEnd: 200,
        detectedAt,
        status: 'Suspected',
      },
    ]

    ;(useGetOutagesQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: mockOutages,
      isLoading: false,
      error: null,
    })

    render(<OutagesList />)
    expect(screen.getByText('Status')).toBeInTheDocument()
    expect(screen.getByText('Location')).toBeInTheDocument()
    expect(screen.getByText('Detected')).toBeInTheDocument()
    expect(screen.getByText('Suspected')).toBeInTheDocument()
    expect(screen.getByText('100–200 Main St')).toBeInTheDocument()
    expect(screen.getByText(new Date(detectedAt).toLocaleString())).toBeInTheDocument()
  })

  it('renders an empty table when outages is empty', () => {
    ;(useGetOutagesQuery as ReturnType<typeof vi.fn>).mockReturnValue({
      data: [],
      isLoading: false,
      error: null,
    })

    const { container } = render(<OutagesList />)
    expect(container.querySelectorAll('tbody tr')).toHaveLength(0)
  })
})
