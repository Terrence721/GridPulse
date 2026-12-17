import { describe, it, expect, vi, beforeEach } from 'vitest'
import { act } from 'react'
import { renderHook, waitFor } from '@testing-library/react'
import { useUsageFeed } from './useUsageFeed.ts'

// A stand-in for HubConnection that records its handlers so the test can drive them.
function makeFakeConnection() {
  const handlers: Record<string, ((...args: unknown[]) => void)[]> = {}
  const connection = {
    on(method: string, cb: (...args: unknown[]) => void) {
      ;(handlers[method] ??= []).push(cb)
      return connection
    },
    off(method: string) {
      delete handlers[method]
      return connection
    },
    onreconnecting(cb: () => void) {
      handlers.__reconnecting = [cb]
      return connection
    },
    onreconnected(cb: () => void) {
      handlers.__reconnected = [cb]
      return connection
    },
    onclose(cb: () => void) {
      handlers.__close = [cb]
      return connection
    },
    start: vi.fn(async () => connection),
    stop: vi.fn(async () => connection),
    _handlers: handlers,
  }
  return connection
}

// Mock the SignalR client so no real hub connection is attempted under jsdom.
let fakeConnection: ReturnType<typeof makeFakeConnection>
let withUrlCall: { url: string; options: { accessTokenFactory: () => Promise<string> } } | undefined

const { mockLoadStoredUser } = vi.hoisted(() => ({
  mockLoadStoredUser: vi.fn(async (): Promise<{ access_token?: string } | undefined> => ({
    access_token: 'stored-token',
  })),
}))

vi.mock('@microsoft/signalr', () => {
  // A plain function so `new HubConnectionBuilder()` resolves to the returned builder.
  function HubConnectionBuilder() {
    const builder = {
      withUrl: vi.fn((url: string, options: { accessTokenFactory: () => Promise<string> }) => {
        withUrlCall = { url, options }
        return builder
      }),
      withAutomaticReconnect: vi.fn(() => builder),
      configureLogging: vi.fn(() => builder),
      build: vi.fn(() => fakeConnection),
    }
    return builder
  }
  return { HubConnectionBuilder, LogLevel: { None: 0 } }
})

vi.mock('../../app/customerApi.ts', () => ({
  GATEWAY_URL: 'https://gateway.test',
  loadStoredUser: mockLoadStoredUser,
}))

beforeEach(() => {
  fakeConnection = makeFakeConnection()
  withUrlCall = undefined
  vi.clearAllMocks()
  mockLoadStoredUser.mockResolvedValue({ access_token: 'stored-token' })
})

function emitAnomaly(payload: Record<string, unknown>) {
  fakeConnection._handlers.AnomalyDetected?.forEach((cb) => cb(payload))
}

describe('useUsageFeed', () => {
  it('starts the connection to the usage-feed hub and reports connected', async () => {
    const { result } = renderHook(() => useUsageFeed())

    expect(result.current.status).toBe('connecting')
    await waitFor(() => expect(result.current.status).toBe('connected'))
    expect(fakeConnection.start).toHaveBeenCalled()
    expect(withUrlCall?.url).toBe('https://gateway.test/hubs/usage-feed')
    // The anomaly handler and all lifecycle hooks were registered.
    expect(fakeConnection._handlers.AnomalyDetected).toHaveLength(1)
    expect(fakeConnection._handlers.__reconnecting).toHaveLength(1)
    expect(fakeConnection._handlers.__reconnected).toHaveLength(1)
    expect(fakeConnection._handlers.__close).toHaveLength(1)
  })

  it('supplies the stored access token to the hub and falls back to empty when absent', async () => {
    const { unmount } = renderHook(() => useUsageFeed())
    await waitFor(() => expect(fakeConnection.start).toHaveBeenCalled())
    await expect(withUrlCall!.options.accessTokenFactory()).resolves.toBe('stored-token')
    unmount()

    mockLoadStoredUser.mockResolvedValueOnce(undefined)
    renderHook(() => useUsageFeed())
    await waitFor(() => expect(fakeConnection.start).toHaveBeenCalledTimes(2))
    await expect(withUrlCall!.options.accessTokenFactory()).resolves.toBe('')
  })

  it('prepends received anomalies newest-first and fills missing fields with empty strings', async () => {
    const { result, unmount } = renderHook(() => useUsageFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    await act(async () => {
      emitAnomaly({
        meterId: 'MTR-0',
        accountId: 'ACC-0',
        lastSeenAt: '2026-09-17T10:00:00Z',
        receivedAt: '2026-09-17T10:00:01Z',
      })
    })
    await act(async () => {
      emitAnomaly({ meterId: 'MTR-1' })
    })

    expect(result.current.events).toHaveLength(2)
    // Newest first.
    expect(result.current.events[0]).toEqual({
      meterId: 'MTR-1',
      accountId: '',
      lastSeenAt: '',
      receivedAt: '',
    })
    expect(result.current.events[1].meterId).toBe('MTR-0')
    unmount()
  })

  it('caps the retained events at 50', async () => {
    const { result, unmount } = renderHook(() => useUsageFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    for (let i = 0; i < 51; i += 1) {
      await act(async () => {
        emitAnomaly({ meterId: `MTR-${i}`, accountId: 'ACC-0' })
      })
    }

    expect(result.current.events).toHaveLength(50)
    expect(result.current.events[0].meterId).toBe('MTR-50')
    expect(result.current.events[49].meterId).toBe('MTR-1')
    unmount()
  })

  it('tracks reconnecting, reconnected and closed lifecycle states', async () => {
    const { result } = renderHook(() => useUsageFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    await act(async () => {
      fakeConnection._handlers.__reconnecting[0]()
    })
    expect(result.current.status).toBe('reconnecting')

    await act(async () => {
      fakeConnection._handlers.__reconnected[0]()
    })
    expect(result.current.status).toBe('connected')

    await act(async () => {
      fakeConnection._handlers.__close[0]()
    })
    expect(result.current.status).toBe('closed')
  })

  it('reports closed when the start handshake fails', async () => {
    fakeConnection.start.mockRejectedValueOnce(new Error('negotiation failed'))

    const { result } = renderHook(() => useUsageFeed())

    await waitFor(() => expect(result.current.status).toBe('closed'))
  })

  it('ignores a start result that settles after unmount', async () => {
    let resolveStart!: (value: unknown) => void
    fakeConnection.start.mockImplementationOnce(
      () => new Promise((resolve) => (resolveStart = resolve)) as never,
    )

    const { unmount } = renderHook(() => useUsageFeed())
    expect(fakeConnection.start).toHaveBeenCalled()
    unmount()

    // Settling after disposal must not touch state; the promise simply resolves.
    await act(async () => {
      resolveStart(fakeConnection)
    })
    expect(fakeConnection.stop).toHaveBeenCalled()
  })

  it('stops the connection and unsubscribes on unmount', async () => {
    const { result, unmount } = renderHook(() => useUsageFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    unmount()

    expect(fakeConnection.stop).toHaveBeenCalled()
    expect(fakeConnection._handlers.AnomalyDetected).toBeUndefined()
  })
})
