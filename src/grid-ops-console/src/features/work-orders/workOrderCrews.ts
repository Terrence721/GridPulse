// The fixed roster of field crews a dispatcher can assign to a work order, mirroring
// GridPulse.GridOperations.WorkOrderCrews on the backend. The API validates AssignedCrew
// against this closed set, so the console treats it as the complete source of truth and
// offers it to the crew filter (#44) and the expanded-row crew display (#46).
export const WORK_ORDER_CREWS = [
  'Crew1',
  'Crew2',
  'Crew3',
  'Crew4',
  'Crew5',
  'Crew6',
  'Crew7',
  'Crew8',
  'Crew9',
  'Crew10',
] as const

export type WorkOrderCrew = (typeof WORK_ORDER_CREWS)[number]
