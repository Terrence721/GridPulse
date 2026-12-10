import { loadConfig } from "./config.js";
import { runNotificationConsumer } from "./notificationConsumer.js";

const MAX_STARTUP_RETRIES = 12; // ~1 minute total with exponential backoff

let retryCount = 0;
while (retryCount < MAX_STARTUP_RETRIES) {
    try {
        const config = loadConfig();
        await runNotificationConsumer(config);
        // runNotificationConsumer resolves only on shutdown (process.exit inside consumer),
        // so reaching here means it completed successfully (unlikely in normal flow,
        // but treat as success to avoid an infinite retry loop).
        break;
    } catch (error) {
        retryCount++;
        if (retryCount >= MAX_STARTUP_RETRIES) {
            console.error("Notification Service failed to start after retries:", error);
            process.exit(1);
        }
        const backoffMs = Math.pow(2, retryCount) * 5_000; // 5s, 10s, 20s, 40s...
        console.warn(
            `Notification Service connect attempt ${retryCount}/${MAX_STARTUP_RETRIES} failed, ` +
            `retrying in ${backoffMs}ms...`,
            error
        );
        await new Promise(resolve => setTimeout(resolve, backoffMs));
    }
}