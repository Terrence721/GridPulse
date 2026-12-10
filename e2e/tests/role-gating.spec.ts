import { expect, test } from '@playwright/test'
import { login, TEST_USERS } from '../src/login.ts'

// Role gating: the dispatcher role may open /work-orders; the console-admin
// role is denied that route but can still use /outages. Both are the same
// RequireAuth-gated shell; only RequireRole differs.
test.describe('Role gating', () => {
  test('a dispatcher can open the Work Orders view', async ({ page }) => {
    await login(page, TEST_USERS.dispatcher, '/work-orders')

    // The dispatcher-only nav link is present and the table header renders.
    await expect(page.getByRole('link', { name: 'Work Orders' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible()
  })

  test('the console admin is denied the dispatcher-only Work Orders view', async ({ page }) => {
    await login(page, TEST_USERS.consoleAdmin, '/work-orders')

    // Same authenticated shell, but RequireRole blocks the view.
    await expect(page.getByRole('heading', { name: 'Access denied', level: 2 })).toBeVisible()
    await expect(page.getByText('This page is only available to dispatchers.')).toBeVisible()
    // The dispatcher-only nav link is hidden for the admin role.
    await expect(page.getByRole('link', { name: 'Work Orders' })).not.toBeVisible()
  })

  test('the console admin can still use the role-agnostic Outages view', async ({ page }) => {
    await login(page, TEST_USERS.consoleAdmin, '/outages')

    await expect(page.getByRole('columnheader', { name: 'Status' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Detected' })).toBeVisible()
  })
})
