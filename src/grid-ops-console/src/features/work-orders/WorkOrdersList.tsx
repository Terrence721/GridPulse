import { Fragment, useState } from 'react'
import {
  useGetWorkOrdersQuery,
  useLazyGeocodeAddressQuery,
  useSetWorkOrderSessionMutation,
} from '../../app/gatewayApi.ts'
import MapModal from './MapModal.tsx'
import {
  EMPTY_WORK_ORDER_FILTER,
  WORK_ORDER_FILTER_OPTIONS,
  filterWorkOrders,
  type WorkOrderFilter,
} from './workOrderFilters.ts'

// A labeled select for one filter dimension. The empty option (value="") means
// "match everything" for that dimension, so an untouched control shows the whole list.
function FilterSelect({
  id,
  label,
  placeholder,
  value,
  options,
  onChange,
}: {
  id: string
  label: string
  placeholder: string
  value: string
  options: readonly string[]
  onChange: (value: string) => void
}) {
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-xs font-medium uppercase tracking-wide text-slate-500">
        {label}
      </label>
      <select
        id={id}
        value={value}
        onChange={(event) => onChange(event.target.value)}
        className="rounded-md border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-900"
      >
        <option value="">{placeholder}</option>
        {options.map((option) => (
          <option key={option} value={option}>
            {option}
          </option>
        ))}
      </select>
    </div>
  )
}

// Whole minutes elapsed between two instants, for the "working Nm" / "total Nm" readouts.
function minutesBetween(from: string, to: string) {
  return Math.max(0, Math.round((new Date(to).getTime() - new Date(from).getTime()) / 60000))
}

function WorkOrdersList() {
  const { data: workOrders, isLoading, error } = useGetWorkOrdersQuery()
  const [geocodeAddress] = useLazyGeocodeAddressQuery()
  const [setSession, sessionMutation] = useSetWorkOrderSessionMutation()
  const [mapLocation, setMapLocation] = useState<{ latitude: number; longitude: number } | null>(null)
  const [expandedIds, setExpandedIds] = useState<ReadonlySet<string>>(new Set())
  const [filter, setFilter] = useState<WorkOrderFilter>(EMPTY_WORK_ORDER_FILTER)

  function toggleExpanded(id: string) {
    setExpandedIds((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })
  }

  function setFilterField(field: keyof WorkOrderFilter, value: string) {
    setFilter((prev) => ({ ...prev, [field]: value }))
  }

  async function showOnMap(streetNumber: number | null, streetName: string | null) {
    try {
      const result = await geocodeAddress({ streetNumber, streetName }).unwrap()
      setMapLocation(result)
    } catch {
      alert('Could not locate that address on the map.')
    }
  }

  // The mutation invalidates the WorkOrders tag, so the list refetches with the new
  // timestamps; the row itself stays expanded because expandedIds is keyed by work-order id.
  async function changeSession(id: string, action: 'start' | 'stop') {
    try {
      await setSession({ id, action }).unwrap()
    } catch {
      alert(`Could not ${action} the crew session for that work order.`)
    }
  }

  if (isLoading) {
    return <p>Loading work orders...</p>
  }

  if (error) {
    return <p>Failed to load work orders: {JSON.stringify(error)}</p>
  }

  const allWorkOrders = workOrders ?? []
  const visibleWorkOrders = filterWorkOrders(allWorkOrders, filter)
  const hasFilters = filter.status !== '' || filter.hazardType !== '' || filter.crew !== ''

  return (
    <div className="bg-white rounded-lg border border-slate-200 overflow-hidden">
      <div className="flex flex-wrap items-end gap-x-4 gap-y-3 border-b border-slate-200 p-4">
        <h2 className="pb-1.5 text-sm font-semibold text-slate-700">Filter work orders</h2>
        <FilterSelect
          id="filter-status"
          label="Status"
          placeholder="All statuses"
          value={filter.status}
          options={WORK_ORDER_FILTER_OPTIONS.status}
          onChange={(value) => setFilterField('status', value)}
        />
        <FilterSelect
          id="filter-hazard-type"
          label="Hazard type"
          placeholder="All hazard types"
          value={filter.hazardType}
          options={WORK_ORDER_FILTER_OPTIONS.hazardType}
          onChange={(value) => setFilterField('hazardType', value)}
        />
        <FilterSelect
          id="filter-crew"
          label="Crew"
          placeholder="All crews"
          value={filter.crew}
          options={WORK_ORDER_FILTER_OPTIONS.crew}
          onChange={(value) => setFilterField('crew', value)}
        />
        {hasFilters && (
          <button
            type="button"
            onClick={() => setFilter(EMPTY_WORK_ORDER_FILTER)}
            className="rounded-md border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50"
          >
            Clear filters
          </button>
        )}
      </div>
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
          {visibleWorkOrders.map((wo) => {
            // Same rule as the map link above: rows with an unknown location get no
            // expand control, so they stay plain text with no button at all.
            const locationKnown = Boolean(wo.streetNumber && wo.streetName && wo.streetName !== 'Unknown')
            const expanded = expandedIds.has(wo.id)
            const started = wo.crewStartedAt != null
            const stopped = wo.crewStoppedAt != null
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
                {/* The crew/session detail row is what the (+) control reveals, so it is
                    gated on `expanded` - not on the location, which only decides whether the
                    control exists at all. */}
                {expanded && (
                  <tr className="border-b border-slate-200 last:border-0 bg-slate-100">
                    <td colSpan={6} className="px-4 py-3 text-sm text-slate-700">
                      <span className="font-medium text-slate-900">Crew: {wo.assignedCrew ?? 'Unassigned'}</span>
                      <span className="ml-3 text-slate-600">
                        {started ? `started ${new Date(wo.crewStartedAt!).toLocaleTimeString()}` : 'not started'}
                        {stopped ? ` • stopped ${new Date(wo.crewStoppedAt!).toLocaleTimeString()}` : ''}
                        {started && !stopped
                          ? ` • working ${minutesBetween(wo.crewStartedAt!, new Date().toISOString())}m`
                          : ''}
                        {started && stopped
                          ? ` • total ${minutesBetween(wo.crewStartedAt!, wo.crewStoppedAt!)}m`
                          : ''}
                      </span>
                      {wo.assignedCrew && (
                        <span className="ml-3">
                          {!started && (
                            <button
                              type="button"
                              onClick={() => changeSession(wo.id, 'start')}
                              disabled={sessionMutation.isLoading}
                              className="rounded-md border border-slate-300 bg-white px-2 py-1 text-xs font-medium text-slate-700 hover:bg-slate-50"
                            >
                              Start session
                            </button>
                          )}
                          {started && !stopped && (
                            <button
                              type="button"
                              onClick={() => changeSession(wo.id, 'stop')}
                              disabled={sessionMutation.isLoading}
                              className="rounded-md border border-slate-300 bg-white px-2 py-1 text-xs font-medium text-slate-700 hover:bg-slate-50"
                            >
                              Stop session
                            </button>
                          )}
                        </span>
                      )}
                      {sessionMutation.isError && expanded && (
                        <span className="ml-3 text-xs text-red-700">Could not update that session.</span>
                      )}
                    </td>
                  </tr>
                )}
              </Fragment>
            )
          })}
          {hasFilters && visibleWorkOrders.length === 0 && (
            <tr>
              <td colSpan={6} className="px-4 py-6 text-center text-sm text-slate-500">
                No work orders match the current filters.
              </td>
            </tr>
          )}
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