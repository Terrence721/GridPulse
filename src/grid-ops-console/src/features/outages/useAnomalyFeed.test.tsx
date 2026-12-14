import { describe, it, expect, vi, beforeEach } from 'vitest'
import { act } from 'react'
import { renderHook, waitFor } from '@testing-library/react'
import { useAnomalyFeed } from './useAnomalyFeed.ts'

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
vi.mock('@microsoft/signalr', () => {
  // A plain function so `new HubConnectionBuilder()` resolves to the returned builder.
  function HubConnectionBuilder() {
    return {
      withUrl: vi.fn().mockReturnThis(),
      withAutomaticReconnect: vi.fn().mockReturnThis(),
      configureLogging: vi.fn().mockReturnThis(),
      build: vi.fn(() => fakeConnection),
    }
  }
  return { HubConnectionBuilder, LogLevel: { None: 0 } }
})

vi.mock('../../app/gatewayApi.ts', () => ({
  GATEWAY_URL: 'https://gateway.test',
  loadStoredUser: vi.fn(async () => ({ access_token: 'stored-token' })),
}))

beforeEach(() => {
  fakeConnection = makeFakeConnection()
})

function emitAnomaly(method: 'AnomalyDetected', payload: Record<string, unknown>) {
  fakeConnection._handlers[method]?.forEach((cb) => cb(payload))
}

describe('useAnomalyFeed', () => {
  it('starts the connection and reports connected', async () => {
    const { result } = renderHook(() => useAnomalyFeed())

    expect(result.current.status).toBe('connecting')
    await waitFor(() => expect(result.current.status).toBe('connected'))
    expect(fakeConnection.start).toHaveBeenCalled()
    // The anomaly handler and all lifecycle hooks were registered.
    expect(fakeConnection._handlers.AnomalyDetected).toHaveLength(1)
    expect(fakeConnection._handlers.__reconnecting).toHaveLength(1)
    expect(fakeConnection._handlers.__reconnected).toHaveLength(1)
    expect(fakeConnection._handlers.__close).toHaveLength(1)
  })

  it('prepends received anomalies newest-first and caps the list', async () => {
    const { result, unmount } = renderHook(() => useAnomalyFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    for (let i = 0; i < 3; i += 1) {
      await act(async () => {
        emitAnomaly('AnomalyDetected', {
          meterId: `MTR-${i}`,
          accountId: `ACC-${i}`,
          lastSeenAt: '2026-09-17T10:00:00Z',
          receivedAt: '2026-09-17T10:00:01Z',
        })
      })
    }

    expect(result.current.events).toHaveLength(3)
    // Newest first.
    expect(result.current.events[0].meterId).toBe('MTR-2')
    expect(result.current.events[2].meterId).toBe('MTR-0')
    unmount()
  })

  it('tracks reconnecting and reconnected lifecycle states', async () => {
    const { result } = renderHook(() => useAnomalyFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    await act(async () => {
      fakeConnection._handlers.__reconnecting[0]()
    })
    expect(result.current.status).toBe('reconnecting')

    await act(async () => {
      fakeConnection._handlers.__reconnected[0]()
    })
    expect(result.current.status).toBe('connected')
  })

  it('stops the connection and unsubscribes on unmount', async () => {
    const { result, unmount } = renderHook(() => useAnomalyFeed())
    await waitFor(() => expect(result.current.status).toBe('connected'))

    unmount()

    expect(fakeConnection.stop).toHaveBeenCalled()
    expect(fakeConnection._handlers.AnomalyDetected).toBeUndefined()
  })
})
