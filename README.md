<!-- markdownlint-disable-next-line MD041 -->
**[→ Read the one-page portfolio](https://terrence721.github.io/GridPulse/portfolio.html)** — the 60-second version, with links back into this repo for anyone who wants to go deeper.

# ⚡ GridPulse — Real-Time Event-Driven Utility Operations Platform

[![CodeQL](https://github.com/Terrence721/GridPulse/actions/workflows/codeql.yml/badge.svg)](https://github.com/Terrence721/GridPulse/actions/workflows/codeql.yml)

<!-- markdownlint-disable-next-line MD036 -->
**Status:** Phases 1 through 3 all complete, plus three post-Phase-3 features — Green Button/NAESB ESPI data export, a real Stripe payment integration, and Grid Operations (outage detection & work orders), all live-verified. All six services (Account/Customer Service, Meter Simulator, Usage Aggregation, Billing, Grid Operations, Notification Service) run end-to-end over real Kafka events through a real Confluent Schema Registry. **Phase 4a (Grid Operations console) is functionally complete and live-verified** — Duende IdentityServer, the Grid Operations BFF gateway, and the React/Redux Toolkit frontend (OIDC login, role-based routing, a Work Orders queue, an Outages view, a map-location feature) are all built and live-verified end-to-end, and under automated tests — **1,024 .NET + 132 Vitest tests (1,156 total) passing in the CI fast gate, with 15 Playwright browser tests and the `AppHost.Tests` stack tests in their own jobs**. Remaining: UI polish. See [Build Phases](#-build-phases).

GridPulse is a self-contained, event-driven platform simulating a utility company's meter-reading, usage-aggregation, and billing pipeline. It's an original portfolio project (not a fork or a cloned tutorial) built to demonstrate principal-level system design: distributed systems, microservices decomposition, event streaming, resilient service-to-service communication, CI/CD, and production-grade observability. The domain is utility metering/billing, but the pipeline shape — high-volume telemetry in, aggregation, billing out — generalizes to IoT sensor networks, subscription usage billing, or order processing.

## 🧭 Start Here

- **[Design Document](docs/gridpulse-design-doc.html)** — full architecture rationale, service breakdown, event contracts, cross-cutting concerns, and interview talking points.
- **[`docs/architecture.md`](docs/architecture.md)** — decision-by-decision reasoning (context, alternatives, consequences) for design choices made along the way.
- **[`todo.md`](todo.md)** — the source of truth for what's done and what's left, phase by phase.
- **[Wiki](https://github.com/Terrence721/GridPulse/wiki)** — short pointers into the docs, one page per service as each one lands.
- **[Project board](https://github.com/users/Terrence721/projects/9)** — Backlog/Planned/In Progress/Verification & QA/Done, synced with `todo.md`.

It's being built to demonstrate:

- Original architecture and decision-making across a full event-driven microservices stack — not a cloned reference app
- The real stack used on the job: .NET Core / .NET Aspire, React + TypeScript + Redux Toolkit, Kafka, GitHub Actions CI/CD, OpenTelemetry-based observability
- Polyglot service design (a Node.js Notification Service alongside the .NET core) with consistent event contracts across the language boundary
- Domain modeling with proper OOP/SOLID design (rate plans as a Strategy pattern)
- A system deployable end-to-end and demoable live, not just describable

This is not a commercial-grade billing system (Stripe payment collection is real but confined to test mode — no live card data, no real money movement — and there's no NERC/FERC compliance), not built for massive scale, and not a mobile app — web dashboard only.

---

## 🧭 Why This Project Matters

Most portfolio projects stop at "it works." This one is deliberately scoped to also answer the questions a principal-level interview actually asks: why event-driven over a monolith for this domain (independent scaling of ingestion vs. billing, a natural audit trail of events, easy to add new consumers later), what trade-offs were considered (Kafka over a simpler queue like RabbitMQ, for throughput and replay-ability), how idempotency is handled given Kafka's at-least-once delivery guarantees, how the design would scale to real meter volumes (partitioning on `meterId`, consumer group scaling), and what would change for a real production deployment (multi-region, real payment processing, compliance). The full reasoning for each is in the [design document](docs/gridpulse-design-doc.html).

---

## 🏗 Architecture Overview

Target-state architecture — an event-driven pipeline with a clear separation between ingestion, processing, and presentation:

```text
Meter Simulator (.NET worker)
        │  produces
        ▼
Kafka: meter.readings.raw
        │  consumes
        ▼
Usage Aggregation Service (.NET)        — validates/normalizes readings, rolls up into
        │  produces                       hourly/daily usage, writes to TimescaleDB;
        │                                 also detects meters that stop transmitting
        ▼
Kafka: usage.aggregated
        │  consumes
        ▼
Billing Service (.NET)                  — applies rate plans (Strategy pattern),
        │  produces                       generates invoices
        ▼
Kafka: billing.invoice.generated
        │  consumes
        ▼
Notification Service (Node.js)          — polyglot by design: real webhook notifications, built

Kafka: usage.anomaly.detected            — published by Usage Aggregation when a meter
        │  consumes                        stops transmitting readings
        ▼
Grid Operations Service (.NET)          — correlates quiet meters into outages, tracks
        │                                 tech-filed & auto-detected work orders
        ▼
Grid Operations BFF / API Gateway       — separate from the customer-facing gateway below;
(.NET Aspire, OIDC auth via               live-verified end-to-end — Phase 4a, done
 Duende IdentityServer)
        │
        ▼
Outage & Work Order Dashboard           — its own frontend for field crews/dispatchers:
(React + Redux Toolkit)                   work-order queue, outages view, map-location links —
                                           Phase 4a, live-verified (Vitest-covered; polish left)

Account/Customer Service (.NET)         — owns customer & meter registration, REST API, built
        │
        ▼
BFF / API Gateway (.NET Aspire)         — aggregates data for the UI, OIDC auth — Phase 4b
        │
        ▼
React + Redux Toolkit Dashboard          — live usage charts, invoice history, account mgmt — Phase 4b
```

All services are orchestrated locally and in CI via **.NET Aspire**. Beyond the core loop pictured above, Usage Aggregation also exports real Green Button/NAESB ESPI usage data over HTTP, Billing collects real (test-mode) Stripe payments against generated invoices, and Grid Operations tracks real outages and work orders correlated from meters that stop transmitting — see [`docs/architecture.md`](docs/architecture.md) for all three.

**Where things actually stand right now (Phase 3 complete, plus ESPI, Stripe, and Grid Operations):** the Kafka topics above are real — all six services produce and consume Avro-encoded events through a real Confluent Schema Registry, replacing the direct REST calls Phase 1 used first to get the domain logic right. The full six-service pipeline is verified live end-to-end, including a real `Invoice` row landing in Postgres from real Kafka traffic, a real webhook delivered by Notification Service, real ESPI usage data served over HTTP, a real Stripe test-mode payment collected end to end, and real outages/work orders correlated from meters that stopped transmitting — see [Build Phases](#-build-phases).

---

## 📋 Build Phases

Tracked in detail in [`todo.md`](todo.md) (the source of truth) and the [project board](https://github.com/users/Terrence721/projects/9); mirrored here as a quick-glance checklist.

- [x] **Phase 1 — Core loop, no Kafka.** Meter Simulator → Usage Aggregation → Billing via direct REST calls, single Postgres DB.
- [x] **Phase 2 — Introduce Kafka.** Replace REST calls between services with Kafka topics; add a schema registry.
- [x] **Phase 3 — Polyglot + accounts.** Add the Node.js Notification Service and the Account/Customer Service.
- [ ] **Phase 4a — Grid Operations console.** Duende IdentityServer, the Grid Operations BFF gateway, and the React/Redux Toolkit frontend are all built and live-verified end-to-end, under automated tests (135 gateway + 64 frontend Vitest, plus 15 Playwright browser tests that drive login → work-order reads → geocode → detail against the live stack). Left open: remaining UI polish.
- [x] **Phase 4b — Customer billing dashboard.** Build the React/Redux Toolkit dashboard and BFF gateway for usage/billing.
- [x] **Phase 5 — CI/CD.** GitHub Actions build/test/containerize/deploy pipeline: `cicd.yml` builds and pushes every service image to GHCR, deploys the stack with Docker Compose, and smokes each service's `/health` post-deploy.
- [ ] **Phase 6 — Observability & resiliency.** OpenTelemetry, dashboards, retries/circuit breakers, dead-letter queues, chaos testing.

Three features shipped after Phase 3, ahead of Phase 4: Green Button/NAESB ESPI usage-data export (Usage Aggregation), a real Stripe test-mode payment integration (Billing), and Grid Operations (outage detection & work orders, a new sixth service) — all live-verified. See [`todo.md`](todo.md) for the full write-up of each.

## Repository Layout

```text
src/            .NET services and the Aspire AppHost/ServiceDefaults
tests/          Unit and integration test projects
docs/           Design doc and any supplementary docs
```

(Populated incrementally — see Build Phases above.)

## 🖥 Running Locally

All six services — Account/Customer Service, Meter Simulator, Usage Aggregation, Billing, Grid Operations, and the Node.js Notification Service — are wired in and boot together today, communicating entirely over real Kafka:

```text
dotnet run --project src/AppHost
```

This provisions Postgres, Kafka, and a Confluent Schema Registry (all via Docker) and starts the Aspire
dashboard — the link prints in the console. Every service registers itself in
[`src/AppHost/AppHost.cs`](src/AppHost/AppHost.cs), so the same command keeps working as later phases fill in.

Open [`GridPulse.code-workspace`](GridPulse.code-workspace) in VS Code for the configured dev experience (recommended extensions, `dotnet.defaultSolution` pointed at `GridPulse.slnx`, sane file/search excludes for `bin`/`obj`/`node_modules`).

### Getting started — running the full stack locally, step by step

1. **Confirm Docker Desktop's engine is running** (Postgres, Kafka, the Schema Registry, and Kafka UI run as Docker containers the Aspire CLI creates at startup). Quick sanity check: `docker run --rm postgres:16-alpine echo container-ok` should print `container-ok`. If the engine was down when a session tried to create containers, they silently never materialize, every service's `/health` fails, and the dashboard shows resources as **Running (Unhealthy)** — that failure can't heal in place, so the fix is a clean restart after the engine is confirmed up.
2. **Start the stack.** From the repo root, either:
   - `pwsh ./scripts/run-app.ps1` — foreground: runs a Postgres backup job, then `dotnet run` of the AppHost, and sweeps the session's containers + processes on exit or Ctrl+C; or
   - `pwsh ./scripts/start-apphost-background.ps1` — unattended/background (what the Scheduled Task runs; logs to `%LOCALAPPDATA%\GridPulse\logs\apphost.log`).
   - Plain `dotnet run --project src/AppHost` also works but has no backup job and no guaranteed cleanup.
3. **Wait for readiness.** The console prints `Resource '<name>' is ready` per resource; the dashboard link also prints. Startup takes a couple of minutes — the two React dev servers (`yarn dev`) build slowest.
4. **Verify health.** The dashboard's REST API isn't reliable; the per-run SQLite DB is the source of truth: `~/.aspire/dashboard/runs/<RunId>/dashboard.db` (find the newest `<RunId>`). Query `dashboard_resource_health_reports` — every row `status = 0` means healthy (a `NULL` just means that resource hadn't run a check yet). `dashboard_resource_urls` has the host-mapped URLs.
5. **Open the app and log in.** Ports are stable across sessions (each service pins its own; only the Docker-container ports randomize per run):

   | What | URL |
   |------|-----|
   | Duende Identity login | `https://localhost:7105/Account/Login` (plain-HTTP fallback `http://localhost:5105/Account/Login`) |
   | Grid Operations console | `http://localhost:5107/` |
   | Customer billing console | `http://localhost:5109/` |
   | Grid Operations gateway | `http://localhost:5106/` (https `:7106`) |
   | Customer billing gateway | `http://localhost:5108/` (https `:7108`) |

   Dev-only demo accounts (seeded by `src/Identity/Pages/TestUsers.cs`, Development-environment only): `aisha.morrison` / `CustomerDemo!1` (customer role — the billing-console persona), `jordan.alvarez` / `DispatcherDemo!1` (dispatcher role — the grid-ops persona). If a page says "this page isn't working" but its port responds, it's usually a stale tab holding a dead connection from an earlier session — open a fresh tab.
6. **Stop the stack.** `pwsh ./scripts/stop-app.ps1` (also runs automatically at the end of `run-app.ps1`); for the background mode, stop your launcher task and then sweep with `stop-app.ps1`.

### Dev-loop scripts

[`scripts/`](scripts/) has a set of PowerShell helpers for the local dev loop, on top of the bare `dotnet run` above — see [`todo.md`](todo.md) for the full reasoning behind each:

- `run-app.ps1` / `stop-app.ps1` — run the AppHost in the foreground with a guaranteed cleanup sweep afterward (containers + processes), even on a crash or a forceful kill.
- `backup-postgres.ps1` / `restore-postgres.ps1` — back up/restore GridPulse's live local Postgres data; a backup runs automatically at the start of every `run-app.ps1` session.
- `start-apphost-background.ps1` / `setup-gridpulse-autostart-task.ps1` — run the AppHost unattended and register it to start automatically at Windows logon via a Scheduled Task, independent of VS Code or any editor being open.

### Playwright e2e suite — the app must be running first

The e2e tests (`e2e/`) drive a real browser against the real stack: a live console dev server, Duende Identity, the gateway, and the Postgres data behind them. The suite's `globalSetup` (`e2e/src/global-setup.ts`) **waits for** the console and **discovers this session's Identity/Gateway ports from it** — it never boots the Aspire graph itself, because standing up the full graph from under the test runner OOMs a 16 GB host (see `e2e/playwright.config.ts`). So with no app running, `globalSetup` times out after 120 s and the run aborts with zero tests executed — the suite can only go green against a live session.

Use [`run-e2e.ps1`](run-e2e.ps1) at the repo root; it bridges that gap with two modes:

- **attach** (default behavior when the console is already reachable, e.g. `http://localhost:5107/`): runs the suite against the live session and never touches it — no start, no cleanup. This is the mode to use after [`scripts/run-app.ps1`](scripts/run-app.ps1) or `dotnet run --project src/AppHost`.
- **start**: if the console is *not* reachable, builds and launches the AppHost in the background, waits up to 10 min for the console to become healthy, runs the suite, then sweeps the session's processes and containers (same cleanup as `run-app.ps1`).

```powershell
pwsh ./run-e2e.ps1
```

### Prerequisites

- .NET 10 SDK
- .NET 11 runtime (the Aspire 17 CLI targets .NET 11 — the .NET 11 SDK or runtime both work)
- [Aspire CLI](https://aspire.dev) **17.0.0** (`irm https://aspire.dev/install.ps1 | iex` on Windows, `curl -sSL https://aspire.dev/install.sh | bash` on Linux/macOS) — matches this repo's `Aspire.Hosting.*` 17.0.x NuGet package version. (The CLI release is `17.0.0`; `17.0.1` is a NuGet-only patch, not a separate CLI release.)
- Docker Desktop (for Postgres, Kafka, and the Confluent Schema Registry)
- Node.js 20+ with [Corepack](https://nodejs.org/api/corepack.html) enabled (`corepack enable`) — resolves the pinned **Yarn 4.18.0** automatically for the Notification Service, added in Phase 3
- [Stripe CLI](https://stripe.com/docs/stripe-cli) (optional, only for exercising the real payment flow locally) — `stripe listen --forward-to http://localhost:5102/webhooks/stripe` forwards real test-mode webhooks with no public tunnel needed; see `docs/architecture.md`'s Stripe entry for the full local-verification runbook

### Package management

All JS/TS packages in this repo (Notification Service, React dashboard, shared tooling) are managed with **Yarn Berry**, pinned to a specific version via `packageManager` in [`package.json`](package.json) so `corepack` resolves the same version everywhere. Shared dependency versions live in [`.yarnrc.yml`](.yarnrc.yml)'s `catalog`/`catalogs`, referenced from each package via the `catalog:` protocol instead of hardcoding a version per package — populated as each JS/TS package is actually added.

---

This project is an original design (see [`docs/gridpulse-design-doc.html`](docs/gridpulse-design-doc.html)) and is intended as a technical portfolio artifact.

## License

[MIT](LICENSE) © 2026 Terrence Daniels
