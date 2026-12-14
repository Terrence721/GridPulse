// Mirrors WorkOrderStatusTransitioner in the GridOperations service. The gateway answers 400
// ("Cannot transition from 'X' to 'Y'.") for anything not listed here, so the UI offers only
// the legal next statuses and never relies on the server to police the happy path.
export const WORK_ORDER_STATUS_TRANSITIONS: {
  readonly [status: string]: readonly string[]
} = {
  Reported: ['Dispatched', 'Ignored'],
  Dispatched: ['EnRoute'],
  EnRoute: ['OnSite'],
  OnSite: ['Repaired'],
  Repaired: ['Restored'],
  Restored: ['Closed'],
  Closed: [],
  Ignored: [],
}

// Unknown statuses (a payload the UI has not seen yet) get no actions rather than a guess.
export function nextStatusesFor(status: string): string[] {
  return [...(WORK_ORDER_STATUS_TRANSITIONS[status] ?? [])]
}
