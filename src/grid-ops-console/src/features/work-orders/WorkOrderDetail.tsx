import type { ReactNode } from 'react'
import { useParams } from 'react-router-dom'
import { useGetWorkOrderQuery, useUpdateWorkOrderStatusMutation } from '../../app/gatewayApi.ts'
import { nextStatusesFor } from './workOrderStatus.ts'

// The gateway returns the rejection reason as a plain-text body (e.g. "Cannot transition
// from 'Reported' to 'Closed'."), which RTK Query surfaces as error.data.
function statusErrorMessage(error: unknown): string {
  if (typeof error === 'object' && error !== null) {
    const data = (error as { data?: unknown }).data
    if (typeof data === 'string' && data.trim()) return data

    const message = (error as { message?: unknown }).message
    if (typeof message === 'string' && message) return message
  }
  return 'Could not update the work order status.'
}

function statusBadgeClass(status: string): string {
  const base = 'inline-flex items-center rounded-full px-2.5 py-0.5 text-xs font-medium'
  if (status === 'Reported') return `${base} bg-accent-bg text-accent-dark`
  if (status === 'Closed' || status === 'Ignored') return `${base} bg-slate-100 text-slate-600`
  return `${base} bg-blue-50 text-primary`
}

function DetailField({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div>
      <dt className="text-xs font-medium uppercase tracking-wide text-slate-500">{label}</dt>
      <dd className="mt-1 text-sm text-slate-900">{children}</dd>
    </div>
  )
}

function WorkOrderDetail() {
  const { id } = useParams<{ id: string }>()
  const { data, isLoading, error } = useGetWorkOrderQuery(id!, { skip: !id })
  const [updateStatus, { isLoading: isUpdating, error: updateError }] = useUpdateWorkOrderStatusMutation()

  if (isLoading) {
    return <p className="text-sm text-slate-500">Loading work order...</p>
  }

  if (error) {
    return <p className="text-sm text-red-700">Failed to load work order: {JSON.stringify(error)}</p>
  }

  if (!data) {
    return <p className="text-sm text-slate-500">Work order not found.</p>
  }

  const { workOrder, outage } = data
  const nextStatuses = nextStatusesFor(workOrder.status)

  async function changeStatus(nextStatus: string) {
    try {
      await updateStatus({ id: workOrder.id, status: nextStatus }).unwrap()
    } catch {
      // The rejection is rendered from updateError below.
    }
  }

  return (
    <div className="space-y-6">
      <section className="rounded-lg border border-slate-200 bg-white p-6">
        <div className="flex items-start justify-between gap-4">
          <h3 className="text-lg font-semibold text-slate-900">{workOrder.hazardType}</h3>
          <span className={statusBadgeClass(workOrder.status)}>{workOrder.status}</span>
        </div>
        <dl className="mt-5 grid grid-cols-1 gap-x-8 gap-y-4 sm:grid-cols-2">
          <DetailField label="Location">
            {workOrder.streetNumber} {workOrder.streetName}
          </DetailField>
          <DetailField label="Assigned crew">{workOrder.assignedCrew ?? '—'}</DetailField>
          <DetailField label="Description">{workOrder.description}</DetailField>
          <DetailField label="Created">{new Date(workOrder.createdAt).toLocaleString()}</DetailField>
          <DetailField label="Last updated">{new Date(workOrder.updatedAt).toLocaleString()}</DetailField>
        </dl>
      </section>

      <section className="rounded-lg border border-slate-200 bg-white p-6">
        <h4 className="text-base font-semibold text-slate-900">Change status</h4>
        {updateError && (
          <p role="alert" className="mt-3 rounded-md border border-red-200 bg-red-50 px-3 py-2 text-sm text-red-700">
            {statusErrorMessage(updateError)}
          </p>
        )}
        {nextStatuses.length > 0 ? (
          <div className="mt-4 flex flex-wrap gap-3">
            {nextStatuses.map((nextStatus) => (
              <button
                key={nextStatus}
                type="button"
                onClick={() => changeStatus(nextStatus)}
                disabled={isUpdating}
                className={
                  nextStatus === 'Ignored'
                    ? 'rounded-md border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:cursor-not-allowed disabled:opacity-50'
                    : 'rounded-md bg-primary px-4 py-2 text-sm font-medium text-white hover:bg-primary-hover disabled:cursor-not-allowed disabled:opacity-50'
                }
              >
                {nextStatus}
              </button>
            ))}
          </div>
        ) : (
          <p className="mt-3 text-sm text-slate-500">
            No further status changes are available for a {workOrder.status.toLowerCase()} work order.
          </p>
        )}
      </section>

      {outage && (
        <section className="rounded-lg border border-slate-200 bg-white p-6">
          <h4 className="text-base font-semibold text-slate-900">Linked outage</h4>
          <dl className="mt-4 grid grid-cols-1 gap-x-8 gap-y-4 sm:grid-cols-2">
            <DetailField label="Status">{outage.status}</DetailField>
            <DetailField label="Location">
              {outage.streetNumberRangeStart}–{outage.streetNumberRangeEnd} {outage.streetName}
            </DetailField>
            <DetailField label="Detected">{new Date(outage.detectedAt).toLocaleString()}</DetailField>
          </dl>
        </section>
      )}
    </div>
  )
}

export default WorkOrderDetail
