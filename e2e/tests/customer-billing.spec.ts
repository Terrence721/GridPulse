import type { Page } from '@playwright/test'
import { expect, test } from '@playwright/test'

// Customer billing console: the invoices/accounts side at its own origin
// (customer-billing-console dev server, distinct from the grid-ops console).
// global-setup discovers the grid-ops console; the customer console follows the
// same single-parameter sourcing as AppHost.cs and defaults to http://billing.localhost:5109.
const CUSTOMER_URL = (process.env.E2E_CUSTOMER_CONSOLE_URL ?? 'http://billing.localhost:5109').replace(/\/$/, '')

// Dev demo credentials, mirrored from src/Identity/Pages/TestUsers.cs: the
// aisha.morrison account carries the "customer" role the customer console requires.
const CUSTOMER_USER = { username: 'aisha.morrison', password: 'CustomerDemo!1' }

// The customer console lives on a different origin than the grid-ops console the
// suite's baseURL points at, so navigate by absolute URL. The login round-trip is
// the same as the grid-ops helper (src/login.ts): open a protected route, follow
// the redirect to the Identity login form, submit credentials, land back
// authenticated. Resolves once the "Log out" button (RequireAuth's authenticated
// header) is visible.
async function customerLogin(page: Page, startPath = '/invoices') {
  await page.goto(`${CUSTOMER_URL}${startPath}`)

  const username = page.locator('#Input_Username')
  await username.waitFor({ state: 'visible' })
  await username.fill(CUSTOMER_USER.username)
  await page.locator('#Input_Password').fill(CUSTOMER_USER.password)
  await page.locator('button[name="Input.Button"][value="login"]').click()

  await page.getByRole('button', { name: 'Log out' }).waitFor({ state: 'visible' })
}

test.describe('Customer billing console', () => {
  test('shows the public landing without a session', async ({ page }) => {
    await page.goto(CUSTOMER_URL)

    await expect(page.getByRole('heading', { name: 'GridPulse', level: 1 })).toBeVisible()
    await expect(page.getByText('Customer Billing Console')).toBeVisible()
    await expect(page.getByRole('link', { name: 'Invoices' })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Account' })).toBeVisible()
  })

  test('redirects an unauthenticated visit to a protected route to the login form', async ({ page }) => {
    await page.goto(`${CUSTOMER_URL}/invoices`)

    // RequireAuth bounces to the Identity local-login form.
    await expect(page.locator('#Input_Username')).toBeVisible()
  })

  test('loads the accounts view with the seeded accounts', async ({ page }) => {
    await customerLogin(page, '/account')

    // The Profile section proves the view rendered (not the "Failed to load" branch).
    await expect(page.getByRole('heading', { name: 'Profile' })).toBeVisible()
    await expect(page.getByText('Failed to load account:')).not.toBeVisible()
    // A live session did not lose auth mid-load.
    await expect(page.locator('#Input_Username')).not.toBeVisible()

    // The Account section holds the account picker; the AccountSeeder seeds one
    // account per meter of the demo city block (DemoCityBlock: 5 addresses per
    // side x 2 sides = 10 meters), so 10 options is the deterministic count.
    const accountSelect = page.getByRole('combobox').first()
    await expect(accountSelect).toBeVisible()
    expect(await accountSelect.locator('option').count()).toBe(10)

    // The Meters section lists the seeded meters without an error banner.
    await expect(page.getByRole('heading', { name: 'Meters' })).toBeVisible()
    await expect(page.getByText('Failed to load meters:')).not.toBeVisible()
  })

  test('loads the invoices view without erroring', async ({ page }) => {
    await customerLogin(page, '/invoices')

    // The Invoices section renders for the first account. Invoices are produced
    // live by the Billing pipeline (not seeded), so the legitimate outcomes are
    // the invoice table OR the "No invoices yet." empty state - a 401 on the
    // accounts/invoices gateway hops is NOT, and that branch's banner is the
    // thing this test guards.
    await expect(page.getByRole('heading', { name: 'Invoices' })).toBeVisible()
    await expect(page.getByText('Failed to load accounts:')).not.toBeVisible()
    await expect(page.getByText('Failed to load invoices:')).not.toBeVisible()
    const invoiceTable = page.getByRole('columnheader', { name: 'Amount due' })
    const noInvoices = page.getByText('No invoices yet.')
    await expect(
      invoiceTable.or(noInvoices),
      'neither the invoice table nor the empty state rendered',
    ).toBeVisible({ timeout: 30_000 })
    // A live session did not lose auth mid-load.
    await expect(page.locator('#Input_Username')).not.toBeVisible()
  })

  test('switching the account selector re-queries invoices without breaking the view', async ({ page }) => {
    await customerLogin(page, '/invoices')

    await expect(page.getByRole('heading', { name: 'Invoices' })).toBeVisible()
    // Wait for the first account's invoice response (table or empty state) so the
    // switch below is a second query, not a race with the first.
    await expect(
      page.getByRole('columnheader', { name: 'Amount due' }).or(page.getByText('No invoices yet.')),
    ).toBeVisible({ timeout: 30_000 })

    // The picker's accessible name is "Account" (the label text node beside it).
    const accountSelect = page.getByRole('combobox', { name: 'Account' })
    // Two or more options: the AccountSeeder guarantees them, so a pickable
    // second value exists.
    expect(await accountSelect.locator('option').count(), 'the account picker needs a second option to switch to').toBeGreaterThan(1)
    await accountSelect.selectOption({ index: 1 })

    // After the switch the view re-rendered, still without an error banner.
    await expect(page.getByRole('heading', { name: 'Invoices' })).toBeVisible()
    await expect(page.getByText('Failed to load invoices:')).not.toBeVisible()
  })
})

// Failure paths: drive the exact error banners the data-view tests above only
// assert as absent, by forcing the gateway endpoints to 404 with page.route().
// Deterministic - no dependence on the live Billing pipeline.
test.describe('Customer billing failure paths', () => {
  test('accounts 404 shows the "Failed to load accounts" banner', async ({ page }) => {
    // Intercept the accounts list GET so the InvoicesList error branch always
    // renders. The invoices list is skipped while hasAccount is false.
    await page.route(/\/api\/customer\/accounts/, (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )

    await customerLogin(page, '/invoices')
    await expect(page.getByText('Failed to load accounts:')).toBeVisible()
  })

  test('invoices 404 shows the "Failed to load invoices" banner', async ({ page }) => {
    // Accounts load for real; only the per-account invoices GET is forced to
    // 404 so the invoices-error branch renders regardless of live data.
    await page.route(/\/api\/customer\/invoices\//, (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )

    await customerLogin(page, '/invoices')
    await expect(page.getByRole('heading', { name: 'Invoices' })).toBeVisible()
    await expect(page.getByText('Failed to load invoices:')).toBeVisible({ timeout: 30_000 })
  })

  test('invoice detail 404 shows the "Failed to load invoice" banner', async ({ page }) => {
    // The detail route /invoices/:accountId/:id only exists per URL; any account
    // id plus a route-intercepted 404 reaches the banner branch deterministically.
    const firstInvoice = page.waitForResponse(
      (r) => r.url().includes('/api/customer/invoices/') && r.request().resourceType() === 'fetch',
      { timeout: 30_000 },
    )
    await customerLogin(page, '/invoices')
    const invoices: { accountId?: string; id?: string }[] = await (await firstInvoice).json().catch(() => [])
    const first = Array.isArray(invoices) ? invoices : []

    if (first.length === 0) {
      // No live invoices yet: the detail view with a synthetic id still renders
      // its error banner via the intercept, below.
      await page.route(/\/api\/customer\/invoices\//, (route) =>
        route.fulfill({ status: 404, body: 'Not Found' }),
      )
      await page.goto(`${CUSTOMER_URL}/invoices/unknown-account/00000000-0000-0000-0000-000000000000`)
      await expect(page.getByText('Failed to load invoice:')).toBeVisible()
      return
    }

    await page.route(new RegExp(`/api/customer/invoices/${first[0]!.accountId}/${first[0]!.id}($|/)`), (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )
    await page.goto(`${CUSTOMER_URL}/invoices/${first[0]!.accountId}/${first[0]!.id}`)
    await expect(page.getByText('Failed to load invoice:')).toBeVisible()
  })

  test('a live invoice opens its detail view', async ({ page }) => {
    // Grab a real invoice id from the first account's list payload (fired during
    // the login round-trip, so the wait is registered BEFORE the view settles).
    const listResPromise = page.waitForResponse(
      (r) => /\/api\/customer\/invoices\//.test(r.url()) && r.request().resourceType() === 'fetch',
      { timeout: 30_000 },
    )
    await customerLogin(page, '/invoices')
    const invoices: { accountId?: string; id?: string }[] = await (await listResPromise).json().catch(() => [])
    const first = Array.isArray(invoices) ? invoices[0] : undefined
    test.skip(
      !first,
      'no invoices generated in this live session yet; the detail view needs a real invoice',
    )

    await page.goto(`${CUSTOMER_URL}/invoices/${first!.accountId}/${first!.id}`)
    // On success the detail view renders "Invoice {id}" as an <h3> plus its rows.
    await expect(page.getByRole('heading', { level: 3 })).toBeVisible()
    await expect(page.getByText('Failed to load invoice:')).not.toBeVisible()
  })
})
