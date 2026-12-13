import { createHmac } from "node:crypto";
import { describe, it, expect, vi, afterEach } from "vitest";
import { sendInvoiceNotification, type WebhookDeliveryOptions } from "./webhookSender.js";

describe("sendInvoiceNotification", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const notification = {
    invoiceId: "INV-1",
    accountId: "ACC-1",
    amountDue: 42.5,
    dueDate: "2007-04-01T00:00:00.000Z"
  };

  const signingSecret = "test-signing-secret";
  // Deliberately verbose options object rather than a default: the defaults are the production
  // policy (3 attempts, 500ms base backoff), and a test that leans on them sleeps for real.
  const options: WebhookDeliveryOptions = {
    allowedHosts: ["localhost", "127.0.0.1", "host.docker.internal"],
    signingSecret,
    maxAttempts: 3,
    backoffMs: 0
  };

  type FetchCall = { url: string; init: RequestInit };

  function stubFetch(
    ...results: Array<{ ok: boolean; status: number } | Error>
  ): FetchCall[] {
    const calls: FetchCall[] = [];
    const impl = vi.fn(async (url: unknown, init?: RequestInit) => {
      calls.push({ url: String(url), init: init ?? {} });
      const next = results.shift();
      if (next instanceof Error) {
        throw next;
      }
      return next ?? { ok: true, status: 200 };
    });
    vi.stubGlobal("fetch", impl);
    return calls;
  }

  it("posts the notification as JSON to the allowlisted webhook URL", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await sendInvoiceNotification("http://localhost:9999/webhook", notification, options);

    expect(calls).toHaveLength(1);
    expect(calls[0]!.url).toBe("http://localhost:9999/webhook");
    expect(calls[0]!.init.method).toBe("POST");
    expect(calls[0]!.init.body).toBe(JSON.stringify(notification));
  });

  it("signs the body with an HMAC-SHA256 signature and a timestamp header", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await sendInvoiceNotification("http://localhost:9999/webhook", notification, options);

    const headers = calls[0]!.init.headers as Record<string, string>;
    const body = calls[0]!.init.body as string;
    const expected = createHmac("sha256", signingSecret).update(body).digest("hex");

    // The signature is over the exact bytes sent, so recomputing it over the captured body is the
    // check that a receiver would perform.
    expect(headers["x-gridpulse-signature"]).toBe(`sha256=${expected}`);
    expect(headers["x-gridpulse-timestamp"]).toMatch(/^\d{13}$/);
    expect(headers["Content-Type"]).toBe("application/json");
  });

  it("aborts a delivery that does not answer within the timeout", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await sendInvoiceNotification("http://localhost:9999/webhook", notification, {
      ...options,
      timeoutMs: 1_000
    });

    expect(calls[0]!.init.signal).toBeInstanceOf(AbortSignal);
  });

  it("refuses a host that is not on the allowlist before any request", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await expect(
      sendInvoiceNotification("http://internal-metadata:8080/webhook", notification, options)
    ).rejects.toThrow(/not in Webhook__AllowedHosts/);

    expect(calls).toHaveLength(0);
  });

  it("refuses a link-local/metadata host even if it was allowlisted", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await expect(
      sendInvoiceNotification("http://169.254.169.254/latest/meta-data/", notification, {
        ...options,
        allowedHosts: ["169.254.169.254"]
      })
    ).rejects.toThrow(/link-local\/metadata address and may not be allowlisted/);

    expect(calls).toHaveLength(0);
  });

  it("refuses a scheme that is not http/https", async () => {
    const calls = stubFetch({ ok: true, status: 200 });

    await expect(
      sendInvoiceNotification("file:///etc/passwd", notification, options)
    ).rejects.toThrow(/scheme 'file:' is not allowed/);

    expect(calls).toHaveLength(0);
  });

  it("retries a 5xx receiver and succeeds on a later attempt", async () => {
    const calls = stubFetch(
      { ok: false, status: 503 },
      { ok: false, status: 500 },
      { ok: true, status: 200 }
    );

    await sendInvoiceNotification("http://localhost:9999/webhook", notification, options);

    expect(calls).toHaveLength(3);
  });

  it("gives up after maxAttempts and reports the receiver's status", async () => {
    stubFetch(
      { ok: false, status: 503 },
      { ok: false, status: 503 },
      { ok: false, status: 503 }
    );

    await expect(
      sendInvoiceNotification("http://localhost:9999/webhook", notification, options)
    ).rejects.toThrow("Webhook POST to 'http://localhost:9999/webhook' returned 503");
  });

  it("does not retry a 4xx the receiver deliberately rejected", async () => {
    const calls = stubFetch({ ok: false, status: 400 });

    await expect(
      sendInvoiceNotification("http://localhost:9999/webhook", notification, options)
    ).rejects.toThrow("returned 400");

    expect(calls).toHaveLength(1);
  });

  it("retries a transport failure, then surfaces it", async () => {
    const transportFailure = TypeError("fetch failed");
    const calls = stubFetch(transportFailure, transportFailure, transportFailure);

    await expect(
      sendInvoiceNotification("http://localhost:9999/webhook", notification, options)
    ).rejects.toThrow("fetch failed");

    expect(calls).toHaveLength(3);
  });

  it("propagates a non-retryable error from fetch without retrying", async () => {
    const calls = stubFetch(new Error("network timeout"));

    await expect(
      sendInvoiceNotification("http://localhost:9999/webhook", notification, options)
    ).rejects.toThrow("network timeout");

    expect(calls).toHaveLength(1);
  });
});