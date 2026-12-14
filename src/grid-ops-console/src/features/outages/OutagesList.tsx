import { useGetOutagesQuery } from '../../app/gatewayApi.ts'
import { useAnomalyFeed } from './useAnomalyFeed.ts'

function feedDotClass(status: string): string {
  if (status === 'connected') return 'bg-green-500'
  if (status === 'reconnecting') return 'bg-amber-500'
  return 'bg-slate-300'
}

function OutagesList() {
  const { data: outages, isLoading, error } = useGetOutagesQuery()
  const { events: anomalies, status: feedStatus } = useAnomalyFeed()

  if (isLoading) {
    return <p>Loading outages...</p>
  }

  if (error) {
    return <p>Failed to load outages: {JSON.stringify(error)}</p>
  }

  return (
    <div className="space-y-6">
      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <div className="flex items-center justify-between">
          <h3 className="text-base font-semibold text-slate-900">Outages</h3>
          <span className="text-xs text-slate-500">{outages?.length ?? 0} reported</span>
        </div>
        <table className="mt-3 w-full text-sm text-left">
          <thead className="bg-slate-50 text-slate-700">
            <tr className="border-b border-slate-200">
              <th className="px-4 py-3 font-semibold">Status</th>
              <th className="px-4 py-3 font-semibold">Location</th>
              <th className="px-4 py-3 font-semibold">Detected</th>
            </tr>
          </thead>
          <tbody>
            {outages?.map((o) => (
              <tr key={o.id} className="border-b border-slate-200 last:border-0 hover:bg-slate-50">
                <td className="px-4 py-3 text-slate-900">{o.status}</td>
                <td className="px-4 py-3 text-slate-700">
                  {o.streetNumberRangeStart}–{o.streetNumberRangeEnd} {o.streetName}
                </td>
                <td className="px-4 py-3 text-slate-700">
                  {new Date(o.detectedAt).toLocaleString()}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>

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
                  account {anomaly.accountId} · last seen {new Date(anomaly.lastSeenAt).toLocaleString()}
                </span>
              </li>
            ))}
          </ul>
        )}
      </section>
    </div>
  )
}

export default OutagesList
