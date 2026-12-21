# Local e2e development notes

## Running Playwright tests locally

The unified AppHost must be running first. Launch it from the repo root:

```powershell
cd C:\Users\Terre\source\repos\GridPulse
Set-Location C:\Users\Terre\source\repos\GridPulse
& .\scripts\start-apphost-background.ps1
```

Then run the suite with the console URL override:

```powershell
cd C:\Users\Terre\source\repos\GridPulse\e2e
E2E_CONSOLE_URL=http://localhost:5107 yarn playwright test --list   # list tests
E2E_CONSOLE_URL=http://localhost:5107 yarn playwright test       # run headless
```

**Why the override?** The default `baseURL` in `playwright.config.ts` is `http://ops.localhost:5107`, but `ops.localhost` does not resolve from Node locally (no `/etc/hosts` entry). CI uses this env var and passes; local runs need it unless you add hosts entries.

### Optional: Add hosts entries for `ops.localhost`/`billing.localhost`

If you want the default `baseURL` to work without the env var, add these two lines to `C:\Windows\System32\drivers\etc\hosts` (requires **Administrator** privileges):

```
127.0.0.1 ops.localhost
127.0.0.1 billing.localhost
```

After adding, the suite can be run simply as:

```powershell
cd C:\Users\Terre\source\repos\GridPulse\e2e
yarn playwright test
```

**Note:** The hosts file change is per-developer and does not affect CI or production. The `E2E_CONSOLE_URL` env var is the portable approach.

## Memory note

Local e2e runs are memory-limited. The 16 GB host WSL VM can OOM during warmup health checks. CI is the authoritative green signal — if a local run flakes, re-run or fall back to CI.

## What's just been committed (on main)

These 5 files were just committed with the message:
`feat: AppHost capping, MeterSimulator guard, M2M token cache bounds`

- `scripts/start-apphost-background.ps1` — kafka-ui capped at `--cpus=0.5 --memory=768m`
- `src/AppHost/AppHost.cs` — same kafka-ui memory cap
- `src/MeterSimulator/MeterReadingGenerator.cs` — `MaxTrackedMeters=10_000` FIFO guard
- `src/MeterSimulator/Program.cs` — Kafka producer serializer refactor
- `src/ServiceDefaults/M2MClientCredentialsHandler.cs` — `MaxCachedTokens=100` static cache with lock

These guards prevent the most common unbounded-growth failure modes but do not make the app fully "production-ready" by themselves. See the production readiness assessment for remaining items.
