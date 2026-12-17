import { describe, expect, it } from 'vitest'
import { fireEvent, render } from '@testing-library/react'
import UsageBarChart from './UsageBarChart.tsx'

const BAR_SELECTOR = 'path[fill="var(--chart-bar, #257de0)"]'
const TOOLTIP_SELECTOR = 'div.pointer-events-none'

function readings(...totals: number[]) {
  return totals.map((totalKwh, i) => ({
    accountId: 'ACC-1',
    periodStart: new Date(Date.UTC(2026, i, 1)).toISOString().slice(0, 10),
    periodEnd: new Date(Date.UTC(2026, i, 1, 23, 59)).toISOString().slice(0, 10),
    totalKwh,
  }))
}

// The tooltip carries Tailwind classes with slashes (bg-white/95), which are
// not legal in a CSS selector, so find it by its one slash-free class.
function tooltip(container: HTMLElement) {
  return container.querySelector(TOOLTIP_SELECTOR)
}

function texts(container: HTMLElement, selector: string): string[] {
  return Array.from(container.querySelectorAll(selector)).map((el) => el.textContent ?? '')
}

// d = "M bx bottom L bx top+r Q bx top bx+r top ... L bx+w bottom Z"
// num[1] is the baseline y and num[5] the bar top, so their difference is the bar height.
// NOTE: map(Number) turns path-commands (M,L,Q,Z) into NaN, so we filter them out first.
function barHeight(el: Element): number {
  const nums = (el.getAttribute('d') ?? '').split(/\s+/).map(Number).filter((n) => !isNaN(n))
  return nums[1] - nums[5]
}

function barWidth(el: Element): number {
  const nums = (el.getAttribute('d') ?? '').split(/\s+/).map(Number).filter((n) => !isNaN(n))
  return nums[12] - nums[0]
}

function hoverOn(el: Element) {
  fireEvent.mouseEnter(el)
  fireEvent.mouseOver(el, { relatedTarget: null })
}

function hoverOff(el: Element) {
  fireEvent.mouseLeave(el)
  fireEvent.mouseOut(el, { relatedTarget: null })
}

describe('UsageBarChart', () => {
  it('renders the chart shell with gridlines and the kWh unit label when there are no readings', () => {
    const { container } = render(<UsageBarChart readings={[]} />)

    const svg = container.querySelector('svg')
    expect(svg?.getAttribute('viewBox')).toBe('0 0 640 260')
    expect(svg?.getAttribute('role')).toBe('img')
    expect(svg?.getAttribute('aria-label')).toBe('kWh usage per reading')

    // The unit label sits outside the tick groups, right-aligned above the axis.
    expect(texts(container, 'text').filter((t) => t === 'kWh')).toHaveLength(1)

    // tickFrac = [0, .25, .5, .75, 1] -> five gridlines, one baseline stroke.
    const gridlines = container.querySelectorAll('g line')
    expect(gridlines).toHaveLength(5)
    expect(gridlines[0].getAttribute('stroke')).toBe('var(--chart-baseline, #c2c2c2)')
    expect(gridlines[1].getAttribute('stroke')).toBe('var(--chart-grid, #e7e7e7)')

    expect(container.querySelectorAll(BAR_SELECTOR)).toHaveLength(0)
    expect(tooltip(container)).toBeNull()
  })

  it('renders one bar per positive reading and skips zero and negative readings', () => {
    const { container } = render(<UsageBarChart readings={readings(10, 250, 0, -5)} />)

    const bars = container.querySelectorAll(BAR_SELECTOR)
    expect(bars).toHaveLength(2)
    expect(bars[0].getAttribute('d')).toContain('Z')
    expect(bars[1].getAttribute('d')).toContain('Z')
  })

  it('scales bar heights to the nice ceiling of the maximum', () => {
    const { container } = render(<UsageBarChart readings={readings(50, 250)} />)

    const bars = container.querySelectorAll(BAR_SELECTOR)
    expect(barHeight(bars[0])).toBeCloseTo(19.8, 1)
    expect(barHeight(bars[1])).toBeCloseTo(99, 1)
    expect(barHeight(bars[1]) / barHeight(bars[0])).toBeCloseTo(5, 1)
  })

  it('keeps a 2px floor on bar height for tiny values', () => {
    const { container } = render(<UsageBarChart readings={readings(1)} />)

    // maxVal = 1 -> full-height bar, so the floor is not exercised; use a huge
    // ceiling against a small value instead.
    const bars = container.querySelectorAll(BAR_SELECTOR)
    expect(barHeight(bars[0])).toBeCloseTo(198, 1)

    const small = render(<UsageBarChart readings={readings(1, 1000)} />).container
    const smallBars = small.querySelectorAll(BAR_SELECTOR)
    expect(barHeight(smallBars[0])).toBe(2)
  })

  it('clamps bar width to 48px when there is one reading and to 2px when slots are tiny', () => {
    const wide = render(<UsageBarChart readings={readings(100)} />).container
    expect(barWidth(wide.querySelector(BAR_SELECTOR) as Element)).toBeCloseTo(48, 1)

    const many = render(
      <UsageBarChart readings={Array.from({ length: 300 }, () => readings(10)[0])} />,
    ).container
    const bars = many.querySelectorAll(BAR_SELECTOR)
    expect(bars).toHaveLength(300)
    expect(barWidth(bars[0])).toBeCloseTo(2, 1)
  })

  it('labels the y axis with rounded fractions of the ceiling, including kWh', () => {
    const { container } = render(<UsageBarChart readings={readings(150)} />)

    // niceCeil(150) = 200 -> 0, 50, 100, 150, 200, then the unit label.
    expect(texts(container, 'text[text-anchor="end"]')).toEqual([
      '0',
      '50',
      '100',
      '150',
      '200',
      'kWh',
    ])
  })

  it('labels only every nth bar once slots get narrow', () => {
    const one = render(<UsageBarChart readings={readings(10)} />).container
    expect(texts(one, 'text[text-anchor="middle"]')).toHaveLength(1)

    // 40 readings -> slot 14.3 -> labelEvery 3 -> 14 labels for 40 bars.
    const dense = render(
      <UsageBarChart readings={Array.from({ length: 40 }, () => readings(10)[0])} />,
    ).container
    const labels = texts(dense, 'text[text-anchor="middle"]')
    expect(labels).toHaveLength(14)
    expect(labels.length).toBeLessThan(dense.querySelectorAll(BAR_SELECTOR).length)
  })

  it('shows a tooltip with the period start and kWh on hover', () => {
    const { container } = render(
      <UsageBarChart
        readings={[
          {
            accountId: 'ACC-1',
            periodStart: '2026-06-18',
            periodEnd: '2026-06-30',
            totalKwh: 1234,
          },
        ]}
      />,
    )

    const bar = container.querySelector(BAR_SELECTOR) as Element
    hoverOn(bar)

    const tip = tooltip(container)
    expect(tip).toBeTruthy()
    expect(tip?.textContent).toContain('/')
    expect(tip?.textContent).toMatch(/1,234 kWh/)
    expect(tip?.getAttribute('style')).toContain('%')

    hoverOff(bar)
    expect(tooltip(container)).toBeNull()
  })

  it('dims the other bars while one is hovered and restores them afterwards', () => {
    const { container } = render(<UsageBarChart readings={readings(10, 250)} />)

    const bars = container.querySelectorAll(BAR_SELECTOR)
    expect(bars[0].getAttribute('opacity')).toBe('1')
    expect(bars[1].getAttribute('opacity')).toBe('1')

    hoverOn(bars[1])
    expect(bars[1].getAttribute('opacity')).toBe('1')
    expect(bars[0].getAttribute('opacity')).toBe('0.45')
    expect(tooltip(container)?.textContent).toContain('250 kWh')

    hoverOff(bars[1])
    expect(bars[0].getAttribute('opacity')).toBe('1')
    expect(tooltip(container)).toBeNull()
  })

  it('shows the tooltip from the full-slot hit target, not just the bar itself', () => {
    const { container } = render(<UsageBarChart readings={readings(42)} />)

    const hitTarget = container.querySelector('rect[fill="transparent"]') as Element
    hoverOn(hitTarget)
    expect(tooltip(container)?.textContent).toContain('42 kWh')

    hoverOff(hitTarget)
    expect(tooltip(container)).toBeNull()
  })
})
