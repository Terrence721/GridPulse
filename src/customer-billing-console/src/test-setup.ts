import '@testing-library/jest-dom/vitest'
import { vi } from 'vitest'

// Mock the customer API
vi.mock('./app/customerApi.ts', () => ({
  customerApi: {
    useGetAccountsQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useGetAccountQuery: vi.fn(() => ({ data: undefined, isLoading: false, error: null })),
    useGetMetersQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useGetMeterQuery: vi.fn(() => ({ data: undefined, isLoading: false, error: null })),
    useGetInvoicesQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useGetInvoiceQuery: vi.fn(() => ({ data: undefined, isLoading: false, error: null })),
    useGetUsageQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
    useGetUsageSummaryQuery: vi.fn(() => ({ data: undefined, isLoading: false, error: null })),
    useGetMeQuery: vi.fn(() => ({ data: undefined, isLoading: false, error: null })),
    useUpdateAccountWebhookMutation: vi.fn(() => [
      vi.fn(() => Promise.resolve()),
      { isLoading: false, error: null },
    ]),
  },
}))

// Mock react-router-dom
vi.mock('react-router-dom', () => ({
  useNavigate: vi.fn(),
  useParams: vi.fn(),
  Link: ({ children }: { children: React.ReactNode }) => children,
}))
