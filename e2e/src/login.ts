import type { Page } from '@playwright/test'

// Dev demo credentials, mirrored from src/Identity/Pages/TestUsers.cs.
export const TEST_USERS = {
  dispatcher: { username: 'jordan.alvarez', password: 'DispatcherDemo!1' },
  consoleAdmin: { username: 'casey.brennan', password: 'ConsoleAdminDemo!1' },
} as const

// Perform the full OIDC round-trip: open a protected console route, follow the
// redirect to the Identity login form, submit credentials, and land back on the
// console authenticated. `startPath` is the protected route we open; after the
// sign-in callback the app navigates back to it. Resolves once the authenticated
// header ("Log out" button) is visible.
export async function login(page: Page, user: { username: string; password: string }, startPath = '/outages') {
  await page.goto(startPath)

  // RequireAuth redirects unauthenticated visitors to Identity. Wait for the
  // local-login form (Identity origin, different page than the console).
  const username = page.locator('#Input_Username')
  await username.waitFor({ state: 'visible' })
  await username.fill(user.username)
  await page.locator('#Input_Password').fill(user.password)
  await page.locator('button[name="Input.Button"][value="login"]').click()

  // The app bounces through /callback and back to `startPath`; the "Log out"
  // button only renders in the authenticated header.
  await page.getByRole('button', { name: 'Log out' }).waitFor({ state: 'visible' })
}
