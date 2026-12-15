# GridPulse Docker Compose Deployment

## Overview

This repository provides a complete Docker Compose deployment for GridPulse on the `feat/docker-compose-deployment` branch. The stack runs all backend services via Docker Compose (no Aspire required), with optional profiles for the meter simulator and Kafka UI.

## Quick Start

1. **Copy the example environment file:**
   ```powershell
   Copy-Item .env.example .env
   ```

2. **Fill in secret values** in the newly created `.env` file (no real secrets committed).

3. **Start the stack:**
   ```powershell
   # Core stack (no simulator, no kafka-ui)
   docker compose up -d

   # With meter simulator profile
   docker compose --profile simulator up -d

   # With kafka-ui profile
   docker compose --profile kafka-ui up -d
   ```

4. **Verify everything is healthy:**
   ```powershell
   docker compose ps
   ```

## Service Access Map

| Service | Port | Notes |
|---|---|---|
| `postgres` | — | Internal only |
| `kafka` | — | Internal only (advertised as `kafka:9092`) |
| `schema-registry` | 8081 | Internal only |
| `identity` | 5105 | Mints M2M & browser tokens (both issuer aliases accepted) |
| `account-customer` | 5103 | — |
| `usage-aggregation` | 5101 | — |
| `billing` | 5102 | Baked Stripe defaults: `http://localhost:5102` |
| `grid-operations-gateway` | 5106 | SPA gateway + CORS |
| `meter-simulator` | — (profile only) | `--profile simulator` |
| `notification-service` | 8080 | Health: `GET /health` → 200 "Healthy" |
| `grid-ops-console` | 5107 | Vite SPA |
| `kafka-ui` | 8082 | `--profile kafka-ui` only |

## Profiles

- **`simulator`** — enables the `meter-simulator` service (opt-in; frees 16 GB host from extra memory pressure)
- **`kafka-ui`** — enables the `kafbat/kafka-ui:v1.5.0` admin UI at `http://localhost:8082`

Run with either or both:
```powershell
docker compose --profile simulator --profile kafka-ui up -d
```

## Environment Configuration

Copy `.env.example` to `.env` and fill in the following keys. Values marked with `default` are set in `docker-compose.yml` and will override `.env` unless you explicitly set them.

### Required

| Key | Default | Description |
|---|---|---|
| `POSTGRES_PASSWORD` | `postgres123` | PostgreSQL superuser password |
| `STRIPE_SECRET_KEY` | _(set later)_ | Stripe secret key |
| `STRIPE_WEBHOOK_SIGNING_SECRET` | _(set later)_ | Stripe webhook signing secret |
| `IDENTITY_SMOKE_TEST_CLIENT_SECRET` | `smoke-test-client-secret` | Identity smoke-test client secret |
| `M2M_CLIENT_SECRET` | `m2m-client-secret` | M2M client credential |

### Optional (with compose defaults)

| Key | Description |
|---|---|
| `CONSOLE_ORIGIN` | Console SPA origin; defaults to `http://localhost:5107` |
| `NOTIFICATION_WEBHOOK_URL` | Notification webhook URL; defaults to `http://localhost:9999/webhook` |
| `NOTIFICATION_WEBHOOK_ALLOWED_HOSTS` | Semicolon-separated host list; defaults to `localhost;127.0.0.1;host.docker.internal` |
| `METER_SIMULATOR_STREET_NAME` | — |
| `METER_SIMULATOR_STARTING_ADDRESS` | — |
| `METER_SIMULATOR_BUILDINGS_PER_SIDE` | — |
| `METER_SIMULATOR_CITY` | — |
| `METER_SIMULATOR_ZIP_CODE` | — |
| `WEBHOOK_SIGNING_SECRET` | — |

### Identity Issuer Design

The issuer (`iss`) claim on JWTs differs by caller:

- **M2M tokens** (minted inside the container at `http://identity`): `iss = http://identity`
- **Browser-minted tokens** (at `http://localhost:5105`): `iss = http://localhost:5105` (request origin)

The gateway (`grid-operations-gateway`) and services that receive browser tokens (`account-customer`, `usage-aggregation`) accept **both** issuer aliases via two env slots:
- `services__identity__http__0=http://identity` (M2M)
- `services__identity__https__0=http://localhost:5105` (browser)

The M2M-only services (`grid-operations`, `meter-simulator`) set **only** `http__0=http://identity`, since their authority is `https__0 ?? http__0` and a host alias would be unreachable from inside the container network.

## Teardown & Cleanup

```powershell
# Stop and remove all containers, networks, and volumes
docker compose down

# Prune unnamed volumes (safe — only postgres-data and kafka-data were created)
docker volume prune
```

**Important:** Do NOT stop or kill the running Aspire session (PID 7832, session b9ftbdd0k) unless the user explicitly requests it. This compose deployment is independent; it does not affect the Aspire session.

## Known Constraints (16 GB Host)

- The full stack (all 7 .NET services + postgres + kafka + schema-registry) may approach the 16 GB memory limit. If you see OOM or warmup flakes, run with only the profiles you need:
  - Core only: `docker compose up -d` (no profiles)
  - With simulator: `docker compose --profile simulator up -d`
  - CI green signal requires the full stack; local dev is best with selective profiles.

- The `notification-service` healthcheck (`wget -qO- http://127.0.0.1:8080/health`) only works after the service has completed its retry loop and its own HTTP server is listening on port 8080.

- The `grid-ops-console` Vite build bakes `VITE_GATEWAY_URL`, `VITE_IDENTITY_URL`, and `VITE_CONSOLE_ORIGIN` at build time via compose `build.args`. The SPA will warn at build if these are missing — they are always set in compose.

- Browser login to Identity goes through the standard OIDC flow. The console’s redirect is `http://localhost:5107/callback` (configured via `ConsoleClient__Origin`). The gateway accepts tokens from both `http://identity` (M2M) and `http://localhost:5105` (browser) as issuers.

- Identity uses an **in-memory user store** by default (Development-gated; non-Dev needs a real store with user secrets committed to `src/Identity/keys/`). Demo users (`DispatcherDemo!1`, `IdentityAdmin!1`, etc.) are seeded only in Development. For Staging/Production, configure a real user store via `IdentitySessions:Store=Postgres` or replace the demo store entirely.

- The `billing` service has baked Stripe defaults pointing at `http://localhost:5102/checkout/success` and `http://localhost:5102/checkout/cancelled` — acceptable for single-host compose, but override `Stripe__SuccessUrl`/`Stripe__CancelUrl` in `.env` for production.

## Troubleshooting

| Symptom | Likely Cause | Fix |
|---|---|---|
| `grid-ops-console` won't load | Vite ARGs not reaching build | Verify compose `build.args` are set; check `docker compose config` output |
| Gateway 401 on browser login | Token `iss` not in `ValidIssuers` | Ensure `services__identity__https__0=http://localhost:5105` on the affected services |
| `notification-service` healthcheck times out | Service still starting up | Wait for container to stabilize; the retry loop (12 attempts, exponential backoff) may take ~30s |
| Kafka UI can't connect | Profile not enabled | Run with `--profile kafka-ui` |
| Memory pressure / OOM | Too many services on 16 GB host | Use `--profile simulator` to drop the meter-simulator, or run core services only |

## File Summary

| File | Purpose |
|---|---|
| `docker-compose.yml` | Full stack definition (13 services, 2 volumes, 1 network) |
| `.env.example` | Placeholder env keys (no real secrets) |
| `.dockerignore` | Root-level, governs all Docker builds |
| `src/*/Dockerfile` | Service images (all use repo-root build context) |
| `infra/postgres/init/01-databases.sql` | Initial database creation (3 databases) |
| `DEPLOYMENT_README.md` | This file |