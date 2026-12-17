import { useState } from 'react'
import {
  useGetAccountsQuery,
  useGetMetersQuery,
  useGetMeQuery,
  useUpdateAccountWebhookMutation,
} from '../../app/customerApi.ts'

function AccountPage() {
  const { data: me } = useGetMeQuery()
  const { data: accounts, isLoading: accountsLoading, error: accountsError } =
    useGetAccountsQuery()
  const { data: meters, isLoading: metersLoading, error: metersError } =
    useGetMetersQuery()

  const [selectedId, setSelectedId] = useState<string | null>(null)
  const accountId = selectedId ?? accounts?.[0]?.id ?? ''
  const account = accounts?.find((a) => a.id === accountId)

  const [webhook, setWebhook] = useState('')
  const [updateWebhook, { isLoading: saving, error: saveError }] =
    useUpdateAccountWebhookMutation()
  const [saved, setSaved] = useState(false)

  if (accountsLoading || metersLoading) {
    return <p>Loading account...</p>
  }

  if (accountsError) {
    return <p>Failed to load account: {JSON.stringify(accountsError)}</p>
  }

  const webhookDirty = account !== undefined && webhook !== account.contactWebhookUrl

  return (
    <div className="space-y-6">
      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <div className="flex items-center justify-between">
          <h3 className="text-base font-semibold text-slate-900">Profile</h3>
          {me?.name ? <span className="text-sm text-slate-500">{me.name}</span> : null}
        </div>
        {accounts?.length === 0 ? (
          <p className="mt-3 text-sm text-slate-500">No accounts found.</p>
        ) : (
          <label className="mt-3 flex items-center gap-2 text-sm text-slate-500">
            Account
            <select
              className="rounded-md border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-900"
              value={accountId}
              onChange={(e) => {
                setSelectedId(e.target.value)
                setWebhook(accounts?.find((a) => a.id === e.target.value)?.contactWebhookUrl ?? '')
                setSaved(false)
              }}
            >
              {(accounts ?? []).map((a) => (
                <option key={a.id} value={a.id}>
                  {a.id}
                </option>
              ))}
            </select>
          </label>
        )}
      </section>

      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <div className="flex items-center justify-between">
          <h3 className="text-base font-semibold text-slate-900">Meters</h3>
          <span className="text-xs text-slate-500">{meters?.length ?? 0} meters</span>
        </div>
        {metersError ? (
          <p className="mt-3 text-sm text-slate-500">
            Failed to load meters: {JSON.stringify(metersError)}
          </p>
        ) : (meters?.length ?? 0) === 0 ? (
          <p className="mt-3 text-sm text-slate-500">No meters found.</p>
        ) : (
          <table className="mt-3 w-full text-sm text-left">
            <thead className="bg-slate-50 text-slate-700">
              <tr className="border-b border-slate-200">
                <th className="px-4 py-3 font-semibold">Meter</th>
                <th className="px-4 py-3 font-semibold">Account</th>
                <th className="px-4 py-3 font-semibold">Location</th>
              </tr>
            </thead>
            <tbody>
              {(meters ?? []).map((m) => (
                <tr
                  key={m.meterId}
                  className="border-b border-slate-200 last:border-0 hover:bg-slate-50"
                >
                  <td className="px-4 py-3 font-mono text-slate-900">{m.meterId}</td>
                  <td className="px-4 py-3 text-slate-700">{m.accountId}</td>
                  <td className="px-4 py-3 text-slate-700">
                    {m.streetNumber} {m.streetName}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <section className="rounded-lg border border-slate-200 bg-white p-4">
        <h3 className="text-base font-semibold text-slate-900">Contact webhook</h3>
        <p className="mt-1 text-sm text-slate-500">
          Where GridPulse should post customer notifications.
        </p>
        <form
          className="mt-3 flex flex-col gap-3"
          onSubmit={(e) => {
            e.preventDefault()
            if (!account || !webhookDirty) return
            setSaved(false)
            void updateWebhook({ id: account.id, contactWebhookUrl: webhook }).then(
              () => setSaved(true)
            ).catch(() => {})
          }}
        >
          <input
            type="url"
            className="rounded-md border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900"
            placeholder="https://hooks.example.com/gridpulse"
            value={webhook}
            onChange={(e) => {
              setWebhook(e.target.value)
              setSaved(false)
            }}
            disabled={!account || saving}
          />
          <div className="flex items-center gap-3 text-sm">
            <button
              type="submit"
              disabled={!account || !webhookDirty || saving}
              className="rounded-md bg-primary px-4 py-2 text-white hover:bg-primary-hover disabled:cursor-not-allowed disabled:opacity-50"
            >
              {saving ? 'Saving…' : 'Save webhook'}
            </button>
            {saved ? <span className="text-slate-500">Saved.</span> : null}
            {saveError ? (
              <span className="text-slate-500">Failed to save: {JSON.stringify(saveError)}</span>
            ) : null}
          </div>
        </form>
      </section>
    </div>
  )
}

export default AccountPage
