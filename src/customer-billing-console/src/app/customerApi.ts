/// <reference types="vite/client" />

import { createApi, fetchBaseQuery } from '@reduxjs/toolkit/query/react'
import type { BaseQueryFn, FetchArgs, FetchBaseQueryError } from '@reduxjs/toolkit/query'
import { UserManager, User } from 'oidc-client-ts'
import { userManager } from '../auth/userManager.ts'

export const GATEWAY_URL = import.meta.env.VITE_GATEWAY_URL || 'http://localhost:5108'

// The state-store key oidc-client-ts writes the cached user under:
// _userStoreKey is "user:{authority}:{client_id}" and the WebStorageStateStore
// prefixes it with "oidc." when hitting sessionStorage (effective key: oidc.user:{authority}:{client_id}).
function storageKeyFor(manager: UserManager): string {
  return `user:${manager.settings.authority}:${manager.settings.client_id}`
}

// Reads the cached user straight out of the manager's state store rather than getUser(), so
// that no userLoaded/userSignedOut events fire on every request. Returns undefined when the
// key is missing or unparsable.
export async function loadStoredUser(manager: UserManager): Promise<User | undefined> {
  try {
    const raw = await manager.settings.userStore.get(storageKeyFor(manager))
    return raw ? await User.fromStorageString(raw) : undefined
  } catch {
    return undefined
  }
}

// Silent renewal. When the cached user carries a refresh token, UserManager.signinSilent() takes the
// refresh-token path (no hidden iframe): it posts grant_type=refresh_token to the token endpoint and
// writes the renewed User back into the manager's state store. Bailing out on a missing refresh token
// keeps a session that cannot renew from firing a pointless silent-signin attempt.
export async function attemptSilentRenewal(
  manager: UserManager,
): Promise<{ success: boolean; newToken: string | undefined; previousToken: string | undefined }> {
  const previous = await loadStoredUser(manager)
  const previousToken = previous?.access_token

  // No refresh token — cannot renew, surface the original 401
  if (!previous?.refresh_token) {
    return { success: false, newToken: undefined, previousToken }
  }

  try {
    await manager.signinSilent()
  } catch {
    // Refresh-token exchange rejected / network failure — surface the original 401
    return { success: false, newToken: undefined, previousToken }
  }

  const newToken = (await loadStoredUser(manager))?.access_token
  // Only retry when renewal produced a token that differs from the one attempt 1 sent;
  // an identical token means the gateway would answer 401 again.
  return { success: Boolean(newToken) && newToken !== previousToken, newToken, previousToken }
}

// Builds the baseQuery for a specific UserManager: attaches the cached Bearer token, and on a
// 401 from the gateway performs one silent (refresh-token) renewal followed by exactly one retry.
// The retry only happens when renewal actually produced a new (different) access token; otherwise
// the original 401 is surfaced unchanged.
// Metadata (token/userinfo endpoints) is expected on the manager's settings — either discovered from
// the authority or seeded via UserManagerSettings.metadata — so this factory does no metadata work of
// its own and takes nothing but the manager.
export function createCustomerBaseQuery(
  manager: UserManager,
): BaseQueryFn<string | FetchArgs, unknown, FetchBaseQueryError> {
  const baseQuery = fetchBaseQuery({
    baseUrl: GATEWAY_URL,
    prepareHeaders: async (headers) => {
      const user = await loadStoredUser(manager)
      if (user?.access_token) {
        headers.set('Authorization', `Bearer ${user.access_token}`)
      }
      return headers
    },
  })

  return async (args, api, extraOptions) => {
    const attempt = await baseQuery(args, api, extraOptions)
    const unauthorized =
      attempt.error !== undefined &&
      (attempt.error.status === 401 ||
        (attempt.error.status === 'PARSING_ERROR' && attempt.error.originalStatus === 401))
    if (!unauthorized) return attempt

    const renewal = await attemptSilentRenewal(manager)
    if (!renewal.success) return attempt

    return baseQuery(args, api, extraOptions)
  }
}

export const customerBaseQuery = createCustomerBaseQuery(userManager)

export interface Account {
  id: string
  contactWebhookUrl: string
}

export interface Meter {
  meterId: string
  accountId: string
  streetName: string
  streetNumber: number
}

export interface Invoice {
  id: string
  accountId: string
  periodStart: string
  periodEnd: string
  totalKwh: number
  amountDue: number
  ratePlanType: string
  generatedAt: string
  dueDate: string
  status: string | null
}

export interface InvoiceDetail extends Invoice {
  paidAt: string | null
  stripeCheckoutSessionId: string | null
  stripePaymentIntentId: string | null
}

export interface UsageReading {
  accountId: string
  periodStart: string
  periodEnd: string
  totalKwh: number
}

export interface UsageSummary {
  accountId: string
  readingCount: number
  totalKwh: number
}

export interface UpdateAccountWebhookRequest {
  contactWebhookUrl: string
}

export interface Me {
  name: string | null
  claims: Record<string, unknown>
}

export const customerApi = createApi({
  reducerPath: 'customerApi',
  baseQuery: customerBaseQuery,
  tagTypes: ['Accounts', 'Meters', 'Invoices', 'Usage'],
  endpoints: (builder) => ({
    getAccounts: builder.query<Account[], void>({
      query: () => '/api/customer/accounts',
      providesTags: () => ['Accounts'],
    }),
    getAccount: builder.query<Account, string>({
      query: (id) => `/api/customer/accounts/${id}`,
      providesTags: () => ['Accounts'],
    }),
    getMeters: builder.query<Meter[], void>({
      query: () => '/api/customer/meters',
      providesTags: () => ['Meters'],
    }),
    getMeter: builder.query<Meter, string>({
      query: (meterId) => `/api/customer/meters/${meterId}`,
      providesTags: () => ['Meters'],
    }),
    getInvoices: builder.query<Invoice[], string>({
      query: (accountId) => `/api/customer/invoices/${accountId}`,
      providesTags: () => ['Invoices'],
    }),
    getInvoice: builder.query<InvoiceDetail, { accountId: string; id: string }>({
      query: ({ accountId, id }) => `/api/customer/invoices/${accountId}/${id}`,
      providesTags: () => ['Invoices'],
    }),
    getUsage: builder.query<UsageReading[], { accountId: string; from?: string; to?: string }>({
      query: ({ accountId, from, to }) => {
        const params = new URLSearchParams()
        if (from) params.set('from', from)
        if (to) params.set('to', to)
        const qs = params.toString()
        return qs ? `/api/customer/usage/${accountId}?${qs}` : `/api/customer/usage/${accountId}`
      },
      providesTags: () => ['Usage'],
    }),
    getUsageSummary: builder.query<UsageSummary, string>({
      query: (accountId) => `/api/customer/usage/${accountId}/summary`,
      providesTags: () => ['Usage'],
    }),
    updateAccountWebhook: builder.mutation<Account, { id: string; contactWebhookUrl: string }>({
      query: ({ id, contactWebhookUrl }) => ({
        url: `/api/customer/accounts/${id}`,
        method: 'PUT',
        body: { contactWebhookUrl },
      }),
      invalidatesTags: () => ['Accounts'],
    }),
    getMe: builder.query<Me, void>({
      query: () => '/api/me',
    }),
  }),
})

export const {
  useGetAccountsQuery,
  useGetAccountQuery,
  useGetMetersQuery,
  useGetMeterQuery,
  useGetInvoicesQuery,
  useGetInvoiceQuery,
  useGetUsageQuery,
  useGetUsageSummaryQuery,
  useUpdateAccountWebhookMutation,
  useGetMeQuery,
} = customerApi
