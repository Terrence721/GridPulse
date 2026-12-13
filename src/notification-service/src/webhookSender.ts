import { assertSafeWebhookUrl, signWebhookPayload } from "./urlGuard.js";

export interface InvoiceGeneratedNotification {
  invoiceId: string;
  accountId: string;
  amountDue: number;
  dueDate: string;
}

/**
 * Delivery policy knobs. Defaults are the production policy; tests pass their own so a retry
 * backoff can be advanced with fake timers instead of actually slept.
 */
export interface WebhookDeliveryOptions {
  /** Hosts the URL may target — see `urlGuard.ts` and `Webhook__AllowedHosts`. */
  allowedHosts: readonly string[];
  /** HMAC key for `x-gridpulse-signature`. */
  signingSecret: string;
  /** Per-attempt deadline. A hung receiver must not hold the consumer's message forever. */
  timeoutMs?: number;
  /** Total attempts including the first. */
  maxAttempts?: number;
  /** Base for the exponential backoff between attempts. */
  backoffMs?: number;
}

const DEFAULT_TIMEOUT_MS = 5_000;
const DEFAULT_MAX_ATTEMPTS = 3;
const DEFAULT_BACKOFF_MS = 500;

// A 4xx means the receiver understood the request and rejected it — replaying it is pointless and
// only delays the DLQ copy. 5xx/408/429 are the receiver saying "later", which is what a retry is
// for. Network-level failures (connection refused, DNS, the abort below) are retried too: they are
// the transient case the loop exists for.
const RETRYABLE_STATUS = new Set([408, 429, 500, 502, 503, 504]);

export async function sendInvoiceNotification(
  webhookUrl: string,
  notification: InvoiceGeneratedNotification,
  options: WebhookDeliveryOptions
): Promise<void> {
  // Checked before the first attempt and not re-checked per attempt, because the URL never
  // changes between attempts — and checked before signing, so a rejected URL never produces a
  // signature that could be replayed against somewhere else.
  const safeUrl = assertSafeWebhookUrl(webhookUrl, options.allowedHosts);

  // Signed over this exact string, which is also the body sent: signing a re-serialization would
  // not match the bytes the receiver verifies.
  const body = JSON.stringify(notification);
  const signatureHeaders = signWebhookPayload(body, options.signingSecret);

  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const maxAttempts = options.maxAttempts ?? DEFAULT_MAX_ATTEMPTS;
  const backoffMs = options.backoffMs ?? DEFAULT_BACKOFF_MS;

  let lastError: unknown;

  for (let attempt = 1; attempt <= maxAttempts; attempt++) {
    try {
      // A fresh signal per attempt: an AbortSignal cannot be reused once it has fired, and the
      // deadline belongs to the attempt, not to the whole delivery.
      const response = await fetch(safeUrl, {
        method: "POST",
        headers: { "Content-Type": "application/json", ...signatureHeaders },
        body,
        signal: AbortSignal.timeout(timeoutMs)
      });

      if (response.ok) {
        return;
      }

      if (!RETRYABLE_STATUS.has(response.status) || attempt === maxAttempts) {
        throw new Error(`Webhook POST to '${safeUrl}' returned ${response.status}`);
      }
      lastError = new Error(`Webhook POST to '${safeUrl}' returned ${response.status}`);
    } catch (error) {
      // An abort/fetch failure is already an error the loop can retry; anything else thrown
      // above (the non-retryable status) must not be swallowed and retried.
      if (!isRetryableFetchError(error) || attempt === maxAttempts) {
        throw error;
      }
      lastError = error;
    }

    await sleep(backoffMs * 2 ** (attempt - 1));
  }

  // Unreachable in practice: every path that does not return either throws or breaks out of the
  // loop. Kept so the function cannot resolve successfully without a 2xx.
  throw lastError instanceof Error
    ? lastError
    : new Error(`Webhook POST to '${safeUrl}' failed after ${maxAttempts} attempts`);
}

function isRetryableFetchError(error: unknown): boolean {
  // AbortSignal.timeout rejects with a DOMException named TimeoutError; undici network failures
  // arrive as TypeError. Both are "the request never got an answer", which is retryable.
  if (error instanceof Error) {
    return error.name === "TimeoutError" || error.name === "AbortError" || error instanceof TypeError;
  }
  return false;
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}