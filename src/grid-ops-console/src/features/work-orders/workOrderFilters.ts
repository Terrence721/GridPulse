import type { WorkOrder } from '../../app/gatewayApi.ts'
// Crew options come from the #45 roster; hazard types from the mirrored backend list; statuses
// from the status-transition module. The filter is a pure, client-side slice of the list the
// page already fetched — no gateway round-trip.
import { WORK_ORDER_CREWS } from './workOrderCrews.ts'
import { WORK_ORDER_HAZARD_TYPES } from './workOrderHazardTypes.ts'
import { WORK_ORDER_STATUSES } from './workOrderStatus.ts'

// An empty string in any dimension means "match everything on that dimension".
export interface WorkOrderFilter {
  status: string
  hazardType: string
  crew: string
}

export const EMPTY_WORK_ORDER_FILTER: WorkOrderFilter = { status: '', hazardType: '', crew: '' }

// The option lists, in the order the control should render them.
export const WORK_ORDER_FILTER_OPTIONS: Record<keyof WorkOrderFilter, readonly string[]> = {
  status: WORK_ORDER_STATUSES,
  hazardType: [...WORK_ORDER_HAZARD_TYPES],
  crew: [...WORK_ORDER_CREWS],
}

export function filterWorkOrders(workOrders: WorkOrder[], filter: WorkOrderFilter): WorkOrder[] {
  return workOrders.filter((wo) => {
    if (filter.status && wo.status !== filter.status) return false
    if (filter.hazardType && wo.hazardType !== filter.hazardType) return false
    if (filter.crew && wo.assignedCrew !== filter.crew) return false
    return true
  })
}
