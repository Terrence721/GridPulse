import { describe, it, expect, vi } from 'vitest'
import { render } from '@testing-library/react'
import AuthRoot from './AuthRoot'

vi.mock('./oidcConfig.ts', () => ({
  oidcConfig: { authority: 'https://localhost:7105', client_id: 'grid-ops-console' },
}))

const navigate = vi.fn()
vi.mock('react-router-dom', async (importOriginal) => {
  const actual = await importOriginal<typeof import('react-router-dom')>()
  return { ...actual, useNavigate: () => navigate }
})
vi.mock('react-oidc-context', () => ({
  AuthProvider: ({ children, onSigninCallback }: any) => {
    // Expose onSigninCallback so tests can trigger it directly.
    ;(globalThis as any).__onSigninCallback = onSigninCallback
    return <>{children}</>
  },
}))

describe('AuthRoot', () => {
  it('navigates to the user state on sign-in callback, replacing the current entry', async () => {
    render(<AuthRoot><div>app</div></AuthRoot>)

    const onSigninCallback = (globalThis as any).__onSigninCallback as ((user: any) => void) | undefined
    expect(onSigninCallback).toBeDefined()

    await onSigninCallback!({ state: '/work-orders' })

    expect(navigate).toHaveBeenCalledWith('/work-orders', { replace: true })
  })

  it('falls back to "/" when the user has no state', async () => {
    render(<AuthRoot><div>app</div></AuthRoot>)

    const onSigninCallback = (globalThis as any).__onSigninCallback as ((user: any) => void) | undefined

    await onSigninCallback!({ state: null })

    expect(navigate).toHaveBeenCalledWith('/', { replace: true })
  })

  it('falls back to "/" when signin callback receives undefined', async () => {
    render(<AuthRoot><div>app</div></AuthRoot>)

    const onSigninCallback = (globalThis as any).__onSigninCallback as ((user: any) => void) | undefined

    await onSigninCallback!(undefined)

    expect(navigate).toHaveBeenCalledWith('/', { replace: true })
  })
})
