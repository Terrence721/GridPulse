// Mirrors GridPulse.GridOperations.WorkOrderHazardTypes.All on the backend — the closed set a
// work order's hazardType can take. The console treats it as the complete source of truth for
// the hazard-type filter (#44).
export const WORK_ORDER_HAZARD_TYPES = [
  'DownedWire',
  'BlownTransformer',
  'BrokenPole',
  'VegetationContact',
  'EquipmentFailure',
  'VehicleAccident',
  'WeatherDamage',
  'AnimalContact',
  'SuspectedOutage',
] as const

export type WorkOrderHazardType = (typeof WORK_ORDER_HAZARD_TYPES)[number]
