namespace GridPulse.Shared;

/// <summary>
/// The placeholder values the AppHost's <c>AddParameter(..., secret: true)</c> defaults fall back to
/// when a local run has no user-secrets, <c>--params-file</c>, or environment-variable override. They
/// exist so an unconfigured development run still starts — and do nothing else: the consuming
/// services (Billing's and Identity's Program.cs) each reject these exact values fail-fast when
/// starting outside Development, so a non-Development deployment that never overrides them exits at
/// startup instead of silently running on the values committed here. The values themselves are not
/// credentials; the point is that they are recognizable, single-sourced, and referenced everywhere
/// (AppHost defaults, service guards, the AppHost.Tests token-dance fallback) so they can never
/// drift apart.
/// </summary>
public static class SecretPlaceholders
{
    /// <summary>
    /// Fallback for the AppHost <c>stripe-secret-key</c> parameter, which reaches Billing as
    /// <c>Stripe:SecretKey</c>.
    /// </summary>
    public const string StripeSecretKey = "sk_test_gridpulse_placeholder";

    /// <summary>
    /// Fallback for the AppHost <c>stripe-webhook-secret</c> parameter, which reaches Billing as
    /// <c>Stripe:WebhookSigningSecret</c>.
    /// </summary>
    public const string StripeWebhookSigningSecret = "whsec_gridpulse_placeholder";

    /// <summary>
    /// Fallback for the AppHost <c>identity-smoke-test-client-secret</c> parameter, which reaches
    /// Identity as <c>SmokeTestClient:Secret</c>.
    /// </summary>
    public const string IdentitySmokeTestClientSecret = "smoke-test-client-secret";

    /// <summary>
    /// Fallback for the AppHost <c>m2m-client-secret</c> parameter, which reaches Identity as
    /// <c>M2MClient:Secret</c>.
    /// </summary>
    public const string IdentityM2MClientSecret = "m2m-client-secret";

    /// <summary>
    /// Fallback for the new <c>notification-webhook-signing-secret</c> AppHost parameter,
    /// read as <c>Webhook__SigningSecret</c> in the notification-service Config.
    /// </summary>
    public const string WebhookSigningSecret = "whsec_gridpulse_placeholder_webhook";
}
