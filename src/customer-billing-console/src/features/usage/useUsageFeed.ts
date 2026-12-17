import { useEffect, useState } from 'react'
import { HubConnectionBuilder, type HubConnection, LogLevel } from '@microsoft/signalr'
import { GATEWAY_URL, loadStoredUser } from '../../app/customerApi.ts'
import { userManager } from '../../auth/userManager.ts'

export interface LiveAnomaly {
  meterId: string
  accountId: string
  lastSeenAt: string
  receivedAt: string
}

export type AnomalyFeedStatus = 'connecting' | 'connected' | 'reconnecting' | 'closed'

const ANOMALY_METHOD = 'AnomalyDetected'
const MAX_EVENTS = 50

function createConnection(): HubConnection {
  return new HubConnectionBuilder()
    .withUrl(
      `${GATEWAY_URL}/hubs/usage-feed`,
      {
        accessTokenFactory: async () => (await loadStoredUser(userManager))?.access_token ?? '',
        withCredentials: false,
      },
    )
    .withAutomaticReconnect()
    .configureLogging(LogLevel.None)
    .build()
}

export function useUsageFeed() {
  const [events, setEvents] = useState<LiveAnomaly[]>([])
  const [status, setStatus] = useState<AnomalyFeedStatus>('connecting')

  useEffect(() => {
    const connection = createConnection()
    let disposed = false

    connection.on(ANOMALY_METHOD, (payload: { meterId?: string; accountId?: string; lastSeenAt?: string; receivedAt?: string }) => {
      const event: LiveAnomaly = {
        meterId: payload.meterId ?? '',
        accountId: payload.accountId ?? '',
        lastSeenAt: payload.lastSeenAt ?? '',
        receivedAt: payload.receivedAt ?? '',
      }
      setEvents((current) => [event, ...current].slice(0, MAX_EVENTS))
    })

    connection.onreconnecting(() => setStatus('reconnecting'))
    connection.onreconnected(() => setStatus('connected'))
    connection.onclose(() => setStatus('closed'))

    connection
      .start()
      .then(() => {
        if (!disposed) setStatus('connected')
      })
      .catch(() => {
        if (!disposed) setStatus('closed')
      })

    return () => {
      disposed = true
      connection.off(ANOMALY_METHOD)
      void connection.stop()
    }
  }, [])

  return { events, status }
}
