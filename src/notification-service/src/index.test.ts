import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import type { Config } from "./config.js";

const mockLoadConfig = vi.fn();
const mockRunNotificationConsumer = vi.fn();

vi.mock("./config.js", () => ({
  loadConfig: mockLoadConfig
}));

vi.mock("./notificationConsumer.js", () => ({
  runNotificationConsumer: mockRunNotificationConsumer
}));

describe("index entrypoint", () => {
  const config: Config = {
    kafkaBrokers: ["localhost:9092"],
    schemaRegistryUrl: "http://localhost:8081",
    accountCustomerBaseUrl: "http://account-customer"
  };

  beforeEach(() => {
    vi.resetModules();
    vi.clearAllMocks();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("loads config and starts the notification consumer", async () => {
    const exitSpy = vi.spyOn(process, "exit").mockImplementation((() => undefined) as never);
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    mockLoadConfig.mockReturnValueOnce(config);
    mockRunNotificationConsumer.mockResolvedValueOnce(undefined);

    await import("./index.js");

    expect(mockLoadConfig).toHaveBeenCalledTimes(1);
    expect(mockRunNotificationConsumer).toHaveBeenCalledWith(config);
    expect(errorSpy).not.toHaveBeenCalled();
    expect(exitSpy).not.toHaveBeenCalled();
  });

  it("logs and exits with code 1 when loadConfig throws", async () => {
    const exitSpy = vi.spyOn(process, "exit").mockImplementation((() => undefined) as never);
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    const startupError = new Error("missing env");
    mockLoadConfig.mockImplementationOnce(() => {
      throw startupError;
    });

    await import("./index.js");

    expect(mockRunNotificationConsumer).not.toHaveBeenCalled();
    expect(errorSpy).toHaveBeenCalledWith("Notification Service failed to start:", startupError);
    expect(exitSpy).toHaveBeenCalledWith(1);
  });

  it("logs and exits with code 1 when runNotificationConsumer rejects", async () => {
    const exitSpy = vi.spyOn(process, "exit").mockImplementation((() => undefined) as never);
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    const consumerError = new Error("kafka unavailable");
    mockLoadConfig.mockReturnValueOnce(config);
    mockRunNotificationConsumer.mockRejectedValueOnce(consumerError);

    await import("./index.js");

    expect(errorSpy).toHaveBeenCalledWith("Notification Service failed to start:", consumerError);
    expect(exitSpy).toHaveBeenCalledWith(1);
  });
});
