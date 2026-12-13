import { describe, it, expect, beforeEach, afterEach } from "vitest";
import { loadConfig } from "./config.js";

const ENV_KEYS = [
  "ConnectionStrings__kafka",
  "services__schema-registry__http__0",
  "services__account-customer__http__0",
  "Webhook__AllowedHosts",
  "Webhook__SigningSecret"
];

function setAllEnv() {
  process.env["ConnectionStrings__kafka"] = "broker1:9092,broker2:9092";
  process.env["services__schema-registry__http__0"] = "http://schema-registry";
  process.env["services__account-customer__http__0"] = "http://account-customer";
  process.env["Webhook__AllowedHosts"] = "localhost;host.docker.internal";
  process.env["Webhook__SigningSecret"] = "test-signing-secret";
}

describe("loadConfig", () => {
  const originalValues: Record<string, string | undefined> = {};

  beforeEach(() => {
    for (const key of ENV_KEYS) {
      originalValues[key] = process.env[key];
      delete process.env[key];
    }
  });

  afterEach(() => {
    for (const key of ENV_KEYS) {
      if (originalValues[key] === undefined) {
        delete process.env[key];
      } else {
        process.env[key] = originalValues[key];
      }
    }
  });

  it("reads and splits kafka brokers, schema registry URL, account-customer base URL, and webhook policy", () => {
    setAllEnv();

    const config = loadConfig();

    expect(config).toEqual({
      kafkaBrokers: ["broker1:9092", "broker2:9092"],
      schemaRegistryUrl: "http://schema-registry",
      accountCustomerBaseUrl: "http://account-customer",
      // Semicolon-split, matching how the AppHost parameter is written: a comma would collide with
      // nothing here, but the AppHost already uses ';' for multi-value params.
      webhookAllowedHosts: ["localhost", "host.docker.internal"],
      webhookSigningSecret: "test-signing-secret"
    });
  });

  it.each(ENV_KEYS)("throws naming the missing environment variable (%s)", (missingKey) => {
    setAllEnv();
    delete process.env[missingKey];

    expect(() => loadConfig()).toThrow(`Missing required environment variable: ${missingKey}`);
  });

  it("throws when a required environment variable is empty string", () => {
    setAllEnv();
    process.env["services__schema-registry__http__0"] = "";

    expect(() => loadConfig()).toThrow("Missing required environment variable: services__schema-registry__http__0");
  });

  it("refuses an empty signing secret", () => {
    setAllEnv();
    process.env["Webhook__SigningSecret"] = "";

    expect(() => loadConfig()).toThrow("Missing required environment variable: Webhook__SigningSecret");
  });
});
