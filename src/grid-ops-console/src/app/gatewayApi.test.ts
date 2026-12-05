import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { oidcConfig } from '../auth/oidcConfig.ts'

vi.unmock('./gatewayApi.ts')
vi.stubEnv('VITE_GATEWAY_URL', 'https://gateway.test')

const { gatewayApi } = await import('./gatewayApi.ts')
const { store } = await import('./store.ts')

function mockJsonFetch(body: unknown) {
  return vi.fn<typeof fetch>(async () =>
    new Response(JSON.stringify(body), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    }),
  )
}

function getRecordedRequest(fetchMock: ReturnType<typeof mockJsonFetch>, index = 0): Request {
  const call = fetchMock.mock.calls[index]
  expect(call).toBeDefined()
  return call![0] as Request
}

describe('gatewayApi and store', () => {
  const storageKey = `oidc.user:${oidcConfig.authority}:${oidcConfig.client_id}`

  beforeEach(() => {
    sessionStorage.clear()
    store.dispatch(gatewayApi.util.resetApiState())
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('attaches the OIDC Bearer token from sessionStorage when present', async () => {
    sessionStorage.setItem(
      storageKey,
      JSON.stringify({
        access_token: 'test-access-token',
        token_type: 'Bearer',
        profile: { sub: 'user-1' },
      }),
    )

    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(gatewayApi.endpoints.getWorkOrders.initiate())

    expect(result.data).toEqual([])
    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/work-orders')
    expect(req.headers.get('Authorization')).toBe('Bearer test-access-token')
  })

  it('omits Authorization header when no stored OIDC user exists', async () => {
    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(gatewayApi.endpoints.getOutages.initiate())

    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/outages')
    expect(req.headers.get('Authorization')).toBeNull()
  })

  it('requests work order detail by id', async () => {
    const fetchMock = mockJsonFetch({ workOrder: { id: 'wo-77' }, outage: null })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(gatewayApi.endpoints.getWorkOrder.initiate('wo-77'))

    expect(result.data).toEqual({ workOrder: { id: 'wo-77' }, outage: null })
    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/work-orders/wo-77')
  })

  it('builds geocode query parameters and coerces null address parts to empty strings', async () => {
    const fetchMock = mockJsonFetch({ latitude: 42.3, longitude: -83.0 })
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(
      gatewayApi.endpoints.geocodeAddress.initiate({ streetNumber: 120, streetName: 'Main St' }),
    )
    expect(getRecordedRequest(fetchMock, 0).url).toBe(
      'https://gateway.test/api/geocode?streetNumber=120&streetName=Main+St',
    )

    await store.dispatch(
      gatewayApi.endpoints.geocodeAddress.initiate({ streetNumber: null, streetName: null }),
    )
    expect(getRecordedRequest(fetchMock, 1).url).toBe(
      'https://gateway.test/api/geocode?streetNumber=&streetName=',
    )
  })
})
