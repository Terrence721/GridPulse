import { describe, it, expect, vi } from 'vitest'
import { render, screen, fireEvent } from '@testing-library/react'
import MapModal from './MapModal'

describe('MapModal', () => {
  it('renders the embedded map iframe with the given coordinates', () => {
    render(<MapModal latitude={42.3314} longitude={-83.0458} onClose={vi.fn()} />)

    expect(screen.getByText('Location')).toBeInTheDocument()
    const iframe = screen.getByTitle('Location map')
    expect(iframe).toHaveAttribute(
      'src',
      'https://www.google.com/maps?q=42.3314,-83.0458&output=embed',
    )
    expect(iframe).toHaveAttribute('sandbox', 'allow-scripts allow-same-origin allow-forms')
    expect(iframe).toHaveAttribute('referrerpolicy', 'no-referrer')
  })

  it('calls onClose when clicking the Close button', () => {
    const onClose = vi.fn()
    render(<MapModal latitude={42.3314} longitude={-83.0458} onClose={onClose} />)

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))

    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('calls onClose when clicking the backdrop, but not when clicking inside the modal', () => {
    const onClose = vi.fn()
    render(<MapModal latitude={42.3314} longitude={-83.0458} onClose={onClose} />)

    fireEvent.click(screen.getByText('Location'))
    expect(onClose).not.toHaveBeenCalled()

    const backdrop = screen.getByTitle('Location map').parentElement!.parentElement!
    fireEvent.click(backdrop)
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('guards against invalid lat/long and renders without crashing', () => {
    const onClose = vi.fn()
    render(<MapModal latitude={NaN} longitude={Infinity} onClose={onClose} />)

    // Should not throw; iframe gets safe defaults
    expect(screen.getByText('Location')).toBeInTheDocument()
    const iframe = screen.getByTitle('Location map')
    expect(iframe).toHaveAttribute('src', 'https://www.google.com/maps?q=0,0&output=embed')
    expect(onClose).not.toHaveBeenCalled()
  })
})
