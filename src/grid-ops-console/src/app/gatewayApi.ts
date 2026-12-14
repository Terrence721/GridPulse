/// <reference types="vite/client" />

import { createApi, fetchBaseQuery } from '@reduxjs/toolkit/query/react'
import type { BaseQueryFn, FetchArgs, FetchBaseQueryError } from '@reduxjs/toolkit/query'
import { UserManager, User } from 'oidc-client-ts'
import { userManager } from '../auth/userManager.ts'

export const GATEWAY_URL = import.meta.env.VITE_GATEWAY_URL || 'http://localhost:5106'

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
export function createGatewayBaseQuery(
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

export const gatewayBaseQuery = createGatewayBaseQuery(userManager)

export interface WorkOrder {
  id: string
  hazardType: string
  meterId: string | null
  accountId: string | null
  streetName: string | null
  streetNumber: number | null
  description: string
  assignedCrew: string | null
  status: string
  outageId: string | null
  createdAt: string
  updatedAt: string
  crewStartedAt: string | null
  crewStoppedAt: string | null
}

export interface Outage {
  id: string
  streetName: string
  streetNumberRangeStart: number
  streetNumberRangeEnd: number
  detectedAt: string
  status: string
}

export interface WorkOrderDetail {
  workOrder: WorkOrder
  outage: Outage | null
}

export interface GeocodeResult {
  latitude: number
  longitude: number
}

export interface GeocodeAddress {
  streetNumber: number | null
  streetName: string | null
}

export const gatewayApi = createApi({
  reducerPath: 'gatewayApi',
  baseQuery: gatewayBaseQuery,
  tagTypes: ['WorkOrders'],
  endpoints: (builder) => ({
    getWorkOrders: builder.query<WorkOrder[], void>({
      query: () => '/api/work-orders',
      providesTags: () => ['WorkOrders'],
    }),
    getOutages: builder.query<Outage[], void>({
      query: () => '/api/outages',
    }),
    getWorkOrder: builder.query<WorkOrderDetail, string>({
      query: (id) => `/api/work-orders/${id}`,
      providesTags: () => ['WorkOrders'],
    }),
    geocodeAddress: builder.query<GeocodeResult, GeocodeAddress>({
      query: ({ streetNumber, streetName }) =>
        `/api/geocode?${new URLSearchParams({ streetNumber: String(streetNumber ?? ''), streetName: String(streetName ?? '') })}`,
    }),
    updateWorkOrderStatus: builder.mutation<WorkOrder, { id: string; status: string }>({
      query: ({ id, status }) => ({
        url: `/api/work-orders/${id}/status`,
        method: 'PATCH',
        body: { status },
      }),
      invalidatesTags: () => ['WorkOrders'],
    }),
    setWorkOrderSession: builder.mutation<WorkOrder, { id: string; action: string }>({
      query: ({ id, action }) => ({
        url: `/api/work-orders/${id}/session`,
        method: 'POST',
        body: { action },
      }),
      invalidatesTags: () => ['WorkOrders'],
    }),
  }),
})

export const {
  useGetWorkOrdersQuery,
  useGetOutagesQuery,
  useGetWorkOrderQuery,
  useLazyGeocodeAddressQuery,
  useUpdateWorkOrderStatusMutation,
  useSetWorkOrderSessionMutation,
} = gatewayApi
