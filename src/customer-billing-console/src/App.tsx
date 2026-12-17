import { Routes, Route } from 'react-router-dom'
import ErrorBoundary from './features/shared/ErrorBoundary'
import Landing from './Landing.tsx'
import RequireAuth from './auth/RequireAuth.tsx'
import RequireRole from './auth/RequireRole.tsx'
import UsagePage from './features/usage/UsagePage.tsx'
import InvoicesList from './features/invoices/InvoicesList.tsx'
import InvoiceDetail from './features/invoices/InvoiceDetail.tsx'
import AccountPage from './features/account/AccountPage.tsx'

function App() {
  return (
    <ErrorBoundary>
      <Routes>
        <Route path="/" element={<Landing />} />
        <Route path="/callback" element={<div>Signing in...</div>} />
        <Route element={<RequireAuth />}>
          <Route element={<RequireRole role="customer" />}>
            <Route path="/usage" element={<UsagePage />} />
            <Route path="/invoices" element={<InvoicesList />} />
            <Route path="/invoices/:accountId/:id" element={<InvoiceDetail />} />
            <Route path="/account" element={<AccountPage />} />
          </Route>
        </Route>
      </Routes>
    </ErrorBoundary>
  )
}

export default App
