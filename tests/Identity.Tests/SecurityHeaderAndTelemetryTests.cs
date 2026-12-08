using System.Diagnostics.Metrics;
using System.Net;
using GridPulse.Identity.Pages;
using Xunit;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Covers the two page-independent helpers in src/Identity/Pages that no other test file touches:
/// SecurityHeadersAttribute (the five headers it appends to every PageResult) and the static
/// Telemetry.Metrics counters (tag names, tag value types, and the null-scope guards).
///
/// The telemetry tests attach a MeterListener to the process-wide counters that Telemetry creates
/// statically. A late listener only sees measurements made after it starts, and only for instruments
/// it explicitly enables, so every test wires InstrumentPublished -> EnableMeasurementEvents before
/// Start(). Test classes run in parallel in xunit v3, so each test filters on a client id no other
/// test uses and counts only its own measurements.
/// </summary>
public sealed class SecurityHeaderAndTelemetryTests
{
    private const string Csp =
        "default-src 'self'; object-src 'none'; frame-ancestors 'none'; sandbox allow-forms allow-same-origin allow-scripts; base-uri 'self';";

    [Fact]
    public async Task ErrorPage_RenderedAnonymously_CarriesAllFiveSecurityHeaders()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Pages/Home/Error is [AllowAnonymous] and carries [SecurityHeaders], so the headers land on
        // its 200 PageResult. With no errorId the page still renders - it just shows the generic body.
        using var response = await client.GetAsync("/home/error", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.True(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Content-Type-Options"));
        Assert.Equal("nosniff", IdentityWebApplicationFactory.Http.Header(response, "X-Content-Type-Options"));

        Assert.True(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Frame-Options"));
        Assert.Equal("DENY", IdentityWebApplicationFactory.Http.Header(response, "X-Frame-Options"));

        Assert.Equal(Csp, IdentityWebApplicationFactory.Http.Header(response, "Content-Security-Policy"));
        Assert.Equal(Csp, IdentityWebApplicationFactory.Http.Header(response, "X-Content-Security-Policy"));
        Assert.Equal("no-referrer", IdentityWebApplicationFactory.Http.Header(response, "Referrer-Policy"));
    }

    [Fact]
    public async Task RedirectPage_IsNotAPageResult_SoNoSecurityHeadersAreAppended()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // /Redirect/Index returns a ContentResult (meta-refresh), not a PageResult, so the filter
        // deliberately leaves it header-free. Asserting the absence pins that branch.
        using var response = await client.GetAsync(
            IdentityWebApplicationFactory.Http.Absolute("/Redirect/Index?redirectUri=/"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Content-Type-Options"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Frame-Options"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Content-Security-Policy"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Referrer-Policy"));
    }

    [Fact]
    public void ConsentGranted_AddsOneMeasurementPerScope_WithGrantedTagValues()
    {
        const string clientId = "telemetry-test-consent-granted";
        var scopes = new[] { "openid", "grid-ops-api" };

        using var listener = NewListener(Telemetry.Metrics.Counters.Consent, out var measurements);

        // The counters are statics on Telemetry; touching them here publishes the instrument, which
        // InstrumentPublished has already enabled because it fires for existing instruments at Start().
        Telemetry.Metrics.ConsentGranted(clientId, scopes, remember: true);

        var own = measurements.Where(m => ClientOf(m.Tags) == clientId).ToList();

        // One Add per scope - this is the documented "expand the scopes" behaviour.
        Assert.Equal(scopes.Length, own.Count);
        Assert.All(own, m => Assert.Equal(1L, m.Value));

        Assert.Equal(
            scopes.OrderBy(s => s, StringComparer.Ordinal),
            own.Select(ScopeOf).OrderBy(s => s, StringComparer.Ordinal));
        Assert.All(own, m => Assert.Equal("granted", TagOf(m.Tags, Telemetry.Metrics.Tags.Consent)));

        // The remember tag is a boxed bool, not a number - reading it as a long would throw.
        Assert.All(own, m => Assert.True(TagOf(m.Tags, Telemetry.Metrics.Tags.Remember) is true));
    }

    [Fact]
    public void ConsentDenied_AddsOneMeasurementPerScope_WithDeniedTagValue()
    {
        const string clientId = "telemetry-test-consent-denied";
        var scopes = new[] { "profile", "roles" };

        using var listener = NewListener(Telemetry.Metrics.Counters.Consent, out var measurements);

        Telemetry.Metrics.ConsentDenied(clientId, scopes);

        var own = measurements.Where(m => ClientOf(m.Tags) == clientId).ToList();

        Assert.Equal(scopes.Length, own.Count);
        Assert.All(own, m => Assert.Equal("denied", TagOf(m.Tags, Telemetry.Metrics.Tags.Consent)));
        Assert.All(own, m => Assert.Null(TagOf(m.Tags, Telemetry.Metrics.Tags.Remember)));
        Assert.Equal(
            new[] { "profile", "roles" },
            own.Select(ScopeOf).OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void GrantsRevoked_WithNullClientId_StillEmitsOneMeasurementWithTheClientTagPresent()
    {
        using var listener = NewListener(Telemetry.Metrics.Counters.GrantsRevoked, out var measurements);

        Telemetry.Metrics.GrantsRevoked(clientId: null);

        // Revoking every grant carries no client id, so the tag key is present but its value is null.
        Assert.Contains(measurements, m => m.Tags.Any(t => t.Key == Telemetry.Metrics.Tags.Client));
    }

    [Fact]
    public void UserLoginAndUserLogout_IncrementTheirOwnCountersWithTheIdpTag()
    {
        const string clientId = "telemetry-test-login-logout";

        using var listener = NewListener(
            new[] { Telemetry.Metrics.Counters.UserLogin, Telemetry.Metrics.Counters.UserLogout },
            out var measurements);

        Telemetry.Metrics.UserLogin(clientId, idp: "local");
        Telemetry.Metrics.UserLogout(idp: "local");

        var logins = measurements
            .Where(m => m.Instrument.Name == Telemetry.Metrics.Counters.UserLogin && ClientOf(m.Tags) == clientId)
            .ToList();
        var logouts = measurements
            .Where(m => m.Instrument.Name == Telemetry.Metrics.Counters.UserLogout)
            .ToList();

        Assert.Single(logins);
        Assert.Equal("local", TagOf(logins[0].Tags, Telemetry.Metrics.Tags.Idp));
        Assert.Equal("local", TagOf(logouts[^1].Tags, Telemetry.Metrics.Tags.Idp));
    }

    [Fact]
    public void UserLoginFailure_UsesTheLoginCounter_AndAddsTheErrorTag()
    {
        const string clientId = "telemetry-test-login-failure";

        using var listener = NewListener(Telemetry.Metrics.Counters.UserLogin, out var measurements);

        Telemetry.Metrics.UserLoginFailure(clientId, idp: "local", error: "invalid_credentials");

        var own = measurements.Where(m => ClientOf(m.Tags) == clientId).ToList();

        Assert.Single(own);
        Assert.Equal("invalid_credentials", TagOf(own[0].Tags, Telemetry.Metrics.Tags.Error));
        Assert.Equal("local", TagOf(own[0].Tags, Telemetry.Metrics.Tags.Idp));
    }

    [Fact]
    public void ConsentGranted_WithNullScopes_ThrowsArgumentNullExceptionBeforeRecording()
    {
        using var listener = NewListener(Telemetry.Metrics.Counters.Consent, out var measurements);

        IEnumerable<string>? scopes = null;
        var ex = Record.Exception(() => Telemetry.Metrics.ConsentGranted("telemetry-test-null-scopes", scopes!, remember: false));

        Assert.IsType<ArgumentNullException>(ex);
        Assert.DoesNotContain(measurements, m => m.Tags.Any(t => t.Key == Telemetry.Metrics.Tags.Client && t.Value?.ToString() == "telemetry-test-null-scopes"));
    }

    [Fact]
    public void ConsentDenied_WithNullScopes_ThrowsArgumentNullExceptionBeforeRecording()
    {
        using var listener = NewListener(Telemetry.Metrics.Counters.Consent, out var measurements);

        IEnumerable<string>? scopes = null;
        var ex = Record.Exception(() => Telemetry.Metrics.ConsentDenied("telemetry-test-null-scopes-denied", scopes!));

        Assert.IsType<ArgumentNullException>(ex);
        Assert.DoesNotContain(measurements, m => m.Tags.Any(t => t.Key == Telemetry.Metrics.Tags.Client && t.Value?.ToString() == "telemetry-test-null-scopes-denied"));
    }

    private sealed record Measurement(Instrument Instrument, long Value, KeyValuePair<string, object?>[] Tags);

    /// <summary>
    /// Attaches a listener to the identity host's own meter and enables every instrument named in
    /// <paramref name="instrumentNames"/>. Without the EnableMeasurementEvents call the callback is
    /// never invoked, which is the trap this helper exists to avoid.
    /// </summary>
    private static MeterListener NewListener(string instrumentName, out List<Measurement> measurements) =>
        NewListener(new[] { instrumentName }, out measurements);

    private static MeterListener NewListener(IEnumerable<string> instrumentNames, out List<Measurement> measurements)
    {
        var names = instrumentNames.ToArray();
        var seen = new List<Measurement>();
        measurements = seen;

        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == Telemetry.ServiceName &&
                    names.Contains(instrument.Name, StringComparer.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            seen.Add(new Measurement(instrument, value, tags.ToArray()));
        });

        listener.Start();
        return listener;
    }

    private static object? TagOf(KeyValuePair<string, object?>[] tags, string key) =>
        tags.FirstOrDefault(t => t.Key == key).Value;

    private static string? ClientOf(KeyValuePair<string, object?>[] tags) =>
        TagOf(tags, Telemetry.Metrics.Tags.Client)?.ToString();

    private static string? ScopeOf(Measurement m) =>
        TagOf(m.Tags, Telemetry.Metrics.Tags.Scope)?.ToString();
}
