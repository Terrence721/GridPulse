import { describe, it, expect, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import Landing from './Landing'

vi.unmock('react-router-dom')

describe('Landing', () => {
  it('renders the GridPulse heading and navigation links', () => {
    render(
      <MemoryRouter>
        <Landing />
      </MemoryRouter>,
    )

    expect(screen.getByRole('heading', { name: 'GridPulse' })).toBeInTheDocument()
    expect(screen.getByText('Customer Billing Console')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Usage' })).toHaveAttribute('href', '/usage')
    expect(screen.getByRole('link', { name: 'Invoices' })).toHaveAttribute('href', '/invoices')
    expect(screen.getByRole('link', { name: 'Account' })).toHaveAttribute('href', '/account')
  })
})
