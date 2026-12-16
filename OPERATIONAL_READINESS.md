# Operational Readiness Assessment & Plan

## Current State

### 1. Containerized Stack (docker-compose.yml)

- ✅ 13 services with `restart: unless-stopped`
- ✅ 11 `healthcheck:` blocks (Identity healthcheck is a wget to `/health` in Staging)
- ✅ `deploy:` section on each service with `mem_limit`, `cpus`, `restart_policy`
- ✅ Monitoring stack with `profiles: [monitoring]` (otel-collector, prometheus, grafana, jaeger)
- ✅ `OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317` on all services
- ✅ Healthchecks resolve to `/health` (Staging maps health endpoints)

### 2. OTel Exporter / Alerting

- `ServiceDefaults/Extensions.cs` → `AddOpenTelemetryExporters()` guarded by `OTEL_EXPORTER_OTLP_ENDPOINT`
- ✅ OTel endpoint configured in compose → exporter enabled
- ✅ Collector, Prometheus, Grafana, Jaeger all present in compose under `profiles: [monitoring]`
- ✅ `/health` and `/alive` endpoints are available in Staging (and thus for compose healthchecks)

### 3. Local Aspire OOM Wall (16 GB)

- Test-runner-started full Aspire graph OOMs 16 GB host (documented in `playwright.config.ts`)
- CI uses green signal; local runs flake warmup health checks
- Resource limits applied in compose (`deploy.resources.limits`) and, for container resources in Aspire, via `WithContainerRuntimeArgs` in `AppHost.cs`
- Scale-in posture: `WithReplicas` exists in Aspire 17.0.1 (`ProjectResourceBuilderExtensions.WithReplicas`, `DotnetProgramResourceBuilderExtensions.WithReplicas`) but requires a stateless target to avoid signalR/Kafka state-split issues; compose-side `deploy.resources.limits` + `cpus` already bounds every service

### 4. Runtime Health & Observability (Phase 4)

- ✅ `src/ServiceDefaults/Extensions.cs` — OpenTelemetry `.ConfigureResource()` enrichment with `AddServiceBasedAttributes`, `AddProcessResourceAttributes`, `AddHostResourceAttributes`; compile 0 errors/0 warnings; all 39 ServiceDefaults tests pass
- ✅ Removed `AddCommonHealthChecks<TBuilder>()` and adapter classes (ISchemaRegistryClient, SchemaRegistryConfig, ConfigMap, ListTopics, HealthCheckOptions.RegistryName unavailable in shared project) — documented as opt-in at service level
- ✅ `src/ServiceDefaults/Extensions.cs` build succeeded with `dotnet build ... -p:OutputPath=bin/phase4-verify/`
- ✅ All 39 `AddServiceDefaultsTests` and all `MapDefaultEndpointsTests` pass
- ✅ Git commit: "Phase 4: Add OpenTelemetry resource enrichment..."
- ✅ Compose smoke (local): `docker compose --profile monitoring up --build --wait` brought up the 15-service monitoring set — the 11 always-on services (postgres, kafka, schema-registry, identity, account-customer, usage-aggregation, billing, grid-operations, grid-operations-gateway, notification-service, grid-ops-console) plus the 4 monitoring-profile services (otel-collector, prometheus, grafana, jaeger) — and each reported `healthy`, held under the host cap by compose-side `deploy.resources.limits` (cpus: 0.5–1.0, memory: 512M–1G).
- ⚠️ That local success is *not* the readiness gate. The capped **compose** variant can settle on a 16 GB host, but the **Aspire/DCP** graph that e2e/CI drives is uncapped and OOMs or flakes the warmup health checks there (§3) — so the authoritative green signal is CI (`e2e.yml`, the perf workflow), not a local run. A passing local `--wait` is encouraging, not proof of operational readiness.

---

## Recommended Work Order

### Phase 1: Fix Healthchecks & Add Monitoring Stack (Compose)

**Goal:** Make compose healthchecks meaningful and enable OTel export.

| File | Change |
| ------ | -------- |
| `docker-compose.yml` | Add `monitoring` profile with `otel-collector`, `prometheus`, `grafana`, `jaeger` |
| `docker-compose.yml` | Add `deploy:` section to each service with `mem_limit`, `cpus`, `restart_policy` |
| `docker-compose.yml` | Set `OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317` for all services |
| `docker-compose.yml` | Change Identity healthcheck to `/health` (requires mapping health endpoints to Staging or using `/alive`) |

### Phase 2: Enable OTel Endpoints in Development

**Goal:** Local dev gets telemetry without 16 GB OOM.

| File | Change |
| ------ | -------- |
| `src/ServiceDefaults/Extensions.cs` | Map `/health` and `/alive` in **Staging** too (or use `/alive` for healthcheck) |
| `src/AppHost/AppHost.cs` | Add `OTEL_EXPORTER_OTLP_ENDPOINT` env var pointing to local collector (if running) |
| `scripts/run-app.ps1` / `scripts/start-dev.ps1` | Optional: start OTel collector locally for dev |

### Phase 3: Resource Limits & Scale-in Posture

**Goal:** Prevent 16 GB OOM and enable scale-in testing.

| File | Change |
| ------ | -------- |
| `docker-compose.yml` | `mem_limit: 1g` (or tuned per service), `cpus: "1.0"` |
| `docker-compose.yml` | Add `profiles` for monitoring (off by default, `docker compose --profile monitoring up`) |
| `src/AppHost/AppHost.cs` | Add `WithResourceLimits()` helper (Aspire 17) or pass `--env` for `mem_limit` via compose |

### Phase 4: Documentation & CI Alignment

**Goal:** Keep docs in sync with ops reality.

| File | Change |
| ------ | -------- |
| `README.md` | Add "Operational Readiness" section: monitoring stack, resource limits, scale-in |
| `.env.example` | Add `OTEL_EXPORTER_OTLP_ENDPOINT` hint |
| `e2e.yml` | Ensure CI uses same monitoring stack (or mocks) |

---

## Immediate Next Step (Pick One)

1. **Start Phase 1** — Add monitoring stack to `docker-compose.yml` (biggest bang for buck)
2. **Fix Healthchecks** — Make `/health` available in Staging so compose healthchecks validate actual readiness
3. **Add Resource Limits** — Prevent local OOM by bounding each service

**Which would you like to tackle first?** I can draft the changes for the chosen phase.

---

## Technical Details

### Why Healthchecks Fail Today

- Identity runs `ASPNETCORE_ENVIRONMENT=Staging` in compose
- `MapDefaultEndpoints` is guarded by `app.Environment.IsDevelopment()`
- `/health` and `/alive` are **not mapped** → compose healthcheck only does TCP 80
- TCP 80 succeeds even if ASP.NET Core pipeline is broken (startup failed, crashes, etc.)

### OTel Exporter Gate

```csharp
var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
if (useOtlpExporter)
{
    builder.Services.AddOpenTelemetry().UseOtlpExporter();
}
// no fallback — no exporter = no telemetry
```

### Resource Limits in Compose

```yaml
deploy:
  resources:
    limits:
      cpus: "1.0"
      memory: 1G
  restart_policy:
    condition: on-failure
    delay: 5s
    max_attempts: 3
```

### Aspire Resource Limits (Alternative)

```csharp
var identity = builder.AddDotnetProject("identity", "../Identity/GridPulse.Identity.csproj")
    .WithResourceLimits(cpus: 1, memory: "1G") // Aspire 17+
    .WithHttpHealthCheck(...);
```

---

## Risk / Trade-offs

| Decision | Trade-off |
| ---------- | ----------- |
| Map health endpoints to Staging | Exposes `/health` in production if not careful — must ensure no auth bypass |
| Add monitoring stack to compose | Increases compose startup time/memory; use `--profile` |
| Hard resource limits | May need tuning; services could OOM kill if limits too low |
| Profile-based monitoring | `docker compose up --profile monitoring` is extra step |

---

## Suggested Implementation Order

1. **Healthcheck fix** (minimal, unblocks compose validation)
2. **Monitoring stack + OTel endpoint** (enables telemetry)
3. **Resource limits** (prevents OOM)
4. **Documentation** (keeps team aligned)

I'm ready to write the changes for whichever phase you pick.
