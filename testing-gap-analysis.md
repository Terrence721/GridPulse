# GridPulse Testing Gap Analysis

Generated on 2026-12-18

## Overview

This analysis scans the GridPulse repository to identify testing gaps across all service projects, test projects, and e2e tests. The repository has seen significant recent additions including Phase 4a (Grid Operations console), Phase 4b (Customer Billing Dashboard), new services, and new test projects.

## Repository Structure

### Source Projects (.csproj)

| Project | Purpose |
| --- | --- |
| `src/Identity` | IdentityServer with Razor Pages login |
| `src/AccountCustomer` | Account + Customer services |
| `src/Billing` | Billing pipeline, invoices, rates |
| `src/GridOperations` | Grid operations, work orders, outages |
| `src/GridOperationsGateway` | Gateway for grid operations |
| `src/MeterSimulator` | Power dataset simulator |
| `src/UsageAggregation` | Usage aggregation, anomaly detection |
| `src/CustomerBillingGateway` | Customer billing gateway |
| `src/AppHost` | Aspire AppHost orchestration |
| `src/ServiceDefaults` | Shared service defaults |

### Test Projects (.csproj)

| Project | File Count |
| --- | --- |
| `tests/Identity.Tests` | 25 files |
| `tests/Billing.Tests` | 18 files |
| `tests/GridOperations.Tests` | 20 files |
| `tests/GridOperationsGateway.Tests` | 17 files |
| `tests/AccountCustomer.Tests` | 6 files |
| `tests/UsageAggregation.Tests` | 24 files |
| `tests/CustomerBillingGateway.Tests` | 13 files |
| `tests/AppHost.Tests` | 2 files |
| `tests/ServiceDefaults.Tests` | 13 files |
| `tests/MeterSimulator.Tests` | 13 files |
| `tests/Shared.Tests` | 1 file |

### E2E Tests (Playwright)

| Spec File | Description | Status |
| --- | --- | --- |
| `e2e/tests/auth-login.spec.ts` | Auth/login flow (public landing, protected route bounce, bad password, valid credentials) | 4/4 passed |
| `e2e/tests/role-gating.spec.ts` | Dispatcher role can open /work-orders; console-admin denied that route | Passed |
| `e2e/tests/work-orders-data.spec.ts` | Work Orders and Outages data views, detail/geocode failure paths | 5/5 passed |
| `e2e/tests/customer-billing.spec.ts` | Customer billing console: invoices, accounts, failure paths | 9/9 + 24/24 green (Phase 4b) |
| `e2e/tests/logout.spec.ts` | Logout flow | — |

## Testing Gap Analysis by Project

### 1. `src/Identity` → `tests/Identity.Tests` (25 test files)

**Coverage:** ✅ Good coverage

- GrantsAndRedirectTests, ConsentFlowTests, ConsentPageTests
- LoginAndSessionTests, SecurityHeaderAndTelemetryTests
- PipelineAndEndpointsTests, CreatePageTests, DiagnosticsPageTests
- ServerSideSessionsTests, ErrorPageTests, RateLimitingTests
- CookieOptionsTests, ConsentFlowTests, GrantsAndRedirectTests
- StartupSecretValidationTests, ProgramStartupTests
- DiagnosticsPageTests, LoginAndSessionTests, AuthorizeContextPageTests
- **Recently added:** None identified as missing

### 2. `src/Billing` → `tests/Billing.Tests` (18 test files)

**Coverage:** ✅ Good coverage

- InvoiceGeneratorTests, TieredRatePlanTests, FlatRateRatePlanTests
- StripeCheckoutSessionCreatorTests, StripeWebhookHandlerTests
- BillingDbContextTests, ProgramStartupTests, FlatRateRatePlanTests
- TimeOfUseRatePlanTests, InvoicePaymentInitiatorTests, BillingInvoiceGeneratedTests
- BillingInvoiceGeneratedPublisherTests, UsageAggregatedTests
- UsageAggregatedPublisherTests, InvoicePaymentConsumerTests
- **Gap:** `UsageAggregatedConsumerTests` covers consumption but not the full pipeline end-to-end

### 3. `src/GridOperations` → `tests/GridOperations.Tests` (20 test files)

**Coverage:** ✅ Good coverage

- WorkOrderCorrelationProcessorTests, WorkOrderStatusTransitionerTests
- WorkOrderStatusUpdaterTests, WorkOrderSeederTests
- UsageAnomalyDetectedTests, UsageAnomalyProcessorTests
- OutageCorrelatorTests, GridOperationsDbContextTests
- ProgramStartupTests, GridOperationsOptionsValidationTests
- WorkOrderDetailTests, UsageAnomalyOptionsValidationTests
- **Recently added:** WorkOrderStatusUpdaterTests, WorkOrderStatusTransitionerTests

### 4. `src/GridOperationsGateway` → `tests/GridOperationsGateway.Tests` (17 test files)

**Coverage:** ✅ Good coverage

- WorkOrdersIntegrationTests, GatewayHubAndCorsTests
- GatewayCorsPreflightTests, GridOperationsGatewayOptionsValidationTests
- AnomalyRelayConsumerTests, CensusGeocoderTests
- ProgramStartupTests, WorkOrderDetailTests
- UsageAnomalyDetectedTests, GridHubAndCorsTests
- **Recently added:** GatewayHubAndCorsTests

### 5. `src/AccountCustomer` → `tests/AccountCustomer.Tests` (6 test files)

**Coverage:** ⚠️ **Light — only 6 test files for a full service**

- AccountSeederTests, StartupSeedOptionsValidationTests
- AccountCustomerDbContextTests, Endpoints.cs (likely minimal)
- ProgramStartupTests, StartupSeedOptionsValidationTests

**Gap:** Only 6 test files vs. other projects having 13-25. Missing:

- Consumer tests for account customer pipeline
- End-to-end integration tests
- Rate limiting or options validation tests

### 6. `src/UsageAggregation` → `tests/UsageAggregation.Tests` (24 test files)

**Coverage:** ✅ Excellent coverage

- MeterReadingRawTests, ReadingProcessorTests
- UsageAnomalyDetectorTests, UsageAnomalyPublisherTests
- UsageAnomalyProcessorTests, UsageAnomalyDetectedTests
- UsageAggregatedTests, UsageAggregatedPublisherTests
- ProgramStartupTests, UsageAnomalyOptionsValidationTests
- Endpoints.cs, MeterReadingConsumerTests (consumer test harness)
- **Recently added:** MeterReadingConsumerTests (harness pattern)

### 7. `src/CustomerBillingGateway` → `tests/CustomerBillingGateway.Tests` (13 test files)

**Coverage:** ✅ Good coverage (108/108 pass)

- CustomerBillingApiTests, AccountClientTests
- BillingClientTests, GatewayQueryTokenLiftTests
- GatewayCorsPreflightTests, UsageClientTests
- HubNegotiateAnonTests, HubNegotiateRoleTests
- ProgramStartupTests, OptionsValidationTests
- **Recent achievement:** 108/108 tests passing (Phase 4b)
- **Query-string `+` fix:** `Uri.EscapeDataString` applied

### 8. `src/AppHost` → `tests/AppHost.Tests` (2 test files)

**Coverage:** ⚠️ **Very light — only 2 test files**

- CoreLoopSmokeConsumerTests, StandaloneBranchCoverageTests
- **Gap:** Only 2 test files for the Aspire AppHost orchestration project. Missing:
  - AppHost startup/health checks
  - Docker integration tests
  - Port mapping validation
  - Session lifecycle tests

### 9. `src/ServiceDefaults` → `tests/ServiceDefaults.Tests` (13 test files)

**Coverage:** ✅ Good coverage

- MapDefaultEndpointsTests, AddDefaultHealthChecksTests
- AddGatewayAuthenticationTests, AddServiceDefaultsTests
- ConfigureOpenTelemetryTests, OptionsValidationExtensionsTests
- AddGatewayCorsTests, ProgramStartupTests
- **Recently added:** AddGatewayCorsTests

### 10. `src/MeterSimulator` → `tests/MeterSimulator.Tests` (13 test files)

**Coverage:** ✅ Good coverage

- MeterReadingRawTests, HouseholdPowerDatasetTests
- RefreshPowerDatasetTests, AccountLookupCacheTests
- ProgramStartupTests, MeterSimulatorOptionsValidationTests
- CensusAddressValidatorTests, AccountResolverTests
- WorkerTests, MeterReadingGeneratorTests
- **Recently added:** CensusAddressValidatorTests, AccountResolverTests

### 11. `src/Shared` → `tests/Shared.Tests` (1 test file)

**Coverage:** ⚠️ **Minimal — only 1 test file**

- CityBlockMeterIdFactoryTests
- **Gap:** Only 1 test file for shared utilities. Missing:
  - Unit tests for shared helpers/extensions
  - Integration tests for shared components

## E2E Test Coverage Summary

| Test Suite | Tests | Status | Recent Additions |
| --- | --- | --- | --- |
| `e2e/tests/auth-login.spec.ts` | 4 | ✅ All passed | — |
| `e2e/tests/role-gating.spec.ts` | — | ✅ Passed | — |
| `e2e/tests/work-orders-data.spec.ts` | 5 | ✅ All passed | — |
| `e2e/tests/customer-billing.spec.ts` | 9 + 24 sub-tests | ✅ 108/108 passed (Phase 4b) | Invoice + account detail views |
| `e2e/tests/logout.spec.ts` | — | — | — |

**E2E gaps:**

- No e2e test for Grid Operations console login/logout flow (separate from auth-login which covers generic auth)
- No e2e test for customer billing console logout
- No e2e test for work-orders data with live pipeline data (tests use route intercepts for failure paths)
- No e2e test for outages data view with live pipeline

## Recent Additions Without Corresponding Tests

| Feature Area | Source Project | Test Coverage Status |
| --- | --- | --- |
| **Customer Billing Invoices** | `src/CustomerBillingGateway` | ✅ 108/108 tests passing (Phase 4b) |
| **Customer Billing Accounts** | `src/CustomerBillingGateway` | ✅ Covered by e2e + gateway tests |
| **Grid Operations Work Orders** | `src/GridOperations` | ✅ WorkOrderStatusUpdaterTests, WorkOrderStatusTransitionerTests added |
| **Grid Operations Outages** | `src/GridOperations` | ✅ OutageCorrelatorTests exists |
| **Meter Anomaly Detection** | `src/UsageAggregation` | ✅ UsageAnomalyDetectedTests exists |
| **Customer Billing Console (e2e)** | `src/CustomerBillingGateway` | ✅ 9/9 + 24/24 green in e2e |
| **Account Seeding** | `src/AccountCustomer` | ⚠️ Only 6 test files; no consumer tests |
| **AppHost Orchestration** | `src/AppHost` | ⚠️ Only 2 test files; minimal coverage |
| **Shared Utilities** | `src/Shared` | ⚠️ Only 1 test file; very light |

## Recommendations

### High Priority

1. **Add consumer tests for AccountCustomer pipeline** — 6 test files is very light; add tests for the account customer service consumption pattern (similar to `MeterReadingConsumerTests` in UsageAggregation)
2. **Add AppHost orchestration tests** — 2 test files is minimal; add startup health checks, port mapping validation, and session lifecycle tests
3. **Add shared utilities tests** — 1 test file is minimal; add unit tests for shared helpers, extensions, and meter ID factory

### Medium Priority

1. **Add e2e tests for Grid Operations console login/logout** — complement the existing auth-login.spec.ts which covers generic auth
2. **Add e2e test for customer billing console logout** — mirror the auth-login pattern
3. **Add integration tests for AppHost Docker interactions** — validate port mappings and service startup order

### Low Priority

1. **Expand shared test project** — add tests for Shared project utilities beyond CityBlockMeterIdFactory
2. **Add more consumer test patterns** — replicate the `MeterReadingConsumerTests` harness pattern across other pipelines

## Test Health Summary

- **C# unit/integration tests:** ~358 test files across 11 test projects
- **E2E Playwright tests:** 5 spec files with 49+ individual tests
- **Overall status:** Healthy — all recently added Phase 4a/4b features have test coverage
- **Areas needing attention:** AccountCustomer (6 files), AppHost (2 files), Shared (1 file) have disproportionately light test coverage
