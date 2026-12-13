import { describe, it, expect, vi, beforeEach } from "vitest";
import type { Config } from "./config.js";

const { mockLoadConfig, mockRunNotificationConsumer } = vi.hoisted(() => ({
  mockLoadConfig: vi.fn(),
  mockRunNotificationConsumer: vi.fn()
}));

vi.mock("./config.js", () => ({
  loadConfig: mockLoadConfig
}));

vi.mock("./notificationConsumer.js", () => ({
  runNotificationConsumer: mockRunNotificationConsumer
}));

// index.ts only auto-starts when it is the actual entrypoint (`tsx src/index.ts`);
// when vitest imports it as a module the guard is false, so importing it runs no
// startup work — the tests drive startNotificationService() directly.
import { startNotificationService } from "./index.js";

describe("index entrypoint", () => {
  const config: Config = {
    kafkaBrokers: ["localhost:9092"],
    schemaRegistryUrl: "http://localhost:8081",
    accountCustomerBaseUrl: "http://account-customer",
    webhookAllowedHosts: ["localhost", "127.0.0.1", "host.docker.internal"],
    webhookSigningSecret: "test-signing-secret"
  };

  const exitSpy = vi.spyOn(process, "exit").mockImplementation((() => undefined) as never);
  const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});

  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("loads config and starts the notification consumer", async () => {
    mockLoadConfig.mockReturnValueOnce(config);
    mockRunNotificationConsumer.mockResolvedValueOnce(undefined);

    await startNotificationService();

    expect(mockLoadConfig).toHaveBeenCalledTimes(1);
    expect(mockRunNotificationConsumer).toHaveBeenCalledWith(config);
    expect(errorSpy).not.toHaveBeenCalled();
    expect(exitSpy).not.toHaveBeenCalled();
  });

  it("retries loadConfig failures, then logs and exits with code 1", async () => {
    vi.useFakeTimers();
    try {
      const startupError = new Error("missing env");
      mockLoadConfig.mockImplementation(() => {
        throw startupError;
      });

      const promise = startNotificationService();
      // Backoffs are 5s*2^n for n=1..11 → total 5s*(2^12−2) = 20,470s of fake
      // time; advancing a little past it (2^12 terms) guarantees the 12th
      // attempt fires within the single call, which cascades all 11 sleeps.
      await vi.advanceTimersByTimeAsync(5 * 2 ** 12 * 1000);
      await promise;

      expect(mockLoadConfig).toHaveBeenCalledTimes(12);
      expect(mockRunNotificationConsumer).not.toHaveBeenCalled();
      expect(errorSpy).toHaveBeenCalledWith("Notification Service failed to start after retries:", startupError);
      expect(exitSpy).toHaveBeenCalledWith(1);
    } finally {
      vi.useRealTimers();
    }
  }, 60_000);

  it("retries consumer failures, then logs and exits with code 1", async () => {
    vi.useFakeTimers();
    try {
      const consumerError = new Error("kafka unavailable");
      mockLoadConfig.mockImplementation(() => config);
      mockRunNotificationConsumer.mockRejectedValue(consumerError);

      const promise = startNotificationService();
      await vi.advanceTimersByTimeAsync(5 * 2 ** 12 * 1000);
      await promise;

      expect(mockLoadConfig).toHaveBeenCalledTimes(12);
      expect(mockRunNotificationConsumer).toHaveBeenCalledTimes(12);
      expect(errorSpy).toHaveBeenCalledWith("Notification Service failed to start after retries:", consumerError);
      expect(exitSpy).toHaveBeenCalledWith(1);
    } finally {
      vi.useRealTimers();
    }
  }, 60_000);
});
