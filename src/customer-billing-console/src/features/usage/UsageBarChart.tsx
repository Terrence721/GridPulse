import { useState } from 'react'
import type { UsageReading } from '../../app/customerApi.ts'

// Inline SVG bar chart for a single series (kWh per reading).
// One hue, light->dark sequential ramp, categorical slot 1 (blue):
// light #257de0 on a #ffffff surface, dark #338ced on a #191919 surface
// (both validated with the data visualization palette script). Marks: thin bars, 4px
// rounded data-ends anchored to the baseline, >=2px surface gap between
// adjacent bars, recessive grid lines, per-bar hover tooltip, no legend
// (single series), values in text ink with tabular numerals.

const VB_W = 640
const VB_H = 260
const PAD = { top: 28, right: 12, bottom: 34, left: 56 }

// Round a magnitude up to a "nice" ceiling so the top gridline is a clean number.
function niceCeil(v: number): number {
  if (v <= 0) return 1
  const exp = Math.floor(Math.log10(v))
  const base = 10 ** exp
  const frac = v / base
  const nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10
  return nice * base
}

interface Props {
  readings: UsageReading[]
}

export default function UsageBarChart({ readings }: Props) {
  const [hover, setHover] = useState<number | null>(null)

  const plotW = VB_W - PAD.left - PAD.right
  const plotH = VB_H - PAD.top - PAD.bottom
  const n = readings.length
  const maxVal = niceCeil(Math.max(1, ...readings.map((r) => r.totalKwh)))
  // 4 fractional gridlines plus the zero baseline
  const tickFrac = [0, 0.25, 0.5, 0.75, 1]

  const slot = n > 0 ? plotW / n : plotW
  const barW = Math.min(Math.max(slot * 0.6, 2), 48)
  // x labels: selective — only when a slot is wide enough to hold them
  const labelEvery = Math.max(1, Math.ceil(34 / Math.max(slot, 1)))

  const x = (i: number) => PAD.left + i * slot + (slot - barW) / 2
  const yOf = (v: number) => PAD.top + plotH - (v / maxVal) * plotH

  // Rounded data-end (top) with a 4px radius, baseline-anchored.
  const barPath = (bx: number, top: number, bottom: number, w: number) => {
    const r = Math.min(4, w / 2)
    return [
      `M ${bx} ${bottom}`,
      `L ${bx} ${top + r}`,
      `Q ${bx} ${top} ${bx + r} ${top}`,
      `L ${bx + w - r} ${top}`,
      `Q ${bx + w} ${top} ${bx + w} ${top + r}`,
      `L ${bx + w} ${bottom}`,
      'Z',
    ].join(' ')
  }

  const hovered = hover !== null ? readings[hover] : null
  const hoverLeftPct = hover !== null ? ((x(hover) + barW / 2) / VB_W) * 100 : 0
  const hoverKwh = hover !== null ? readings[hover]?.totalKwh : undefined
  const hoverTopPct = hoverKwh ? (yOf(hoverKwh) / VB_H) * 100 : 100

  return (
    <div className="relative">
      {hovered && (
        <div
          className="pointer-events-none absolute z-10 -translate-x-1/2 -translate-y-full rounded-md bg-white/95 dark:bg-[#2a2a2a] border border-slate-200 dark:border-[#303030] px-2.5 py-1.5 text-xs shadow-sm"
          style={{ left: `${hoverLeftPct}%`, top: `${Math.max(hoverTopPct - 4, 0)}%` }}
        >
          <div className="text-slate-500 dark:text-[#9c9c9c] tabular-nums">
            {new Date(hovered.periodStart).toLocaleDateString()}
          </div>
          <div className="font-semibold text-slate-900 dark:text-[#efefef] tabular-nums">
            {hovered.totalKwh.toLocaleString()} kWh
          </div>
        </div>
      )}
      <svg
        viewBox={`0 0 ${VB_W} ${VB_H}`}
        className="w-full h-auto"
        role="img"
        aria-label="kWh usage per reading"
      >
        {/* recessive gridlines */}
        {tickFrac.map((f) => {
          const gy = PAD.top + plotH - f * plotH
          return (
            <g key={f}>
              <line
                x1={PAD.left}
                x2={VB_W - PAD.right}
                y1={gy}
                y2={gy}
                stroke={f === 0 ? 'var(--chart-baseline, #c2c2c2)' : 'var(--chart-grid, #e7e7e7)'}
                strokeWidth={1}
              />
              <text
                x={PAD.left - 8}
                y={gy + 4}
                textAnchor="end"
                fontSize={11}
                fill="var(--chart-ink-2, #666666)"
                style={{ fontVariantNumeric: 'tabular-nums' }}
              >
                {Math.round(maxVal * f)}
              </text>
            </g>
          )
        })}
        {/* unit label */}
        <text
          x={PAD.left - 8}
          y={PAD.top - 12}
          textAnchor="end"
          fontSize={11}
          fill="var(--chart-ink-2, #666666)"
        >
          kWh
        </text>
        {/* bars */}
        {readings.map((r, i) => {
          const v = r.totalKwh
          const top = yOf(v)
          const bottom = PAD.top + plotH
          if (v <= 0) return null
          const h = Math.max(bottom - top, 2)
          return (
            <g key={i}>
              <path
                d={barPath(x(i), bottom - h, bottom, barW)}
                fill="var(--chart-bar, #257de0)"
                opacity={hover === null || hover === i ? 1 : 0.45}
                onMouseEnter={() => setHover(i)}
                onMouseLeave={() => setHover(null)}
                style={{ transition: 'opacity 120ms' }}
              />
              {/* generous hit target */}
              <rect
                x={PAD.left + i * slot}
                y={PAD.top}
                width={slot}
                height={plotH}
                fill="transparent"
                onMouseEnter={() => setHover(i)}
                onMouseLeave={() => setHover(null)}
              />
              {i % labelEvery === 0 && (
                <text
                  x={x(i) + barW / 2}
                  y={bottom + 16}
                  textAnchor="middle"
                  fontSize={10}
                  fill="var(--chart-ink-2, #666666)"
                  style={{ fontVariantNumeric: 'tabular-nums' }}
                >
                  {new Date(r.periodStart).toLocaleDateString(undefined, { month: 'short', day: 'numeric' })}
                </text>
              )}
            </g>
          )
        })}
      </svg>
    </div>
  )
}
