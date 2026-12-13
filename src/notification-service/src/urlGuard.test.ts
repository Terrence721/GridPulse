import { createHmac } from "node:crypto";
import { describe, it, expect } from "vitest";
import { assertSafeWebhookUrl, signWebhookPayload } from "./urlGuard.js";

const ALLOWED = ["localhost", "127.0.0.1", "host.docker.internal"];

describe("assertSafeWebhookUrl", () => {
  it("accepts an allowlisted http URL and returns the normalized form", () => {
    expect(assertSafeWebhookUrl("http://localhost:9999/webhook", ALLOWED))
      .toBe("http://localhost:9999/webhook");
  });

  it("accepts an allowlisted https URL", () => {
    expect(assertSafeWebhookUrl("https://host.docker.internal:9443/hooks/invoice", ALLOWED))
      .toBe("https://host.docker.internal:9443/hooks/invoice");
  });

  it("compares the host case-insensitively against a list that may be spelled any way", () => {
    expect(assertSafeWebhookUrl("http://LOCALHOST:9999/webhook", ALLOWED))
      .toBe("http://localhost:9999/webhook");
    expect(assertSafeWebhookUrl("http://localhost/webhook", ["Host.Docker.Internal", "localhost"]))
      .toBe("http://localhost/webhook");
  });

  it("refuses a host that is not listed", () => {
    expect(() => assertSafeWebhookUrl("http://example.com/hook", ALLOWED))
      .toThrow(/host 'example\.com' is not in Webhook__AllowedHosts \[localhost, 127\.0\.0\.1, host\.docker\.internal\]/);
  });

  it("refuses a public hostname that only *looks* allowlisted by substring", () => {
    // The allowlist is matched as a whole host, so 'localhost.evil.test' — which a careless
    // `includes()`/prefix check would wave through — is refused.
    expect(() => assertSafeWebhookUrl("http://localhost.evil.test/hook", ALLOWED))
      .toThrow(/not in Webhook__AllowedHosts/);
  });

  it("refuses everything when the allowlist is empty (fail closed)", () => {
    expect(() => assertSafeWebhookUrl("http://localhost:9999/webhook", []))
      .toThrow(/is not in Webhook__AllowedHosts \[the allowlist is empty\]/);
  });

  it("ignores blank entries in the allowlist rather than treating '' as a match target", () => {
    expect(() => assertSafeWebhookUrl("http:///webhook", [" ", "localhost"]))
      .toThrow(/not a parseable absolute URL|is not in Webhook__AllowedHosts/);
  });

  it.each([
    ["file:///etc/passwd", "file:"],
    ["ftp://localhost:21/hook", "ftp:"],
    ["gopher://localhost:70/gopher", "gopher:"],
    // javascript:/data: would never survive fetch() anyway, but the guard is what makes that
    // explicit instead of leaving it to the transport.
    ["javascript://localhost/%0aalert(1)", "javascript:"]
  ])("refuses the scheme in %s", (rawUrl, scheme) => {
    expect(() => assertSafeWebhookUrl(rawUrl, ALLOWED))
      .toThrow(new RegExp(`scheme '${scheme.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}' is not allowed`));
  });

  it("refuses a protocol-relative and a scheme-relative string", () => {
    expect(() => assertSafeWebhookUrl("//localhost/hook", ALLOWED))
      .toThrow(/not a parseable absolute URL/);
    expect(() => assertSafeWebhookUrl("/webhook", ALLOWED))
      .toThrow(/not a parseable absolute URL/);
  });

  it("refuses the cloud metadata endpoint even when an operator put it on the allowlist", () => {
    expect(() => assertSafeWebhookUrl("http://169.254.169.254/latest/meta-data/iam/", ["169.254.169.254"]))
      .toThrow(/link-local\/metadata address and may not be allowlisted/);
  });

  it.each([
    "http://metadata.google.internal/computeMetadata/v1/",
    "http://0.0.0.0:9999/webhook",
    "http://[::1]:9999/webhook"
  ])("refuses the blocked literal in %s", (rawUrl) => {
    const host = new URL(rawUrl).hostname.toLowerCase();
    expect(() => assertSafeWebhookUrl(rawUrl, [host]))
      .toThrow(/link-local\/metadata address and may not be allowlisted/);
  });

  it("refuses embedded credentials, which would forward an unapproved authority", () => {
    expect(() => assertSafeWebhookUrl("http://admin:hunter2@localhost:9999/webhook", ALLOWED))
      .toThrow(/embedded credentials are not allowed/);
  });

  it("keeps path, query and port from a legitimate allowlisted URL", () => {
    expect(assertSafeWebhookUrl("http://localhost:9999/webhook?source=billing#x", ALLOWED))
      .toBe("http://localhost:9999/webhook?source=billing#x");
  });
});

describe("signWebhookPayload", () => {
  const secret = "test-signing-secret";

  it("produces a sha256= HMAC of the exact body, with a timestamp header", () => {
    const body = JSON.stringify({ invoiceId: "INV-1", amountDue: 42.5 });

    const headers = signWebhookPayload(body, secret, 1_700_000_000_000);

    expect(headers["x-gridpulse-signature"]).toBe(
      `sha256=${createHmac("sha256", secret).update(body).digest("hex")}`
    );
    expect(headers["x-gridpulse-timestamp"]).toBe("1700000000000");
  });

  it("produces a different signature for a different body", () => {
    const a = signWebhookPayload('{"a":1}', secret, 1);
    const b = signWebhookPayload('{"a":2}', secret, 1);

    expect(a["x-gridpulse-signature"]).not.toBe(b["x-gridpulse-signature"]);
  });

  it("produces a different signature for a different secret", () => {
    const body = '{"a":1}';

    expect(signWebhookPayload(body, "secret-one", 1)["x-gridpulse-signature"])
      .not.toBe(signWebhookPayload(body, "secret-two", 1)["x-gridpulse-signature"]);
  });

  it("defaults the timestamp to now so a receiver can reject a replay", () => {
    const before = Date.now();
    const headers = signWebhookPayload('{"a":1}', secret);
    const after = Date.now();

    expect(Number(headers["x-gridpulse-timestamp"])).toBeGreaterThanOrEqual(before);
    expect(Number(headers["x-gridpulse-timestamp"])).toBeLessThanOrEqual(after);
  });
});
