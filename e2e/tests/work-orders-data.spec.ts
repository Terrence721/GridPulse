import { expect, test } from '@playwright/test'
import { login, TEST_USERS } from '../src/login.ts'

// Data views: Work Orders and Outages are produced live by the OutageCorrelator
// pipeline. The view-*loads* tests assert the table renders without an error
// banner and that the session did not bounce to the login form. The row-driven
// tests (detail, geocode) anchor on the "100 Michigan Ave" row that
// GridOperations startup seeds (MeterId MTR-100-michigan-ave), so a missing row
// is a hard failure - not a silent skip.
const SEEDED_ROW = '100 Michigan Ave'

// The list payload fires during the login round-trip to /work-orders, so the
// wait must be registered BEFORE login is invoked.
async function firstWorkOrderId(page: import('@playwright/test').Page): Promise<string | undefined> {
  const listResPromise = page.waitForResponse(
    (r) => r.url().endsWith('/api/work-orders') && r.request().resourceType() === 'fetch',
    { timeout: 30_000 },
  )
  await login(page, TEST_USERS.dispatcher, '/work-orders')
  const body = await (await listResPromise).json().catch(() => [])
  const first = Array.isArray(body) ? (body as { id?: string }[]) : []
  return first[0]?.id
}

test.describe('Work Orders data view', () => {
  test('loads the list view without erroring', async ({ page }) => {
    await login(page, TEST_USERS.dispatcher, '/work-orders')

    // The header row proves the table rendered (not the "Failed to load" branch).
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Status' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Location' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Assigned crew' })).toBeVisible()
    await expect(page.getByText('Failed to load work orders:')).not.toBeVisible()
    // A live session did not lose auth mid-load.
    await expect(page.locator('#Input_Username')).not.toBeVisible()
  })

  test('opens a work-order detail for a present row', async ({ page }) => {
    // The list view does not link rows to the detail route, so grab a real id from
    // the /api/work-orders payload, then navigate by URL.
    const id = await firstWorkOrderId(page)
    // GridOperations startup seeds at least one row; a missing one is a real defect.
    expect(id, 'no work orders in this live session; the detail view needs a row').toBeTruthy()

    await page.goto(`/work-orders/${id}`)
    // On success the detail view renders the hazard as an <h3> plus its status.
    await expect(page.getByRole('heading', { level: 3 })).toBeVisible()
    await expect(page.getByText('Failed to load work order:')).not.toBeVisible()
  })

  test('the location button drives the geocode interaction without breaking the view', async ({ page }) => {
    // login() resolves at the "Log out" header, before the work-orders list fetch
    // has finished - waiting on the "Hazard" header is the deterministic signal the
    // table has committed its rows to the DOM.
    await login(page, TEST_USERS.dispatcher, '/work-orders')
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible({ timeout: 30_000 })

    // GridOperations startup seeds the geocodable "100 Michigan Ave" row; its
    // location cell renders as a <button>. A missing button means the seeded row
    // is gone - a hard failure. The live pipeline may also open a *second* work
    // order at the same address, so anchor on the first such button rather than
    // an exact-match locator (which would trip Playwright's strict mode).
    const seededButton = page.getByRole('button', { name: SEEDED_ROW }).first()
    await expect(seededButton, `seeded "${SEEDED_ROW}" row missing`).toBeVisible({ timeout: 10_000 })

    // Census may resolve the address (map modal) or fail (the page then raises an
    // "Could not locate that address" alert). Both are legitimate live outcomes,
    // so capture the dialog instead of letting it block the test.
    page.on('dialog', (d) => d.dismiss())
    await seededButton.click()
    await page.waitForTimeout(1_500)

    // Deterministic outcome: the view survived the interaction. The modal is a
    // conditional bonus, asserted only when it actually opened.
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible()
    const modalShown = await page.getByRole('button', { name: 'Close' }).isVisible().catch(() => false)
    if (modalShown) {
      await expect(page.locator('iframe[title="Location map"]')).toBeVisible()
    }
  })
})

// Failure paths: drive the exact error banners and the geocode alert that the
// data-view tests above only assert as absent, by forcing the gateway and
// geocode endpoints to 404 with page.route(). Cheap and deterministic - no
// dependence on live census availability or the outage pipeline producing data.
test.describe('Work Order failure paths', () => {
  test('list 404 shows the "Failed to load work orders" banner', async ({ page }) => {
    // Intercept the list GET (matches "/api/work-orders" with no trailing detail id)
    // so the component's error branch always renders.
    await page.route(new RegExp('/api/work-orders($|\\?)'), (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )

    await login(page, TEST_USERS.dispatcher, '/work-orders')
    await expect(page.getByText('Failed to load work orders:')).toBeVisible()
  })

  test('geocode failure shows the "Could not locate that address" alert', async ({ page }) => {
    // Force /api/geocode to 404 so the catch branch (the native alert) fires
    // deterministically, regardless of whether census actually resolves the
    // address in this live session.
    await page.route(/\/api\/geocode/, (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )

    await login(page, TEST_USERS.dispatcher, '/work-orders')
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible({ timeout: 30_000 })

    // Same anchor as the data-view test above: the live pipeline may open a second
    // "100 Michigan Ave" work order, so .first() keeps this off strict mode.
    const seededButton = page.getByRole('button', { name: SEEDED_ROW }).first()
    await expect(seededButton, `seeded "${SEEDED_ROW}" row missing`).toBeVisible({ timeout: 10_000 })

    // Capture the native alert the catch branch raises, then dismiss it.
    const dialogPromise = page
      .waitForEvent('dialog', { timeout: 15_000 })
      .then((dialog) => {
        expect(dialog.message()).toContain('Could not locate that address')
        return dialog.dismiss()
      })
    await seededButton.click()
    await dialogPromise

    // The list view itself must have survived the geocode failure.
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible()
  })

  test('work-order detail 404 shows the "Failed to load work order" banner', async ({ page }) => {
    // Need any row id to reach the detail route by URL (list must succeed here).
    const id = await firstWorkOrderId(page)
    expect(id, 'no work orders in this live session; the detail route needs an id').toBeTruthy()

    // Force the detail GET for this id to 404 so the error-banner branch always
    // renders. Matches "/api/work-orders/{id}" but not the bare list URL.
    await page.route(new RegExp(`/api/work-orders/${id}(/|$)`), (route) =>
      route.fulfill({ status: 404, body: 'Not Found' }),
    )

    await page.goto(`/work-orders/${id}`)
    await expect(page.getByText('Failed to load work order:')).toBeVisible()
  })
})

test.describe('Outages data view', () => {
  test('loads the list view without erroring', async ({ page }) => {
    await login(page, TEST_USERS.dispatcher, '/outages')

    await expect(page.getByRole('columnheader', { name: 'Status' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Location' })).toBeVisible()
    await expect(page.getByRole('columnheader', { name: 'Detected' })).toBeVisible()
    await expect(page.getByText('Failed to load outages:')).not.toBeVisible()
    await expect(page.locator('#Input_Username')).not.toBeVisible()
  })
})
