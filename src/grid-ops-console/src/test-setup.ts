import '@testing-library/jest-dom/vitest'
import { vi } from 'vitest'

// Mock the gateway API
vi.mock('./app/gatewayApi.ts', () => ({
  gatewayApi: {
    useGetWorkOrdersQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useGetOutagesQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useLazyGeocodeAddressQuery: vi.fn(() => [vi.fn()]),
  },
  WorkOrder: vi.fn(),
  Outage: vi.fn(),
}))

// Mock react-router-dom
vi.mock('react-router-dom', () => ({
  useNavigate: vi.fn(),
  useParams: vi.fn(),
  Link: ({ children }: { children: React.ReactNode }) => children,
}))
