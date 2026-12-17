import { useParams } from 'react-router-dom'
import { useGetInvoiceQuery } from '../../app/customerApi.ts'

function InvoiceDetail() {
  const { accountId, id } = useParams<{ accountId: string; id: string }>()
  const {
    data: invoice,
    isLoading,
    error,
  } = useGetInvoiceQuery({ accountId: accountId ?? '', id: id ?? '' }, {
    skip: !(accountId && id),
  })

  if (isLoading) {
    return <p>Loading invoice...</p>
  }

  if (error) {
    return <p>Failed to load invoice: {JSON.stringify(error)}</p>
  }

  if (!invoice) {
    return <p>No invoice found.</p>
  }

  const rows: Array<[string, string]> = [
    ['Period', `${new Date(invoice.periodStart).toLocaleString()} – ${new Date(invoice.periodEnd).toLocaleString()}`],
    ['Rate plan', invoice.ratePlanType],
    ['Total kWh', invoice.totalKwh.toLocaleString()],
    ['Amount due', `$${Number(invoice.amountDue).toFixed(2)}`],
    ['Generated', new Date(invoice.generatedAt).toLocaleString()],
    ['Due', new Date(invoice.dueDate).toLocaleString()],
    ['Status', invoice.status ?? '—'],
    ...(invoice.paidAt ? ([['Paid', new Date(invoice.paidAt).toLocaleString()]] as Array<[string, string]>) : []),
    ...(invoice.stripeCheckoutSessionId
      ? ([['Stripe checkout session', invoice.stripeCheckoutSessionId]] as Array<[string, string]>)
      : []),
    ...(invoice.stripePaymentIntentId
      ? ([['Stripe payment intent', invoice.stripePaymentIntentId]] as Array<[string, string]>)
      : []),
  ]

  return (
    <div className="space-y-6">
      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <h3 className="text-base font-semibold text-slate-900">
          Invoice {invoice.id}
        </h3>
        <dl className="mt-3 divide-y divide-slate-100 text-sm">
          {rows.map(([label, value]) => (
            <div key={label} className="flex items-center justify-between py-2">
              <dt className="text-slate-500">{label}</dt>
              <dd className="text-slate-900 tabular-nums break-all">{value}</dd>
            </div>
          ))}
        </dl>
      </section>
    </div>
  )
}

export default InvoiceDetail
