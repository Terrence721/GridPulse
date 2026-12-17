import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, waitFor } from '@testing-library/react'
import {
  useGetAccountsQuery,
  useGetMeQuery,
  useGetMetersQuery,
  useUpdateAccountWebhookMutation,
} from '../../app/customerApi.ts'
import AccountPage from './AccountPage.tsx'

// test-setup mocks customerApi as one `customerApi` object, but AccountPage
// imports the named hooks directly, so this file re-declares the module with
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

const accounts = [
  { id: 'ACC-1', name: 'Account 1', contactWebhookUrl: 'https://hooks1.example.com' },
  { id: 'ACC-2', name: 'Account 2', contactWebhookUrl: 'https://hooks2.example.com' },
]

const meters = [
  { meterId: 'MTR-1', accountId: 'ACC-1', streetNumber: '100', streetName: 'Michigan Ave' },
]

type QueryResult = { data: unknown; isLoading: boolean; error?: unknown }

function setQuery(hook: unknown, value: QueryResult) {
  ;(hook as { mockReturnValue: (v: QueryResult) => unknown }).mockReturnValue(value)
}

function setMutation(updateWebhook: unknown, state: { isLoading: boolean; error?: unknown }) {
  vi.mocked(useUpdateAccountWebhookMutation).mockReturnValue([updateWebhook, state] as never)
}

function texts(container: HTMLElement, selector: string): (string | null)[] {
  return Array.from(container.querySelectorAll(selector)).map((el) => el.textContent)
}

function submitButton(container: HTMLElement) {
  return container.querySelector('button[type="submit"]') as HTMLButtonElement
}

function webhookInput(container: HTMLElement) {
  return container.querySelector('input[type="url"]') as HTMLInputElement
}

beforeEach(() => {
  setQuery(useGetMeQuery, { data: { name: 'Test User' }, isLoading: false })
  setQuery(useGetAccountsQuery, { data: accounts, isLoading: false })
  setQuery(useGetMetersQuery, { data: meters, isLoading: false })
  setMutation(vi.fn(async () => ({ data: {} })), { isLoading: false })
})

describe('AccountPage', () => {
  it('renders the loading state while accounts load', () => {
    setQuery(useGetAccountsQuery, { data: undefined, isLoading: true })

    const { container } = render(<AccountPage />)
    expect(container.textContent).toBe('Loading account...')
    expect(container.querySelector('form')).toBeNull()
  })

  it('renders the loading state while meters load', () => {
    setQuery(useGetMetersQuery, { data: undefined, isLoading: true })

    const { container } = render(<AccountPage />)
    expect(container.textContent).toBe('Loading account...')
  })

  it('renders the accounts error when accounts fail to load', () => {
    setQuery(useGetAccountsQuery, { data: undefined, isLoading: false, error: { status: 401 } })

    const { container } = render(<AccountPage />)
    expect(container.textContent).toContain('Failed to load account:')
    expect(container.textContent).toContain('401')
  })

  it('shows "No accounts found." and disables the webhook form when there are no accounts', () => {
    setQuery(useGetAccountsQuery, { data: [], isLoading: false })

    const { container } = render(<AccountPage />)
    expect(container.textContent).toContain('No accounts found.')
    expect(container.querySelector('select')).toBeNull()
    expect(webhookInput(container)).toBeDisabled()
    expect(submitButton(container)).toBeDisabled()
  })

  it('shows the signed-in name from the me query, and omits it when absent', () => {
    const { container } = render(<AccountPage />)
    expect(texts(container, 'span')).toContain('Test User')

    setQuery(useGetMeQuery, { data: undefined, isLoading: false })
    const anonymous = render(<AccountPage />).container
    expect(anonymous.textContent).not.toContain('Test User')
  })

  it('renders one option per account and defaults to the first', () => {
    const { container } = render(<AccountPage />)

    const accountSelect = container.querySelector('select') as HTMLSelectElement
    expect(accountSelect.value).toBe('ACC-1')
    expect(texts(container, 'option')).toEqual(['ACC-1', 'ACC-2'])
  })

  it('renders the meters error when the meters query fails', () => {
    setQuery(useGetMetersQuery, { data: undefined, isLoading: false, error: { status: 503 } })

    const { container } = render(<AccountPage />)
    expect(container.textContent).toContain('Failed to load meters:')
    expect(container.textContent).toContain('503')
  })

  it('shows "No meters found." with a zero count when there are no meters', () => {
    setQuery(useGetMetersQuery, { data: [], isLoading: false })

    const { container } = render(<AccountPage />)
    expect(texts(container, 'span')).toContain('0 meters')
    expect(container.textContent).toContain('No meters found.')
    expect(container.querySelector('tbody')).toBeNull()
  })

  it('renders the meters table with meter, account and location', () => {
    const { container } = render(<AccountPage />)

    expect(texts(container, 'th')).toEqual(['Meter', 'Account', 'Location'])
    expect(texts(container, 'span')).toContain('1 meters')

    const cells = texts(container, 'tbody td')
    expect(cells).toEqual(['MTR-1', 'ACC-1', '100 Michigan Ave'])
    expect(container.querySelector('td.font-mono')?.textContent).toBe('MTR-1')
  })

  it('starts with an empty webhook, which makes the form dirty and submittable', () => {
    const { container } = render(<AccountPage />)

    expect(webhookInput(container).value).toBe('')
    expect(webhookInput(container)).not.toBeDisabled()
    expect(submitButton(container)).not.toBeDisabled()
    expect(submitButton(container)?.textContent).toBe('Save webhook')
  })

  it('disables submit when the webhook matches the account value', () => {
    const { container } = render(<AccountPage />)

    fireEvent.change(webhookInput(container), { target: { value: accounts[0].contactWebhookUrl } })
    expect(submitButton(container)).toBeDisabled()
  })

  it('saves the webhook and shows "Saved."', async () => {
    const updateWebhook = vi.fn(async () => ({ data: {} }))
    setMutation(updateWebhook, { isLoading: false })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks9.example.com' } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)

    expect(updateWebhook).toHaveBeenCalledWith({
      id: 'ACC-1',
      contactWebhookUrl: 'https://hooks9.example.com',
    })
    await waitFor(() => expect(texts(container, 'span')).toContain('Saved.'))
  })

  it('does not call the mutation when the webhook is not dirty', () => {
    const updateWebhook = vi.fn(async () => ({ data: {} }))
    setMutation(updateWebhook, { isLoading: false })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: accounts[0].contactWebhookUrl } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)

    expect(updateWebhook).not.toHaveBeenCalled()
    expect(texts(container, 'span')).not.toContain('Saved.')
  })

  it('shows the save error when the mutation fails', async () => {
    const updateWebhook = vi.fn(async () => {
      throw new Error('rejected')
    })
    setMutation(updateWebhook, { isLoading: false, error: { status: 500, message: 'boom' } })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks9.example.com' } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)

    await waitFor(() => expect(container.textContent).toContain('Failed to save:'))
    expect(container.textContent).toContain('500')
    expect(texts(container, 'span')).not.toContain('Saved.')
  })

  it('shows "Saving…" and disables the form while the mutation is in flight', async () => {
    let resolveSave: () => void = () => undefined
    const updateWebhook = vi.fn(
      () =>
        new Promise((resolve) => {
          resolveSave = () => resolve({ data: {} })
        }),
    )
    setMutation(updateWebhook, { isLoading: true })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks9.example.com' } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)

    expect(submitButton(container).textContent).toBe('Saving…')
    expect(submitButton(container)).toBeDisabled()
    expect(webhookInput(container)).toBeDisabled()

    resolveSave()
    await waitFor(() => expect(updateWebhook).toHaveBeenCalled())
  })

  it('switching accounts loads that account webhook and clears the saved flag', async () => {
    const updateWebhook = vi.fn(async () => ({ data: {} }))
    setMutation(updateWebhook, { isLoading: false })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks9.example.com' } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)
    await waitFor(() => expect(texts(container, 'span')).toContain('Saved.'))

    fireEvent.change(container.querySelector('select') as HTMLSelectElement, {
      target: { value: 'ACC-2' },
    })

    expect(webhookInput(container).value).toBe(accounts[1].contactWebhookUrl)
    expect(texts(container, 'span')).not.toContain('Saved.')
  })

  it('typing after a save clears the "Saved." status', async () => {
    const updateWebhook = vi.fn(async () => ({ data: {} }))
    setMutation(updateWebhook, { isLoading: false })

    const { container } = render(<AccountPage />)
    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks9.example.com' } })
    fireEvent.submit(container.querySelector('form') as HTMLFormElement)
    await waitFor(() => expect(texts(container, 'span')).toContain('Saved.'))

    fireEvent.change(webhookInput(container), { target: { value: 'https://hooks10.example.com' } })
    expect(texts(container, 'span')).not.toContain('Saved.')
  })
})
