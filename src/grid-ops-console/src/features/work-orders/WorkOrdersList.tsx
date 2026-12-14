import { Fragment, useState } from 'react'
import { useGetWorkOrdersQuery, useLazyGeocodeAddressQuery } from '../../app/gatewayApi.ts'
import MapModal from './MapModal.tsx'

function WorkOrdersList() {
  const { data: workOrders, isLoading, error } = useGetWorkOrdersQuery()
  const [geocodeAddress] = useLazyGeocodeAddressQuery()
  const [mapLocation, setMapLocation] = useState<{ latitude: number; longitude: number } | null>(null)
  const [expandedIds, setExpandedIds] = useState<ReadonlySet<string>>(new Set())

  function toggleExpanded(id: string) {
    setExpandedIds((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })
  }

  async function showOnMap(streetNumber: number | null, streetName: string | null) {
    try {
      const result = await geocodeAddress({ streetNumber, streetName }).unwrap()
      setMapLocation(result)
    } catch {
      alert('Could not locate that address on the map.')
    }
  }

  if (isLoading) {
    return <p>Loading work orders...</p>
  }

  if (error) {
    return <p>Failed to load work orders: {JSON.stringify(error)}</p>
  }

  return (
    <div className="bg-white rounded-lg border border-slate-200 overflow-hidden">
      <table className="w-full text-sm text-left">
        <thead className="bg-slate-50 text-slate-700 border-b border-slate-200">
          <tr>
            <th className="px-4 py-3 font-semibold">Hazard</th>
            <th className="px-4 py-3 font-semibold">Status</th>
            <th className="px-4 py-3 font-semibold">Location</th>
            <th className="px-4 py-3 font-semibold">Assigned crew</th>
            <th className="px-4 py-3 font-semibold">Created</th>
            <th className="px-4 py-3 font-semibold" aria-label="Actions"></th>
          </tr>
        </thead>
        <tbody>
          {workOrders?.map((wo) => {
            // Same rule as the map link above: rows with an unknown location get no
            // expand control, so they stay plain text with no button at all.
            const locationKnown = Boolean(wo.streetNumber && wo.streetName && wo.streetName !== 'Unknown')
            const expanded = expandedIds.has(wo.id)
            return (
              <Fragment key={wo.id}>
                <tr className="border-b border-slate-200 last:border-0 hover:bg-slate-50">
                  <td className="px-4 py-3 text-slate-900">{wo.hazardType}</td>
                  <td className="px-4 py-3 text-slate-700">{wo.status}</td>
                  <td className="px-4 py-3 text-slate-700">
                    {locationKnown ? (
                      <button
                        onClick={() => showOnMap(wo.streetNumber, wo.streetName)}
                        className="text-primary hover:underline"
                      >
                        {wo.streetNumber} {wo.streetName}
                      </button>
                    ) : (
                      <span className="text-slate-400">Location unknown</span>
                    )}
                  </td>
                  <td className="px-4 py-3 text-slate-700">{wo.assignedCrew ?? '—'}</td>
                  <td className="px-4 py-3 text-slate-500">{new Date(wo.createdAt).toLocaleString()}</td>
                  <td className="px-4 py-3 text-slate-500">
                    {locationKnown && (
                      <button
                        onClick={() => toggleExpanded(wo.id)}
                        aria-expanded={expanded}
                        aria-label="Expand row details"
                        className="text-primary hover:underline"
                      >
                        {expanded ? '−' : '+'}
                      </button>
                    )}
                  </td>
                </tr>
                {expanded && (
                  <tr className="border-b border-slate-200 last:border-0 bg-slate-50/40">
                    <td colSpan={6} className="px-4 py-3 text-sm text-slate-700">
                      {wo.description || 'No description.'}
                    </td>
                  </tr>
                )}
              </Fragment>
            )
          })}
        </tbody>
      </table>
      {mapLocation && (
        <MapModal
          latitude={mapLocation.latitude}
          longitude={mapLocation.longitude}
          onClose={() => setMapLocation(null)}
        />
      )}
    </div>
  )
}

export default WorkOrdersList
