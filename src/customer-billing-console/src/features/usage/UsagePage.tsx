import { useState } from 'react'
import {
  useGetAccountsQuery,
  useGetUsageQuery,
  useGetUsageSummaryQuery,
} from '../../app/customerApi.ts'
import { useUsageFeed } from './useUsageFeed.ts'
import UsageBarChart from './UsageBarChart.tsx'

function feedDotClass(status: string): string {
  if (status === 'connected') return 'bg-green-500'
  if (status === 'reconnecting') return 'bg-amber-500'
  return 'bg-slate-300'
}

function UsagePage() {
  const { data: accounts, isLoading: accountsLoading, error: accountsError } =
    useGetAccountsQuery()
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const accountId = selectedId ?? accounts?.[0]?.id ?? ''
  const hasAccount = accountId !== ''

  const {
    data: readings,
    isLoading: usageLoading,
    error: usageError,
  } = useGetUsageQuery({ accountId }, { skip: !hasAccount })
  const {
    data: summary,
    isLoading: summaryLoading,
  } = useGetUsageSummaryQuery(accountId, { skip: !hasAccount })
  const { events: anomalies, status: feedStatus } = useUsageFeed()

  if (accountsLoading) {
    return <p>Loading usage...</p>
  }

  if (accountsError) {
    return <p>Failed to load accounts: {JSON.stringify(accountsError)}</p>
  }

  return (
    <div className="space-y-6">
      {hasAccount && (
        <section className="rounded-lg border border-slate-200 bg-white p-4">
          <div className="flex flex-wrap items-center justify-between gap-3">
            <h3 className="text-base font-semibold text-slate-900">Usage</h3>
            <label className="flex items-center gap-2 text-sm text-slate-500">
              Account
              <select
                className="rounded-md border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-900"
                value={accountId}
                onChange={(e) => setSelectedId(e.target.value)}
              >
                {(accounts ?? []).map((a) => (
                  <option key={a.id} value={a.id}>
                    {a.id}
                  </option>
                ))}
              </select>
            </label>
          </div>
          <div className="mt-3 flex flex-wrap gap-6 text-sm">
            <div>
              <div className="text-xs uppercase tracking-wide text-slate-500">Readings</div>
              <div className="font-semibold text-slate-900 tabular-nums">
                {summary?.readingCount ?? (readings?.length ?? 0)}
              </div>
            </div>
            <div>
              <div className="text-xs uppercase tracking-wide text-slate-500">Total kWh</div>
              <div className="font-semibold text-slate-900 tabular-nums">
                {(summary?.totalKwh ?? 0).toLocaleString()}
              </div>
            </div>
          </div>
          {usageError ? (
            <p className="mt-3 text-sm text-slate-500">
              Failed to load usage: {JSON.stringify(usageError)}
            </p>
          ) : usageLoading || summaryLoading ? (
            <p className="mt-3 text-sm text-slate-500">Loading usage...</p>
          ) : (readings?.length ?? 0) === 0 ? (
            <p className="mt-3 text-sm text-slate-500">No usage readings yet.</p>
          ) : (
            <div className="mt-4">
              <UsageBarChart readings={readings ?? []} />
              <table className="mt-4 w-full text-sm text-left">
                <thead className="bg-slate-50 text-slate-700">
                  <tr className="border-b border-slate-200">
                    <th className="px-4 py-3 font-semibold">Period start</th>
                    <th className="px-4 py-3 font-semibold">Period end</th>
                    <th className="px-4 py-3 text-right font-semibold">kWh</th>
                  </tr>
                </thead>
                <tbody>
                  {(readings ?? []).map((r, i) => (
                    <tr
                      key={`${r.periodStart}-${i}`}
                      className="border-b border-slate-200 last:border-0 hover:bg-slate-50"
                    >
                      <td className="px-4 py-3 text-slate-900 tabular-nums">
                        {new Date(r.periodStart).toLocaleString()}
                      </td>
                      <td className="px-4 py-3 text-slate-700 tabular-nums">
                        {new Date(r.periodEnd).toLocaleString()}
                      </td>
                      <td className="px-4 py-3 text-right text-slate-900 tabular-nums">
                        {r.totalKwh.toLocaleString()}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      )}

      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <div className="flex items-center justify-between">
          <h3 className="text-base font-semibold text-slate-900">Live usage anomalies</h3>
          <span className="flex items-center gap-2 text-xs text-slate-500">
            <span className={`h-2 w-2 rounded-full ${feedDotClass(feedStatus)}`} aria-hidden />
            {feedStatus}
          </span>
        </div>
        {anomalies.length === 0 ? (
          <p className="mt-3 text-sm text-slate-500">No anomalies received yet.</p>
        ) : (
          <ul className="mt-3 divide-y divide-slate-100 text-sm">
            {anomalies.map((anomaly, index) => (
              <li key={`${anomaly.meterId}-${index}`} className="flex items-center justify-between py-2">
                <span className="font-mono text-slate-900">{anomaly.meterId}</span>
                <span className="text-slate-500">
                  account {anomaly.accountId} · last seen{' '}
                  {new Date(anomaly.lastSeenAt).toLocaleString()}
                </span>
              </li>
            ))}
          </ul>
        )}
      </section>
    </div>
  )
}

export default UsagePage
