import { createApi, fetchBaseQuery } from '@reduxjs/toolkit/query/react'
import { User } from 'oidc-client-ts'
import { oidcConfig } from '../auth/oidcConfig.ts'

function getAccessToken(): string | undefined {
  const key = `oidc.user:${oidcConfig.authority}:${oidcConfig.client_id}`
  const stored = sessionStorage.getItem(key)
  return stored ? User.fromStorageString(stored).access_token : undefined
}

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
  baseQuery: fetchBaseQuery({
    // The Aspire AppHost injects VITE_GATEWAY_URL for the dev server, but the
    // console must not crash on a host that omits it (or on `vite preview`
    // with no build-time env file): fall back to the gateway's dev-server
    // address instead of building requests against `undefined`.
    baseUrl: import.meta.env.VITE_GATEWAY_URL || 'http://localhost:5106',
    prepareHeaders: (headers) => {
      const token = getAccessToken()
      if (token) {
        headers.set('Authorization', `Bearer ${token}`)
      }
      return headers
    },
  }),
  endpoints: (builder) => ({
    getWorkOrders: builder.query<WorkOrder[], void>({
      query: () => '/api/work-orders',
    }),
    getOutages: builder.query<Outage[], void>({
      query: () => '/api/outages',
    }),
    getWorkOrder: builder.query<WorkOrderDetail, string>({
      query: (id) => `/api/work-orders/${id}`,
    }),
    geocodeAddress: builder.query<GeocodeResult, GeocodeAddress>({
      query: ({ streetNumber, streetName }) =>
        `/api/geocode?${new URLSearchParams({ streetNumber: String(streetNumber ?? ''), streetName: streetName ?? '' })}`,
    }),
  }),
})

export const { useGetWorkOrdersQuery, useGetOutagesQuery, useGetWorkOrderQuery, useLazyGeocodeAddressQuery } = gatewayApi
