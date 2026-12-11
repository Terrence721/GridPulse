import { expect, test } from '@playwright/test'
import { login, TEST_USERS } from '../src/login.ts'

// Logout flow: sign-out redirects through Identity's end-session and back to
// the public console landing; a previously-protected route now bounces to the
// login form again.
test.describe('Logout', () => {
  test('signing out returns to the public landing and un-authenticates', async ({ page }) => {
    await login(page, TEST_USERS.dispatcher, '/outages')
    await expect(page.getByRole('button', { name: 'Log out' })).toBeVisible()

    // signoutRedirect() -> Identity end-session. AutomaticRedirectAfterSignOut
    // is disabled, so Duende shows its own logout-complete page with a manual
    // "here" link back to the console rather than redirecting on arrival.
    await page.getByRole('button', { name: 'Log out' }).click()
    await expect(page.getByText('You are now logged out')).toBeVisible()

    // Follow the return link to the console's public landing.
    await page.getByRole('link', { name: 'here' }).click()
    await expect(page.getByRole('heading', { name: 'GridPulse', level: 1 })).toBeVisible()

    // A protected route now bounces to the login form again.
    await page.goto('/outages')
    await expect(page.locator('#Input_Username')).toBeVisible()
  })
})
