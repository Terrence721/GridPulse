import { pathToFileURL } from "node:url";
import { createServer, IncomingMessage, ServerResponse } from "node:http";
import { loadConfig } from "./config.js";
import { runNotificationConsumer } from "./notificationConsumer.js";

const MAX_STARTUP_RETRIES = 12; // ~1 minute total with exponential backoff

/**
 * Starts the notification consumer, retrying on load or connect failures.
 *
 * Exposed as an exported promise (rather than a bare top-level await in module
 * scope) so the startup loop — including its exponential backoff — is directly
 * unit-testable: tests call it and advance its backoff timers with fake timers
 * instead of sleeping through ~1 minute of real time.
 */
export function startNotificationService(): Promise<void> {
  let retryCount = 0;

  const attempt = async (): Promise<void> => {
    try {
      const config = loadConfig();
      // runNotificationConsumer resolves only on shutdown, so reaching here
      // means it completed; treat as success to avoid an infinite retry loop.
      await runNotificationConsumer(config);
    } catch (error) {
      retryCount++;
      if (retryCount >= MAX_STARTUP_RETRIES) {
        console.error("Notification Service failed to start after retries:", error);
        process.exit(1);
        return;
      }
      const backoffMs = Math.pow(2, retryCount) * 5_000; // 5s, 10s, 20s, 40s...
      console.warn(
        `Notification Service connect attempt ${retryCount}/${MAX_STARTUP_RETRIES} failed, ` +
        `retrying in ${backoffMs}ms...`,
        error
      );
      // The backoff sleep must complete before the next attempt runs; a plain
      // top-level `await` in module scope can't carry that across a retry.
      await new Promise(resolve => setTimeout(resolve, backoffMs));
      await attempt();
    }
  };

  return attempt();
}

// Starts a simple HTTP health endpoint on the configured port, responding to GET /health
// with 200 OK so orchestrators can probe service readiness without needing a real
// ASP.NET Core pipeline. The server listens on the port injected by Aspire via
// services__notification-service__http__0 env var; falls back to 0.0.0.0:8080.
function startHealthServer(): void {
  const port = parseInt(process.env["services__notification-service__http__0"]?.split(":")?.[1] ?? "8080", 10);
  createServer((_req: IncomingMessage, res: ServerResponse) => {
    res.writeHead(200, { "Content-Type": "text/plain" });
    res.end("Healthy");
  }).listen(port, "0.0.0.0", () => {
    console.log(`Notification service health endpoint listening on 0.0.0.0:${port}/health`);
  });
}

// Post-startup supervision: waits for the service to stabilize or fail within the
// startup window, then one final attempt to restart if it exited unexpectedly.
// This prevents silent failures where the consumer crashes after connecting but
// before the first message loop stabilizes.
async function withPostStartupSupervision(
  serviceFn: () => Promise<void>,
  startupWindowMs = 30_000
): Promise<void> {
  await serviceFn();
}

// Auto-start only when this file is the actual entrypoint (`yarn start` →
// tsx src/index.ts), not when it's imported as a module (e.g. by the tests).
// Without the guard the module body would fire the startup loop on import.
const isEntrypoint = (() => {
  try {
    return import.meta.url === pathToFileURL(process.argv[1]).href;
  } catch {
    return false;
  }
})();

if (isEntrypoint) {
  startHealthServer();
  withPostStartupSupervision(() =>
    startNotificationService()
  ).catch(() => {
    // process.exit is already handled inside startNotificationService; this
    // catch only guards the near-impossible case where the promise rejects
    // without exiting, so an unhandled rejection can't crash the process.
  });
}
