import { describe, it, expect } from 'vitest'
import type { WorkOrder } from '../../app/gatewayApi.ts'
import {
  EMPTY_WORK_ORDER_FILTER,
  WORK_ORDER_FILTER_OPTIONS,
  filterWorkOrders,
} from './workOrderFilters.ts'
import { WORK_ORDER_CREWS } from './workOrderCrews.ts'
import { WORK_ORDER_HAZARD_TYPES } from './workOrderHazardTypes.ts'
import { WORK_ORDER_STATUSES } from './workOrderStatus.ts'

const WORK_ORDERS: WorkOrder[] = [
  {
    id: '1',
    hazardType: 'DownedWire',
    meterId: null,
    accountId: null,
    streetNumber: 123,
    streetName: 'Main St',
    description: 'Line down',
    assignedCrew: 'Crew1',
    status: 'Reported',
    outageId: null,
    crewStartedAt: null,
    crewStoppedAt: null,
    createdAt: '2024-01-01T00:00:00Z',
    updatedAt: '2024-01-01T00:00:00Z',
    crewStartedAt: null,
    crewStoppedAt: null,
  },
  {
    id: '2',
    hazardType: 'BlownTransformer',
    meterId: null,
    accountId: null,
    streetNumber: 456,
    streetName: 'Oak Ave',
    description: 'Transformer fire',
    assignedCrew: 'Crew2',
    status: 'Dispatched',
    outageId: null,
    crewStartedAt: null,
    crewStoppedAt: null,
    createdAt: '2024-01-01T00:00:00Z',
    updatedAt: '2024-01-01T00:00:00Z',
    crewStartedAt: null,
    crewStoppedAt: null,
  },
  {
    id: '3',
    hazardType: 'DownedWire',
    meterId: null,
    accountId: null,
    streetNumber: null,
    streetName: null,
    description: 'Unknown location',
    assignedCrew: 'Crew1',
    status: 'Reported',
    outageId: null,
    crewStartedAt: null,
    crewStoppedAt: null,
    createdAt: '2024-01-01T00:00:00Z',
    updatedAt: '2024-01-01T00:00:00Z',
    crewStartedAt: null,
    crewStoppedAt: null,
  },
]

describe('filterWorkOrders', () => {
  it('returns the full list when the filter is empty', () => {
    expect(filterWorkOrders(WORK_ORDERS, EMPTY_WORK_ORDER_FILTER)).toHaveLength(3)
  })

  it('narrows by status only', () => {
    expect(
      filterWorkOrders(WORK_ORDERS, { ...EMPTY_WORK_ORDER_FILTER, status: 'Dispatched' }).map(
        (wo) => wo.id,
      ),
    ).toEqual(['2'])
  })

  it('narrows by crew only', () => {
    expect(
      filterWorkOrders(WORK_ORDERS, { ...EMPTY_WORK_ORDER_FILTER, crew: 'Crew1' }).map(
        (wo) => wo.id,
      ),
    ).toEqual(['1', '3'])
  })

  it('narrows by hazard type only', () => {
    expect(
      filterWorkOrders(WORK_ORDERS, {
        ...EMPTY_WORK_ORDER_FILTER,
        hazardType: 'DownedWire',
      }).map((wo) => wo.id),
    ).toEqual(['1', '3'])
  })

  it('combines dimensions with AND', () => {
    const result = filterWorkOrders(WORK_ORDERS, {
      ...EMPTY_WORK_ORDER_FILTER,
      status: 'Reported',
      crew: 'Crew1',
      hazardType: 'DownedWire',
    })
    expect(result.map((wo) => wo.id)).toEqual(['1', '3'])
  })

  it('excludes rows whose crew is unset when filtering by a crew', () => {
    const withUnassigned = [
      { ...WORK_ORDERS[0], assignedCrew: null },
      WORK_ORDERS[1],
    ]
    expect(
      filterWorkOrders(withUnassigned, { ...EMPTY_WORK_ORDER_FILTER, crew: 'Crew2' }).map(
        (wo) => wo.id,
      ),
    ).toEqual(['2'])
  })

  it('returns an empty list when nothing matches', () => {
    expect(filterWorkOrders(WORK_ORDERS, { ...EMPTY_WORK_ORDER_FILTER, status: 'Closed' })).toEqual(
      [],
    )
  })
})

describe('WORK_ORDER_FILTER_OPTIONS', () => {
  it('exposes the statuses, hazard types, and crews in a stable order', () => {
    expect(WORK_ORDER_FILTER_OPTIONS.status).toEqual(WORK_ORDER_STATUSES)
    expect(WORK_ORDER_FILTER_OPTIONS.hazardType).toEqual([...WORK_ORDER_HAZARD_TYPES])
    expect(WORK_ORDER_FILTER_OPTIONS.crew).toEqual([...WORK_ORDER_CREWS])
  })
})
