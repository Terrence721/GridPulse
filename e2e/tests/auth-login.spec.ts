import { expect, test } from '@playwright/test'
import { login, TEST_USERS } from '../src/login.ts'

// Auth / login flow: the public landing is reachable without a session, a
// protected route bounces to the Identity login form, a bad password is
// rejected and re-shows the form, and valid credentials complete the OIDC
// round-trip back onto the protected view.
test.describe('Auth / login', () => {
  test('shows the public landing without a session', async ({ page }) => {
    await page.goto('/')
    await expect(page.getByRole('heading', { name: 'GridPulse', level: 1 })).toBeVisible()
    await expect(page.getByText('Grid Operations Console')).toBeVisible()
    await expect(page.getByRole('link', { name: 'Work Orders' })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Outages' })).toBeVisible()
  })

  test('redirects an unauthenticated visit to a protected route to the login form', async ({ page }) => {
    await page.goto('/outages')
    // RequireAuth bounces to the Identity local-login form.
    await expect(page.locator('#Input_Username')).toBeVisible()
  })

  test('rejects an invalid password and stays on the login form', async ({ page }) => {
    await page.goto('/outages')
    await page.locator('#Input_Username').fill('jordan.alvarez')
    await page.locator('#Input_Password').fill('not-the-right-password')
    await page.locator('button[name="Input.Button"][value="login"]').click()

    // Duende renders the validation summary and re-shows the form.
    await expect(page.locator('.alert.alert-danger')).toBeVisible()
    await expect(page.locator('#Input_Username')).toBeVisible()
  })

  test('completes sign-in with valid credentials and lands on the protected view', async ({ page }) => {
    await login(page, TEST_USERS.dispatcher, '/outages')

    // Back on the console, authenticated: the header's "Log out" is present and
    // we landed on the route we started from.
    await expect(page).toHaveURL(/outages$/)
    await expect(page.getByRole('button', { name: 'Log out' })).toBeVisible()
    // RTK Query /api/outages fetch may trigger a silent token renewal + retry; allow 30s to settle.
    await expect(page.getByRole('columnheader', { name: 'Status' })).toBeVisible({ timeout: 30_000 })
  })
})
