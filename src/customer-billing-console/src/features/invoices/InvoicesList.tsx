import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useGetAccountsQuery, useGetInvoicesQuery } from '../../app/customerApi.ts'

function InvoicesList() {
  const { data: accounts, isLoading: accountsLoading, error: accountsError } =
    useGetAccountsQuery()
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const accountId = selectedId ?? accounts?.[0]?.id ?? ''
  const hasAccount = accountId !== ''

  const {
    data: invoices,
    isLoading: invoicesLoading,
    error: invoicesError,
  } = useGetInvoicesQuery(accountId, { skip: !hasAccount })

  if (accountsLoading || (hasAccount && invoicesLoading)) {
    return <p>Loading invoices...</p>
  }

  if (accountsError) {
    return <p>Failed to load accounts: {JSON.stringify(accountsError)}</p>
  }

  return (
    <div className="space-y-6">
      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h3 className="text-base font-semibold text-slate-900">Invoices</h3>
          <div className="flex items-center gap-3">
            <span className="text-xs text-slate-500">
              {invoices?.length ?? 0} invoiced
            </span>
            <label className="flex items-center gap-2 text-sm text-slate-500">
              Account
              <select
                className="rounded-md border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-900"
                value={accountId}
                onChange={(e) => setSelectedId(e.target.value)}
              >
                {(accounts ?? []).map((a) => (
                  <option key={a.id} value={a.id}>
                    {a.id}
                  </option>
                ))}
              </select>
            </label>
          </div>
        </div>
        {hasAccount && invoicesError ? (
          <p className="mt-3 text-sm text-slate-500">
            Failed to load invoices: {JSON.stringify(invoicesError)}
          </p>
        ) : (invoices?.length ?? 0) === 0 ? (
          <p className="mt-3 text-sm text-slate-500">No invoices yet.</p>
        ) : (
          <table className="mt-3 w-full text-sm text-left">
            <thead className="bg-slate-50 text-slate-700">
              <tr className="border-b border-slate-200">
                <th className="px-4 py-3 font-semibold">Period</th>
                <th className="px-4 py-3 font-semibold">Rate plan</th>
                <th className="px-4 py-3 text-right font-semibold">kWh</th>
                <th className="px-4 py-3 text-right font-semibold">Amount due</th>
                <th className="px-4 py-3 font-semibold">Status</th>
              </tr>
            </thead>
            <tbody>
              {(invoices ?? []).map((inv) => (
                <tr
                  key={inv.id}
                  className="border-b border-slate-200 last:border-0 hover:bg-slate-50"
                >
                  <td className="px-4 py-3 text-slate-700 tabular-nums">
                    {new Date(inv.periodStart).toLocaleDateString()} –{' '}
                    {new Date(inv.periodEnd).toLocaleDateString()}
                  </td>
                  <td className="px-4 py-3 text-slate-700">{inv.ratePlanType}</td>
                  <td className="px-4 py-3 text-right text-slate-700 tabular-nums">
                    {inv.totalKwh.toLocaleString()}
                  </td>
                  <td className="px-4 py-3 text-right text-slate-900 tabular-nums">
                    ${Number(inv.amountDue).toFixed(2)}
                  </td>
                  <td className="px-4 py-3">
                    <Link
                      to={`/invoices/${inv.accountId}/${inv.id}`}
                      className="text-slate-900 underline decoration-slate-300 underline-offset-2 hover:text-slate-700"
                    >
                      {inv.status ?? '—'}
                    </Link>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </div>
  )
}

export default InvoicesList
