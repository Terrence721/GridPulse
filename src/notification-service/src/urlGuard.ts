import { createHmac } from "node:crypto";

/**
 * SSRF guard for the one URL in this service that is not service configuration: the
 * account's `contactWebhookUrl`, read from AccountCustomer and POSTed to by
 * {@link sendInvoiceNotification}.
 *
 * The account record is seed/customer supplied and AccountCustomer stores the URL without
 * validating the destination, so before this guard a stored `http://169.254.169.254/...` — or any
 * other host reachable only from inside the service's own network — was POSTed to verbatim.
 *
 * The control is a **deny-by-default host allowlist**, not a list of forbidden names: name-based
 * checks cannot cover the ways a hostname reaches something internal (a public name that resolves
 * to 127.0.0.1, `127.0.0.1.nip.io`, a record changed between the check and the request). Matching
 * the URL's host against a set an operator explicitly listed has no such gap — anything not
 * listed is refused, and the failure is an operator-visible "not on the allowlist" rather than a
 * quiet request to the wrong place.
 *
 * Link-local and cloud-metadata literals stay refused even if listed: they are not webhook
 * endpoints on any GridPulse deployment, so a copy-paste into the allowlist should not turn into
 * a metadata-service POST.
 */

/** Only these schemes may be delivered to; `file:`, `data:`, `gopher:` and friends are rejected. */
const ALLOWED_PROTOCOLS = new Set(["http:", "https:"]);

/**
 * Refused even when allowlisted: the IPv4 cloud-metadata endpoint, Google's metadata hostname,
 * the unspecified address, and the IPv6 loopback spelling. `localhost`/`127.0.0.1` are
 * deliberately *not* here — the dev demo seed and the AppHost.Tests host listener both post to
 * them, and the allowlist is what authorizes that.
 */
const BLOCKED_HOSTS = new Set([
  "169.254.169.254",
  "metadata.google.internal",
  "0.0.0.0",
  "[::1]"
]);

/**
 * Validates a stored webhook URL and returns the normalized URL the request should actually use,
 * so the checked string and the requested string cannot differ.
 *
 * @param rawUrl       The account-supplied URL, exactly as stored.
 * @param allowedHosts Operator-supplied allowlist (`Webhook__AllowedHosts`), compared
 *                     case-insensitively. An empty list refuses everything — the fail-closed
 *                     default for a deployment that has not thought about where its webhooks go.
 * @throws Error       Naming the URL and the reason, since that message is what lands in the
 *                     DLQ log a human reads after the delivery is parked.
 */
export function assertSafeWebhookUrl(
  rawUrl: string,
  allowedHosts: readonly string[]
): string {
  let url: URL;
  try {
    url = new URL(rawUrl);
  } catch {
    throw new Error(`Rejected webhook URL '${rawUrl}': not a parseable absolute URL`);
  }

  if (!ALLOWED_PROTOCOLS.has(url.protocol)) {
    throw new Error(
      `Rejected webhook URL '${rawUrl}': scheme '${url.protocol}' is not allowed (http/https only)`
    );
  }

  // Credentials in the URL would be forwarded to whatever host is listed, and are a classic way
  // to smuggle an authority the operator never approved.
  if (url.username || url.password) {
    throw new Error(`Rejected webhook URL '${rawUrl}': embedded credentials are not allowed`);
  }

  const host = url.hostname.toLowerCase();

  if (BLOCKED_HOSTS.has(host)) {
    throw new Error(
      `Rejected webhook URL '${rawUrl}': host '${host}' is a link-local/metadata address and may not be allowlisted`
    );
  }

  const allowlist = allowedHosts.map((h) => h.trim().toLowerCase()).filter(Boolean);

  if (!allowlist.includes(host)) {
    throw new Error(
      `Rejected webhook URL '${rawUrl}': host '${host}' is not in Webhook__AllowedHosts` +
      (allowlist.length > 0 ? ` [${allowlist.join(", ")}]` : " [the allowlist is empty]")
    );
  }

  return url.toString();
}

/**
 * Signs the webhook body the way a receiving endpoint is expected to verify it: HMAC-SHA256 over
 * the exact bytes POSTed, formatted `sha256=<hex>` so a Stripe-style verifier parses it unchanged,
 * plus a timestamp header so a receiver can reject a replay of a captured request.
 *
 * The signature is computed over the same string that is sent as the body — computing it over a
 * re-serialization would mismatch on key order or spacing.
 */
export function signWebhookPayload(body: string, secret: string, timestamp = Date.now()): Record<string, string> {
  return {
    "x-gridpulse-signature": `sha256=${createHmac("sha256", secret).update(body).digest("hex")}`,
    "x-gridpulse-timestamp": String(timestamp)
  };
}