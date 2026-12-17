import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { UserManager, WebStorageStateStore } from 'oidc-client-ts'
import type { BaseQueryApi } from '@reduxjs/toolkit/query'
import { oidcConfig } from '../auth/oidcConfig.ts'

vi.unmock('./customerApi.ts')

vi.stubEnv('VITE_GATEWAY_URL', 'https://gateway.test')

const { customerApi, createCustomerBaseQuery } = await import('./customerApi.ts')
const { store } = await import('./store.ts')
const customerEndpoints: any = customerApi.endpoints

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

function urlOf(input: RequestInfo | URL): string {
  if (typeof input === 'string') return input
  if (input instanceof URL) return input.href
  return input.url
}

// Array.prototype.findLastIndex is ES2023 and this project targets ES2022
function lastIndexMatching(values: string[], pred: (v: string) => boolean): number {
  for (let i = values.length - 1; i >= 0; i -= 1) {
    if (pred(values[i])) return i
  }
  return -1
}

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

// A BaseQueryApi stub: fetchBaseQuery only reads these fields off `api`, so the retry logic can be
// exercised without a Redux store.
const stubApi = { signal: undefined } as unknown as BaseQueryApi

// Every fetch a silent renewal makes, in the order oidc-client-ts makes them:
//   GET  {authority}/.well-known/openid-configuration  -> metadata (token/userinfo endpoints)
//   POST {authority}/connect/token                     -> grant_type=refresh_token exchange
//   GET  {authority}/connect/userinfo                  -> claims (loadUserInfo: true)
// Renewal reuses the module-singleton UserManager, whose MetadataService caches metadata for the
// whole test file, so only the FIRST renewal in a file performs the discovery GET.
const RENEWED_TOKEN = 'renewed-access-token'

const discoveryMetadata = {
  issuer: oidcConfig.authority,
  authorization_endpoint: `${oidcConfig.authority}/connect/authorize`,
  token_endpoint: `${oidcConfig.authority}/connect/token`,
  userinfo_endpoint: `${oidcConfig.authority}/connect/userinfo`,
  end_session_endpoint: `${oidcConfig.authority}/connect/logout`,
}

describe('customerApi and store', () => {
  const storageKey = `oidc.user:${oidcConfig.authority}:${oidcConfig.client_id}`

  // Shared: valid stored user with refresh_token and scope (required for oidc-client-ts renewal)
  const validStoredUser = {
    access_token: 'old-access-token',
    refresh_token: 'refresh-token-123',
    token_type: 'Bearer',
    profile: { sub: 'user-1' },
    scope: 'openid profile roles billing-api offline_access',
    expires_at: Date.now() / 1000 + 3600, // expires in 1 hour
  }

  const storageObj = () => JSON.stringify(validStoredUser)

  beforeEach(() => {
    vi.clearAllMocks()
    sessionStorage.clear()
    store.dispatch(customerApi.util.resetApiState())
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('attaches the OIDC Bearer token from sessionStorage when present', async () => {
    sessionStorage.setItem(storageKey, storageObj())

    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccounts.initiate())

    expect(result.data).toEqual([])
    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/customer/accounts')
    expect(req.headers.get('Authorization')).toBe('Bearer old-access-token')
  })

  it('omits Authorization header when no stored OIDC user exists', async () => {
    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(customerEndpoints.getMeters.initiate())

    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/customer/meters')
    expect(req.headers.get('Authorization')).toBeNull()
  })

  it('requests account by id', async () => {
    const fetchMock = mockJsonFetch({ id: 'acc-77', contactWebhookUrl: '' })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccount.initiate('acc-77'))

    expect(result.data).toEqual({ id: 'acc-77', contactWebhookUrl: '' })
    const req = getRecordedRequest(fetchMock)
    expect(req.url).toBe('https://gateway.test/api/customer/accounts/acc-77')
  })

  it('puts the webhook body on the account update endpoint', async () => {
    const fetchMock = mockJsonFetch({ id: 'acc-99', contactWebhookUrl: 'https://hooks.test/x' })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(
      customerEndpoints.updateAccountWebhook.initiate({
        id: 'acc-99',
        contactWebhookUrl: 'https://hooks.test/x',
      }),
    )

    expect(result.data).toEqual({ id: 'acc-99', contactWebhookUrl: 'https://hooks.test/x' })
    const req = getRecordedRequest(fetchMock)
    expect(req.method).toBe('PUT')
    expect(req.url).toBe('https://gateway.test/api/customer/accounts/acc-99')
    expect(await req.text()).toBe('{"contactWebhookUrl":"https://hooks.test/x"}')
  })

  it('builds usage query parameters and omits empty from/to', async () => {
    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(
      customerEndpoints.getUsage.initiate({
        accountId: 'acc-1',
        from: '2026-01-01T00:00:00Z',
        to: '2026-01-31T00:00:00Z',
      }),
    )
    expect(getRecordedRequest(fetchMock, 0).url).toBe(
      'https://gateway.test/api/customer/usage/acc-1?from=2026-01-01T00%3A00%3A00Z&to=2026-01-31T00%3A00%3A00Z',
    )

    await store.dispatch(customerEndpoints.getUsage.initiate({ accountId: 'acc-2' }))
    expect(getRecordedRequest(fetchMock, 1).url).toBe('https://gateway.test/api/customer/usage/acc-2')
  })

  it('builds URLs for the meter, invoice, usage-summary and profile endpoints', async () => {
    const fetchMock = mockJsonFetch({})
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(customerEndpoints.getMeter.initiate('mtr-5'))
    await store.dispatch(customerEndpoints.getInvoices.initiate('acc-3'))
    await store.dispatch(customerEndpoints.getInvoice.initiate({ accountId: 'acc-3', id: 'inv-9' }))
    await store.dispatch(customerEndpoints.getUsageSummary.initiate('acc-3'))
    await store.dispatch(customerEndpoints.getMe.initiate())

    expect(fetchMock.mock.calls.map((call) => urlOf(call[0]))).toEqual([
      'https://gateway.test/api/customer/meters/mtr-5',
      'https://gateway.test/api/customer/invoices/acc-3',
      'https://gateway.test/api/customer/invoices/acc-3/inv-9',
      'https://gateway.test/api/customer/usage/acc-3/summary',
      'https://gateway.test/api/me',
    ])
  })

  it('keeps a partial usage range when only from or only to is given', async () => {
    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(customerEndpoints.getUsage.initiate({ accountId: 'acc-3', from: '2026-06-01' }))
    expect(getRecordedRequest(fetchMock, 0).url).toBe(
      'https://gateway.test/api/customer/usage/acc-3?from=2026-06-01',
    )

    await store.dispatch(customerEndpoints.getUsage.initiate({ accountId: 'acc-4', to: '2026-06-30' }))
    expect(getRecordedRequest(fetchMock, 1).url).toBe(
      'https://gateway.test/api/customer/usage/acc-4?to=2026-06-30',
    )
  })

  it('treats unparsable stored OIDC JSON as no session', async () => {
    sessionStorage.setItem(storageKey, 'not-json')

    const fetchMock = mockJsonFetch([])
    vi.stubGlobal('fetch', fetchMock)

    await store.dispatch(customerEndpoints.getAccounts.initiate())

    expect(getRecordedRequest(fetchMock).headers.get('Authorization')).toBeNull()
  })

  it('renews on a 401 that arrives as a PARSING_ERROR', async () => {
    sessionStorage.setItem(storageKey, storageObj())

    let gatewayAttempts = 0
    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = urlOf(input)

      if (url.startsWith('https://gateway.test/')) {
        gatewayAttempts += 1
        // A plain-text 401 body: RTK reports PARSING_ERROR with originalStatus 401
        return gatewayAttempts === 1
          ? new Response('unauthorized', { status: 401 })
          : jsonResponse([])
      }
      if (url.includes('/.well-known/openid-configuration')) {
        return jsonResponse(discoveryMetadata)
      }
      if (url.includes('/connect/token')) {
        return jsonResponse({ access_token: RENEWED_TOKEN, token_type: 'Bearer', expires_in: 3600 })
      }
      if (url.includes('/connect/userinfo')) {
        return jsonResponse({ sub: 'user-1' })
      }

      return jsonResponse({ error: 'unexpected' }, 500)
    })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccounts.initiate())

    expect(result.data).toEqual([])
    expect(gatewayAttempts).toBe(2)
  })

  it('renews token on 401 and retries once when refresh produces a new token', async () => {
    sessionStorage.setItem(storageKey, storageObj())

    let gatewayAttempts = 0
    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = urlOf(input)

      // Gateway call: first attempt answers 401, the single retry answers 200
      if (url.startsWith('https://gateway.test/')) {
        gatewayAttempts += 1
        return gatewayAttempts === 1
          ? jsonResponse({ error: 'invalid_token' }, 401)
          : jsonResponse([])
      }

      // OIDC renewal chain (order: discovery, then refresh-token exchange, then userinfo)
      if (url.includes('/.well-known/openid-configuration')) {
        return jsonResponse(discoveryMetadata)
      }
      if (url.includes('/connect/token')) {
        return jsonResponse({
          access_token: RENEWED_TOKEN,
          token_type: 'Bearer',
          expires_in: 3600,
        })
      }
      if (url.includes('/connect/userinfo')) {
        return jsonResponse({ sub: 'user-1' })
      }

      // Should not reach here
      return jsonResponse({ error: 'unexpected' }, 500)
    })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccounts.initiate())

    expect(result.data).toEqual([])
    expect(gatewayAttempts).toBe(2)

    const urls = fetchMock.mock.calls.map((call) => urlOf(call[0]))
    // At most one discovery GET (the singleton UserManager caches metadata across tests in this file)
    expect(urls.filter((u) => u.includes('/.well-known/openid-configuration')).length).toBeLessThanOrEqual(1)
    // Exactly one refresh-token exchange, one userinfo call, and no second retry
    expect(urls.filter((u) => u.includes('/connect/token'))).toHaveLength(1)
    expect(urls.filter((u) => u.includes('/connect/userinfo'))).toHaveLength(1)
    expect(urls.filter((u) => u.startsWith('https://gateway.test/'))).toHaveLength(2)

    // The exchange posted the stored refresh token. oidc-client-ts calls fetch with a string URL
    // and RequestInit (unlike RTK, which sends a Request object)
    const exchangeCall = fetchMock.mock.calls[urls.findIndex((u) => u.includes('/connect/token'))]
    const [exchangeInput, exchangeInit] = exchangeCall
    expect(exchangeInput).toBe(`${oidcConfig.authority}/connect/token`)
    expect(exchangeInit?.method).toBe('POST')
    const exchangeBody =
      exchangeInit?.body instanceof URLSearchParams
        ? exchangeInit.body.toString()
        : String(exchangeInit?.body ?? '')
    expect(exchangeBody).toContain('grant_type=refresh_token')
    expect(exchangeBody).toContain('refresh_token=refresh-token-123')

    // Renewal wrote the new token back to the state store, so the retry carries it
    expect(JSON.parse(sessionStorage.getItem(storageKey)!).access_token).toBe(RENEWED_TOKEN)
    const retry = fetchMock.mock.calls[lastIndexMatching(urls, (u) => u.startsWith('https://gateway.test/'))]
    expect((retry![0] as Request).headers.get('Authorization')).toBe(`Bearer ${RENEWED_TOKEN}`)
  })

  it('propagates 401 when refresh token is absent and renew cannot produce a new token', async () => {
    // No refresh token present — silent renew / refresh-token exchange will not produce a new token
    sessionStorage.setItem(
      storageKey,
      JSON.stringify({
        access_token: 'old-access-token',
        token_type: 'Bearer',
        profile: { sub: 'user-1' },
        // no refresh_token — renewal cannot proceed
      }),
    )

    const fetchMock = vi.fn<typeof fetch>(async () => {
      return jsonResponse({ error: 'invalid_token' }, 401)
    })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccounts.initiate())

    expect(result.error.status).toBe(401)
    // Only one fetch attempt since renewal cannot produce a new access token
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })

  it('propagates the original 401 when the refresh-token exchange fails', async () => {
    sessionStorage.setItem(storageKey, storageObj())

    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = urlOf(input)

      if (url.startsWith('https://gateway.test/')) {
        return jsonResponse({ error: 'invalid_token' }, 401)
      }
      if (url.includes('/.well-known/openid-configuration')) {
        return jsonResponse(discoveryMetadata)
      }
      if (url.includes('/connect/token')) {
        // IdentityServer rejects the (rotated/stale) refresh token
        return jsonResponse({ error: 'invalid_grant' }, 400)
      }

      return jsonResponse({ error: 'unexpected' }, 500)
    })
    vi.stubGlobal('fetch', fetchMock)

    const result = await store.dispatch(customerEndpoints.getAccounts.initiate())

    // The gateway 401 is surfaced unchanged, and it is not retried after a failed renewal
    expect(result.error).toMatchObject({ status: 401, data: { error: 'invalid_token' } })
    const urls = fetchMock.mock.calls.map((call) => urlOf(call[0]))
    expect(urls.filter((u) => u.startsWith('https://gateway.test/'))).toHaveLength(1)
    expect(urls.filter((u) => u.includes('/connect/token'))).toHaveLength(1)
  })

  it('renews without a live discovery request when metadata is seeded on the UserManager', async () => {
    sessionStorage.setItem(storageKey, storageObj())

    // A UserManager that carries the endpoints up front instead of discovering them
    const seededManager = new UserManager({
      ...oidcConfig,
      metadata: discoveryMetadata,
      userStore: new WebStorageStateStore({ store: sessionStorage }),
    })
    const baseQuery = createCustomerBaseQuery(seededManager)

    let gatewayAttempts = 0
    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = urlOf(input)

      if (url.startsWith('https://gateway.test/')) {
        gatewayAttempts += 1
        return gatewayAttempts === 1
          ? jsonResponse({ error: 'invalid_token' }, 401)
          : jsonResponse([])
      }
      if (url.includes('/connect/token')) {
        return jsonResponse({
          access_token: RENEWED_TOKEN,
          token_type: 'Bearer',
          expires_in: 3600,
        })
      }
      if (url.includes('/connect/userinfo')) {
        return jsonResponse({ sub: 'user-1' })
      }

      return jsonResponse({ error: 'unexpected' }, 500)
    })
    vi.stubGlobal('fetch', fetchMock)

    const result = await baseQuery('/api/customer/accounts', stubApi, {})

    expect(result.data).toEqual([])

    const urls = fetchMock.mock.calls.map((call) => urlOf(call[0]))
    // Seeded metadata replaces discovery entirely: no .well-known request at all
    expect(urls.some((u) => u.includes('/.well-known/openid-configuration'))).toBe(false)
    expect(gatewayAttempts).toBe(2)
    const retry = lastIndexMatching(urls, (u) => u.startsWith('https://gateway.test/'))
    expect((fetchMock.mock.calls[retry]![0] as Request).headers.get('Authorization')).toBe(
      `Bearer ${RENEWED_TOKEN}`,
    )
  })
})
