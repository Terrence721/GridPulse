using System.ComponentModel.DataAnnotations;

namespace GridPulse.Identity;

/// <summary>
/// Fixed-window budgets for the paths that actually reach IdentityServer's auth logic: the /connect/*
/// protocol endpoints, the /Account/* login and consent pages, and the /ServerSideSessions/* admin page.
/// Static files and the health endpoints are never limited. Every value is a per-client budget per
/// window, so the numbers are meant to be raised in a deployment (a gateway in front already absorbs
/// bursts) and lowered only when a client is being abusive.
/// </summary>
public sealed class IdentityRateLimitOptions
{
    public const string SectionName = "IdentityRateLimit";

    /// <summary>Length of each fixed window, in seconds.</summary>
    [Range(1, 3600)]
    public int WindowSeconds { get; set; } = 60;

    /// <summary>Requests a single client IP may send to the /connect/* surface per window.</summary>
    [Range(1, 100_000)]
    public int ConnectPerWindow { get; set; } = 120;

    /// <summary>
    /// Requests a single client IP may send to the interactive Identity pages (/Account/* and
    /// /ServerSideSessions/*) per window. Login pages cost more than a token call because a sign-in is a
    /// GET plus a POST, but it is the surface a password spray attempt aims at.
    /// </summary>
    [Range(1, 100_000)]
    public int AuthPagesPerWindow { get; set; } = 60;

    /// <summary>
    /// Concurrent in-flight requests a single client IP may hold on a limited path. The ceiling is only a
    /// capacity guard against a client that pipelines without waiting - normal traffic never reaches it.
    /// </summary>
    [Range(1, 10_000)]
    public int MaxConcurrentPerClient { get; set; } = 32;
}
