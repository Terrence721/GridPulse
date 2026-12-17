import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render } from '@testing-library/react'
import {
  useGetAccountsQuery,
  useGetUsageQuery,
  useGetUsageSummaryQuery,
} from '../../app/customerApi.ts'
import { useUsageFeed } from './useUsageFeed.ts'
import UsagePage from './UsagePage.tsx'

// test-setup mocks customerApi as a single `customerApi` object, but UsagePage
// imports the named hooks directly, so this file replaces the module with
// named mocks it can drive per test.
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

vi.mock('./useUsageFeed.ts', () => ({
  useUsageFeed: vi.fn(),
}))

const accounts = [
  { id: 'ACC-1', name: 'Test Account' },
  { id: 'ACC-2', name: 'Second Account' },
]

const readings = [
  {
    accountId: 'ACC-1',
    periodStart: new Date('2026-01-01T00:00:00Z'),
    periodEnd: new Date('2026-01-31T00:00:00Z'),
    totalKwh: 123,
  },
]

const okSummary = { accountId: 'ACC-1', readingCount: 1, totalKwh: 123 }

type QueryResult = { data: unknown; isLoading: boolean; error?: unknown }

function setAccounts(value: QueryResult) {
  vi.mocked(useGetAccountsQuery).mockReturnValue(value as never)
}

function setUsage(value: QueryResult) {
  vi.mocked(useGetUsageQuery).mockReturnValue(value as never)
}

function setSummary(value: QueryResult) {
  vi.mocked(useGetUsageSummaryQuery).mockReturnValue(value as never)
}

function setFeed(events: unknown[], status: string) {
  vi.mocked(useUsageFeed).mockReturnValue({ events, status } as never)
}

function texts(container: HTMLElement, selector: string): (string | null)[] {
  return Array.from(container.querySelectorAll(selector)).map((el) => el.textContent)
}

beforeEach(() => {
  setAccounts({ data: accounts, isLoading: false })
  setUsage({ data: readings, isLoading: false })
  setSummary({ data: okSummary, isLoading: false })
  setFeed([], 'connecting')
})

describe('UsagePage', () => {
  it('renders the loading state while accounts are loading', () => {
    setAccounts({ data: undefined, isLoading: true })

    const { container } = render(<UsagePage />)
    expect(container.textContent).toContain('Loading usage...')
    expect(container.querySelector('select')).toBeNull()
  })

  it('renders the accounts error when accounts fail to load', () => {
    setAccounts({ data: undefined, isLoading: false, error: { status: 401 } })

    const { container } = render(<UsagePage />)
    expect(container.textContent).toContain('Failed to load accounts:')
    expect(container.textContent).toContain('401')
  })

  it('skips the usage section entirely when there are no accounts', () => {
    setAccounts({ data: [], isLoading: false })

    const { container } = render(<UsagePage />)
    expect(container.querySelector('select')).toBeNull()
    expect(container.querySelector('svg')).toBeNull()
    // The live-anomalies section still renders.
    expect(texts(container, 'h3')).toEqual(['Live usage anomalies'])
    expect(container.textContent).toContain('No anomalies received yet.')
  })

  it('renders the summary, the chart and the readings table', () => {
    const { container } = render(<UsagePage />)

    expect(container.textContent).toContain('Readings')
    expect(container.textContent).toContain('Total kWh')
    expect(texts(container, '.tabular-nums')).toContain('1')

    const chart = container.querySelector('svg[role="img"]')
    expect(chart).toBeTruthy()
    expect(chart?.getAttribute('aria-label')).toBe('kWh usage per reading')

    expect(texts(container, 'th')).toEqual(['Period start', 'Period end', 'kWh'])

    const cells = texts(container, 'tbody td')
    expect(cells).toHaveLength(3)
    expect(cells[2]).toBe('123')
  })

  it('falls back to the readings length when the summary is missing', () => {
    setSummary({ data: undefined, isLoading: false })
    setUsage({ data: [readings[0], { ...readings[0], totalKwh: 20 }], isLoading: false })

    const { container } = render(<UsagePage />)
    expect(texts(container, '.tabular-nums')).toContain('2')
  })

  it('renders the usage error when the usage query fails', () => {
    setUsage({ data: undefined, isLoading: false, error: { status: 500 } })

    const { container } = render(<UsagePage />)
    expect(container.textContent).toContain('Failed to load usage:')
    expect(container.textContent).toContain('500')
  })

  it('renders the loading message while usage or summary is still loading', () => {
    setUsage({ data: undefined, isLoading: true })

    const { container } = render(<UsagePage />)
    expect(container.textContent).toContain('Loading usage...')

    setUsage({ data: readings, isLoading: false })
    setSummary({ data: undefined, isLoading: true })
    const again = render(<UsagePage />)
    expect(again.container.textContent).toContain('Loading usage...')
  })

  it('shows the empty-readings message when there are no readings', () => {
    setUsage({ data: [], isLoading: false })
    setSummary({ data: { accountId: 'ACC-1', readingCount: 0, totalKwh: 0 }, isLoading: false })

    const { container } = render(<UsagePage />)
    expect(container.textContent).toContain('No usage readings yet.')
    expect(container.querySelector('table')).toBeNull()
  })

  it('re-queries usage with the account chosen in the select', () => {
    const { container } = render(<UsagePage />)

    const accountSelect = container.querySelector('select')
    expect(accountSelect).toBeTruthy()
    expect((accountSelect as HTMLSelectElement).value).toBe('ACC-1')

    fireEvent.change(accountSelect as HTMLSelectElement, { target: { value: 'ACC-2' } })

    expect((accountSelect as HTMLSelectElement).value).toBe('ACC-2')
    const usageArgs = vi
      .mocked(useGetUsageQuery)
      .mock.calls.map((call) => (call[0] as { accountId: string }).accountId)
    expect(usageArgs).toContain('ACC-2')

    const summaryArgs = vi.mocked(useGetUsageSummaryQuery).mock.calls.map((call) => call[0])
    expect(summaryArgs).toContain('ACC-2')
  })

  it('renders the anomaly list with meterId and account info', () => {
    setFeed(
      [
        {
          meterId: 'MTR-1',
          accountId: 'ACC-1',
          lastSeenAt: '2026-09-17T10:00:00Z',
          receivedAt: '2026-09-17T10:00:01Z',
        },
      ],
      'connected',
    )

    const { container } = render(<UsagePage />)

    expect(container.querySelector('span.font-mono')?.textContent).toBe('MTR-1')
    expect(container.textContent).toContain('account ACC-1')
    expect(container.querySelectorAll('li')).toHaveLength(1)
  })

  it('maps the feed status to the status dot colour', () => {
    const view = render(<UsagePage />)
    expect(view.container.querySelector('.bg-slate-300')).toBeTruthy()

    setFeed([], 'connected')
    view.rerender(<UsagePage />)
    expect(view.container.querySelector('.bg-green-500')).toBeTruthy()

    setFeed([], 'reconnecting')
    view.rerender(<UsagePage />)
    expect(view.container.querySelector('.bg-amber-500')).toBeTruthy()

    setFeed([], 'closed')
    view.rerender(<UsagePage />)
    expect(view.container.querySelector('.bg-slate-300')).toBeTruthy()
  })
})
