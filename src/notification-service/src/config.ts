export interface Config {
  kafkaBrokers: string[];
  schemaRegistryUrl: string;
  accountCustomerBaseUrl: string;
  /**
   * Hosts the webhook POST is allowed to target, from `Webhook__AllowedHosts` (semicolon-separated).
   * An empty list is valid and means *no* host is allowed — the consumer then refuses every
   * delivery to the DLQ rather than guessing. See `urlGuard.ts` for why an allowlist and not a
   * blocklist.
   */
  webhookAllowedHosts: string[];
  /**
   * HMAC key for the `x-gridpulse-signature` header on every webhook POST, from
   * `Webhook__SigningSecret`. Required (not optional): a receiver that cannot tell a real
   * notification from a request anyone could have forged is not a receiver worth having, and
   * making the key optional is how it ends up unset.
   */
  webhookSigningSecret: string;
}

function requireEnv(name: string): string {
  const value = process.env[name];
  if (!value) {
    throw new Error(`Missing required environment variable: ${name}`);
  }
  return value;
}

export function loadConfig(): Config {
  return {
    kafkaBrokers: requireEnv("ConnectionStrings__kafka").split(","),
    schemaRegistryUrl: requireEnv("services__schema-registry__http__0"),
    accountCustomerBaseUrl: requireEnv("services__account-customer__http__0"),
    // Deliberately required rather than defaulted to localhost: the safe list depends on where
    // the deployment is allowed to send customer webhook traffic, which only the operator knows.
    webhookAllowedHosts: requireEnv("Webhook__AllowedHosts").split(";"),
    webhookSigningSecret: requireEnv("Webhook__SigningSecret")
  };
}