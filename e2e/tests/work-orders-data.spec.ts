import { expect, test } from '@playwright/test'
import { login, TEST_USERS } from '../src/login.ts'

// Data views: Work Orders and Outages are produced live by the OutageCorrelator
// pipeline, so a fresh session may legitimately show an empty table. These tests
// therefore assert the view *loads* - the table header renders, there is no
// "Failed to load" error banner, and the session did not bounce to the login
// form - rather than counting rows. The two row-driven tests (detail, map) use
// real data when present and skip honestly when the live table is empty.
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
    // The list view does not link rows to the detail route, so grab a real id
    // from the /api/work-orders payload that renders the table, then navigate by
    // URL. Capture the list response as it fires during the login round-trip.
    const listResPromise = page.waitForResponse(
      (r) => r.url().endsWith('/api/work-orders') && r.request().resourceType() === 'fetch',
      { timeout: 30_000 },
    )
    await login(page, TEST_USERS.dispatcher, '/work-orders')
    const body = await (await listResPromise).json().catch(() => [])
    const first = Array.isArray(body) ? (body as { id?: string }[]) : []
    const id = first[0]?.id
    test.skip(!id, 'no work orders in this live session; the detail view needs a row')

    await page.goto(`/work-orders/${id}`)
    // On success the detail view renders the hazard as an <h3> plus its status.
    await expect(page.getByRole('heading', { level: 3 })).toBeVisible()
    await expect(page.getByText('Failed to load work order:')).not.toBeVisible()
  })

  test('the location button drives the geocode interaction without breaking the view', async ({ page }) => {
    // login() resolves at the "Log out" header, before the work-orders list fetch has
    // finished - counting rows then would race the "Loading work orders..." state, where
    // no <tbody> exists. The table header only renders once isLoading is false and the
    // <tbody> has committed (React paints the thead and rows together), so waiting on
    // the "Hazard" header is the deterministic signal that the real rows are in the DOM.
    await login(page, TEST_USERS.dispatcher, '/work-orders')
    await expect(page.getByRole('columnheader', { name: 'Hazard' })).toBeVisible({ timeout: 30_000 })

    // A geocodable row renders its location as a <button>; "Location unknown"
    // rows render a plain <span>. Drive the map only when a button exists.
    const mapButtons = page.locator('tbody button')
    const count = await mapButtons.count()
    test.skip(count === 0, 'no geocodable work-order row in this live session')

    // Census may resolve the address (map modal) or return 404 (the page then
    // shows an "Could not locate that address" alert). Both are legitimate live
    // outcomes, so dismiss any dialog instead of letting it block the test.
    page.on('dialog', (d) => d.dismiss())
    await mapButtons.first().click()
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
