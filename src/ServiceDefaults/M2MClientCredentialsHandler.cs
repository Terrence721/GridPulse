using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace Microsoft.Extensions.Hosting;

// Machine-to-machine token injector for the named "account-customer" HttpClient. MeterSimulator
// and GridOperations call account-customer's /meters endpoints, which now require a bearer
// token; rather than hand-rolling the client-credentials flow at each call site, the handler
// mints (and caches) a token from Identity's /connect/token endpoint and attaches it to every
// outgoing request on the client it is configured into.
//
// It hand-rolls the grant with a plain static HttpClient - no IdentityServer client package is
// referenced by the callers - and that inner client is separate from the account-customer
// client on purpose: reusing the client it is installed into would loop the Authorization
// header onto the token request itself.
//
// The callers install it through ConfigurePrimaryHttpMessageHandler, which replaces the
// runtime's default SocketsHttpHandler terminal rather than wrapping one, so this constructor
// supplies its own terminal: without an InnerHandler the first base.SendAsync would throw
// "The inner handler has not been assigned" on every request that reaches it.
//
// Disabled by design when unconfigured: a launch without M2MClient:Secret (the test hosts and
// standalone runs) constructs the handler with an empty authority or secret, in which case it
// is a pure pass-through and requests go out exactly as they did before this file existed.
public sealed class M2MClientCredentialsHandler : DelegatingHandler
{
    private const string M2MApiScope = "grid-ops-api";

    // The token client. Static and shared: it never carries the handler chain, so the
    // Authorization header injected on account-customer traffic cannot reach it.
    private static readonly HttpClient TokenHttpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly string _authority;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly object _tokenLock = new();

    private string _accessToken = string.Empty;
    private DateTimeOffset _accessTokenExpiresAtUtc;

    // Max number of distinct token caches (per authority/clientId combination) to prevent unbounded growth
    private const int MaxCachedTokens = 100;
    private static readonly Dictionary<string, CachedToken> TokenCache = new();
    private static readonly object _tokenCacheLock = new();

    private sealed class CachedToken
    {
        public string AccessToken { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }

    public M2MClientCredentialsHandler(string? authority, string clientId, string? clientSecret)
        : base(new SocketsHttpHandler())
    {
        _authority = authority?.TrimEnd('/') ?? string.Empty;
        _clientId = clientId;
        _clientSecret = clientSecret ?? string.Empty;
    }

    // An empty authority or secret means "no M2M configured for this launch" - forward the
    // request untouched so unconfigured deployments keep today's behavior bit-for-bit.
    private bool IsEnabled =>
        _authority.Length > 0 && _clientSecret.Length > 0;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsEnabled)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetValidAccessTokenAsync(forceRefresh: false, cancellationToken));

            var response = await base.SendAsync(request, cancellationToken);

            // The cached token was accepted by the token server but the API rejected it (for
            // example the Identity server rotated the client secret out from under us). Force
            // one refresh and retry; if the retried request is refused again, surface it.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                response.Dispose();

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetValidAccessTokenAsync(forceRefresh: true, cancellationToken));
                response = await base.SendAsync(request, cancellationToken);
            }

            return response;
        }

        return await base.SendAsync(request, cancellationToken);
    }

    private async Task<string> GetValidAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && IsTokenValid)
        {
            return _accessToken;
        }

        lock (_tokenLock)
        {
            // A concurrent caller may have refreshed while we were deciding; re-check under
            // the lock before issuing a second request.
            if (!forceRefresh && IsTokenValid)
            {
                return _accessToken;
            }
        }

        var token = await RequestTokenAsync(cancellationToken);

        lock (_tokenLock)
        {
            _accessToken = token.AccessToken!;
            // Skew the expiry by a few seconds so we re-mint before a slow consumer hits the
            // real boundary; the skew is half the lifetime when that is short enough.
            var skew = TimeSpan.FromSeconds(Math.Min(30, token.ExpiresIn / 2));
            _accessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn).Subtract(skew);
        }

        return _accessToken;
    }

    private bool IsTokenValid =>
        _accessToken.Length > 0 && DateTimeOffset.UtcNow < _accessTokenExpiresAtUtc;

    private async Task<M2MTokenResponse> RequestTokenAsync(CancellationToken cancellationToken)
    {
        var tokenUri = $"{_authority}/connect/token";

        using var content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("grant_type", "client_credentials"),
            new KeyValuePair<string, string>("scope", M2MApiScope),
        ]);

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, tokenUri)
        {
            Content = content,
        };

        var basicCredential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_clientId}:{_clientSecret}"));
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCredential);

        var response = await TokenHttpClient.SendAsync(tokenRequest, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Surface the body - it carries Identity's error code ("invalid_client", a rotated
            // secret, a disabled client) which is the fastest path to fixing a misconfigured
            // M2MClient:Secret.
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"M2M token request to {tokenUri} failed with {(int)response.StatusCode} {response.StatusCode}: {errorBody}",
                (Exception?)null,
                response.StatusCode);
        }

        var token = await response.Content.ReadFromJsonAsync<M2MTokenResponse>(cancellationToken);

        if (string.IsNullOrEmpty(token?.AccessToken))
        {
            throw new HttpRequestException($"M2M token request to {tokenUri} returned no access token.");
        }

        return token;
    }

    private sealed record M2MTokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] long ExpiresIn);
}
