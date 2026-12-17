import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render } from '@testing-library/react'
import { useGetAccountsQuery, useGetInvoicesQuery } from '../../app/customerApi.ts'
import InvoicesList from './InvoicesList.tsx'

// test-setup mocks customerApi as one `customerApi` object, but InvoicesList
// imports the named hooks directly, so this file re-declares the module with
// named mocks it can drive per test.
vi.mock('../../app/customerApi.ts', () => ({
  GATEWAY_URL: 'https://gateway.test',
  customerApi: { util: { resetApiState: vi.fn() } },
  useGetAccountsQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
  useGetAccountQuery: vi.fn(),
  useGetMetersQuery: vi.fn(),
  useGetMeterQuery: vi.fn(),
  useGetInvoicesQuery: vi.fn(() => ({ data: [], isLoading: false, error: null })),
  useGetInvoiceQuery: vi.fn(),
  useGetUsageQuery: vi.fn(),
  useGetUsageSummaryQuery: vi.fn(),
  useGetMeQuery: vi.fn(),
  useUpdateAccountWebhookMutation: vi.fn(),
}))

// test-setup's Link renders only its children, which hides the route target.
// Render a real anchor so the invoice detail route is assertable.
vi.mock('react-router-dom', () => ({
  Link: ({ to, children }: { to: string; children: React.ReactNode }) => (
    <a href={to}>{children}</a>
  ),
}))

const accounts = [
  { id: 'ACC-1', name: 'Account 1' },
  { id: 'ACC-2', name: 'Account 2' },
]

const invoice = {
  id: 'INV-1',
  accountId: 'ACC-1',
  periodStart: new Date('2026-01-01T00:00:00Z'),
  periodEnd: new Date('2026-01-31T00:00:00Z'),
  ratePlanType: 'TimeOfUse',
  totalKwh: 150,
  amountDue: 45.99,
  status: 'Paid',
}

type QueryResult = { data: unknown; isLoading: boolean; error?: unknown }

function setAccounts(value: QueryResult) {
  vi.mocked(useGetAccountsQuery).mockReturnValue(value as never)
}

function setInvoices(value: QueryResult) {
  vi.mocked(useGetInvoicesQuery).mockReturnValue(value as never)
}

function texts(container: HTMLElement, selector: string): (string | null)[] {
  return Array.from(container.querySelectorAll(selector)).map((el) => el.textContent)
}

beforeEach(() => {
  setAccounts({ data: accounts, isLoading: false })
  setInvoices({ data: [invoice], isLoading: false })
})

describe('InvoicesList', () => {
  it('renders the loading state while accounts are loading', () => {
    setAccounts({ data: undefined, isLoading: true })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toBe('Loading invoices...')
    expect(container.querySelector('table')).toBeNull()
  })

  it('renders the loading state while invoices load for the selected account', () => {
    setInvoices({ data: undefined, isLoading: true })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toBe('Loading invoices...')
  })

  it('renders the accounts error when accounts fail to load', () => {
    setAccounts({ data: undefined, isLoading: false, error: { status: 403 } })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toContain('Failed to load accounts:')
    expect(container.textContent).toContain('403')
  })

  it('skips the invoice query when there are no accounts', () => {
    setAccounts({ data: [], isLoading: false })
    setInvoices({ data: [], isLoading: false })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toContain('0 invoiced')
    expect(container.textContent).toContain('No invoices yet.')
    expect(container.querySelectorAll('select option')).toHaveLength(0)
    expect(vi.mocked(useGetInvoicesQuery)).toHaveBeenCalledWith('', { skip: true })
  })

  it('renders the invoice count and the table headers', () => {
    const { container } = render(<InvoicesList />)

    expect(container.querySelector('span')?.textContent).toBe('1 invoiced')
    expect(texts(container, 'th')).toEqual([
      'Period',
      'Rate plan',
      'kWh',
      'Amount due',
      'Status',
    ])
  })

  it('renders period, rate plan, kWh, amount due and status for each invoice', () => {
    const { container } = render(<InvoicesList />)

    const bodyRows = container.querySelectorAll('tbody tr')
    expect(bodyRows).toHaveLength(1)

    const cells = texts(container, 'tbody td')
    expect(cells).toHaveLength(5)
    expect(cells[0]).toMatch(/\d{1,2}\/\d{1,2}\/\d{4}/)
    expect(cells[1]).toBe('TimeOfUse')
    expect(cells[2]).toBe('150')
    expect(cells[3]).toBe('$45.99')
    expect(cells[4]).toBe('Paid')
  })

  it('formats amountDue to two decimals and kWh with a thousands separator', () => {
    setInvoices({ data: [{ ...invoice, amountDue: 7, totalKwh: 12345 }], isLoading: false })

    const cells = texts(render(<InvoicesList />).container, 'tbody td')
    expect(cells[2]).toBe('12,345')
    expect(cells[3]).toBe('$7.00')
  })

  it('renders a dash when the invoice status is null', () => {
    setInvoices({ data: [{ ...invoice, status: null }], isLoading: false })

    const cells = texts(render(<InvoicesList />).container, 'tbody td')
    expect(cells[4]).toBe('—')
  })

  it('links each row to that invoice detail route', () => {
    const { container } = render(<InvoicesList />)

    const link = container.querySelector('a')
    expect(link?.getAttribute('href')).toBe('/invoices/ACC-1/INV-1')
    expect(link?.textContent).toBe('Paid')
  })

  it('renders the empty state when the account has no invoices', () => {
    setInvoices({ data: [], isLoading: false })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toContain('0 invoiced')
    expect(container.textContent).toContain('No invoices yet.')
    expect(container.querySelector('tbody')).toBeNull()
  })

  it('renders the invoices error when the invoice query fails', () => {
    setInvoices({ data: undefined, isLoading: false, error: { status: 500 } })

    const { container } = render(<InvoicesList />)
    expect(container.textContent).toContain('Failed to load invoices:')
    expect(container.textContent).toContain('500')
    expect(container.querySelector('table')).toBeNull()
  })

  it('refetches invoices for the account chosen in the select', () => {
    const { container } = render(<InvoicesList />)

    const accountSelect = container.querySelector('select')
    expect(accountSelect).toBeTruthy()
    expect((accountSelect as HTMLSelectElement).value).toBe('ACC-1')
    expect(texts(container, 'option')).toEqual(['ACC-1', 'ACC-2'])

    fireEvent.change(accountSelect as HTMLSelectElement, { target: { value: 'ACC-2' } })

    expect((accountSelect as HTMLSelectElement).value).toBe('ACC-2')
    const invoiceArgs = vi.mocked(useGetInvoicesQuery).mock.calls.map((call) => call[0])
    expect(invoiceArgs).toContain('ACC-2')
  })
})
