import { describe, it, expect, vi } from 'vitest'
import { render } from '@testing-library/react'
import { Provider } from 'react-redux'
import { useAppDispatch, useAppSelector } from './hooks'
import { store } from './store'

// Use the real RTKQ slice so the selector runs against the app's actual state shape.
vi.unmock('./customerApi.ts')

describe('typed Redux hooks', () => {
  it('exposes the store dispatch through useAppDispatch', () => {
    let dispatch: unknown
    function Probe() {
      dispatch = useAppDispatch()
      return null
    }

    render(
      <Provider store={store}>
        <Probe />
      </Provider>,
    )

    expect(dispatch).toBe(store.dispatch)
  })

  it('exposes the root state through useAppSelector', () => {
    let root: unknown
    function Probe() {
      root = useAppSelector((s) => s)
      return null
    }

    render(
      <Provider store={store}>
        <Probe />
      </Provider>,
    )

    expect(root).toHaveProperty('customerApi')
  })
})
