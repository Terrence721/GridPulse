import { beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { useGetInvoiceQuery } from '../../app/customerApi.ts'
import InvoiceDetail from './InvoiceDetail.tsx'

// InvoiceDetail reads its ids from the router, so take react-router-dom off
// test-setup's stub (same as App.test.tsx) and drive a real route.
vi.unmock('react-router-dom')

// test-setup mocks customerApi as one `customerApi` object, but InvoiceDetail
// imports the named hook directly, so re-declare the module with named mocks.
vi.mock('../../app/customerApi.ts', () => ({
  GATEWAY_URL: 'https://gateway.test',
  customerApi: { util: { resetApiState: vi.fn() } },
  useGetAccountsQuery: vi.fn(),
  useGetAccountQuery: vi.fn(),
  useGetMetersQuery: vi.fn(),
  useGetMeterQuery: vi.fn(),
  useGetInvoicesQuery: vi.fn(),
  useGetInvoiceQuery: vi.fn(),
  useGetUsageQuery: vi.fn(),
  useGetUsageSummaryQuery: vi.fn(),
  useGetMeQuery: vi.fn(),
  useUpdateAccountWebhookMutation: vi.fn(),
}))

const paidInvoice = {
  id: 'INV-1',
  accountId: 'ACC-1',
  periodStart: '2026-01-01T00:00:00Z',
  periodEnd: '2026-01-31T23:59:59Z',
  ratePlanType: 'TimeOfUse',
  totalKwh: 150,
  amountDue: 45.99,
  generatedAt: '2026-02-01T00:00:00Z',
  dueDate: '2026-02-15T00:00:00Z',
  status: 'Paid',
  paidAt: '2026-02-02T00:00:00Z',
  stripeCheckoutSessionId: 'cs_test123',
  stripePaymentIntentId: 'pi_test456',
}

type QueryResult = { data: unknown; isLoading: boolean; error?: unknown }

function setInvoice(value: QueryResult) {
  vi.mocked(useGetInvoiceQuery).mockReturnValue(value as never)
}

// The route under test is the one App.tsx registers for invoice detail.
function renderDetail(path = '/invoices/ACC-1/INV-1') {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/invoices/:accountId/:id" element={<InvoiceDetail />} />
      </Routes>
    </MemoryRouter>,
  )
}

function row(container: HTMLElement, label: string): string | undefined {
  const dt = Array.from(container.querySelectorAll('dt')).find((el) => el.textContent === label)
  return dt?.nextElementSibling?.textContent ?? undefined
}

function labels(container: HTMLElement): (string | undefined)[] {
  return Array.from(container.querySelectorAll('dt')).map((el) => el.textContent)
}

beforeEach(() => {
  setInvoice({ data: paidInvoice, isLoading: false })
})

describe('InvoiceDetail', () => {
  it('renders the loading state while the invoice loads', () => {
    setInvoice({ data: undefined, isLoading: true })

    const { container } = renderDetail()
    expect(container.textContent).toBe('Loading invoice...')
    expect(container.querySelector('dl')).toBeNull()
  })

  it('renders the error when the invoice query fails', () => {
    setInvoice({ data: undefined, isLoading: false, error: { status: 404 } })

    const { container } = renderDetail()
    expect(container.textContent).toContain('Failed to load invoice:')
    expect(container.textContent).toContain('404')
  })

  it('renders "No invoice found." when the query resolves with no data', () => {
    setInvoice({ data: undefined, isLoading: false })

    const { container } = renderDetail()
    expect(container.textContent).toBe('No invoice found.')
  })

  it('queries for the invoice from the route params without skipping', () => {
    renderDetail()

    expect(vi.mocked(useGetInvoiceQuery)).toHaveBeenCalledWith(
      { accountId: 'ACC-1', id: 'INV-1' },
      { skip: false },
    )
  })

  it('skips the query when the route carries no ids', () => {
    const { container } = renderDetail('/no-match')

    // No routes matched, so the component doesn't render
    expect(vi.mocked(useGetInvoiceQuery)).not.toHaveBeenCalled()
    expect(container.querySelector('h3')).toBeNull()
    expect(container.textContent).toBe('')
  })

  it('titles the section with the invoice id', () => {
    const { container } = renderDetail()
    expect(container.querySelector('h3')?.textContent).toBe('Invoice INV-1')
  })

  it('renders every detail row for a fully populated paid invoice', () => {
    const { container } = renderDetail()

    expect(labels(container)).toEqual([
      'Period',
      'Rate plan',
      'Total kWh',
      'Amount due',
      'Generated',
      'Due',
      'Status',
      'Paid',
      'Stripe checkout session',
      'Stripe payment intent',
    ])

    expect(row(container, 'Rate plan')).toBe('TimeOfUse')
    expect(row(container, 'Total kWh')).toBe('150')
    expect(row(container, 'Amount due')).toBe('$45.99')
    expect(row(container, 'Status')).toBe('Paid')
    expect(row(container, 'Stripe checkout session')).toBe('cs_test123')
    expect(row(container, 'Stripe payment intent')).toBe('pi_test456')
    expect(row(container, 'Period')).toContain(' – ')
  })

  it('omits the Paid and Stripe rows when those fields are missing', () => {
    setInvoice({
      data: {
        ...paidInvoice,
        status: null,
        paidAt: undefined,
        stripeCheckoutSessionId: undefined,
        stripePaymentIntentId: undefined,
      },
      isLoading: false,
    })

    const { container } = renderDetail()

    expect(labels(container)).toEqual([
      'Period',
      'Rate plan',
      'Total kWh',
      'Amount due',
      'Generated',
      'Due',
      'Status',
    ])
    expect(row(container, 'Status')).toBe('—')
    expect(container.textContent).not.toContain('cs_test123')
  })

  it('renders only the checkout session row when just that id is present', () => {
    setInvoice({
      data: { ...paidInvoice, status: 'Pending', paidAt: undefined, stripePaymentIntentId: undefined },
      isLoading: false,
    })

    const { container } = renderDetail()

    expect(labels(container)).toEqual([
      'Period',
      'Rate plan',
      'Total kWh',
      'Amount due',
      'Generated',
      'Due',
      'Status',
      'Stripe checkout session',
    ])
    expect(container.textContent).toContain('cs_test123')
    expect(container.textContent).not.toContain('pi_test456')
  })

  it('formats kWh with a thousands separator and the amount to two decimals', () => {
    setInvoice({ data: { ...paidInvoice, totalKwh: 12345, amountDue: 7 }, isLoading: false })

    const { container } = renderDetail()
    expect(row(container, 'Total kWh')).toBe('12,345')
    expect(row(container, 'Amount due')).toBe('$7.00')
  })
})
