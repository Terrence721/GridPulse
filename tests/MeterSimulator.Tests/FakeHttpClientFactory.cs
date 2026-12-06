using Microsoft.Extensions.Http;

namespace GridPulse.MeterSimulator.Tests;

// Name-keyed so a test can prove which AddHttpClient(...) entry the production code asked for:
// an unregistered name throws instead of quietly handing back a shared client. Base addresses
// mirror Program.cs, so a test asserting an absolute URI checks the URL the simulator really
// builds rather than a test-only one.
internal sealed class FakeHttpClientFactory : IHttpClientFactory
{
    public const string CensusClientName = "census-geocoder";
    public const string AccountClientName = "account-customer";

    private readonly Dictionary<string, HttpMessageHandler> _handlers;
    private readonly List<string> _requestedNames = [];

    public FakeHttpClientFactory(Dictionary<string, HttpMessageHandler> handlers)
    {
        _handlers = handlers;
    }

    public FakeHttpClientFactory(string name, HttpMessageHandler handler)
        : this(new Dictionary<string, HttpMessageHandler> { [name] = handler })
    {
    }

    public IReadOnlyList<string> RequestedNames => _requestedNames;

    public string SingleRequestedName =>
        _requestedNames.Count == 1
            ? _requestedNames[0]
            : throw new InvalidOperationException($"Expected exactly one client request, recorded {_requestedNames.Count}.");

    public HttpClient CreateClient(string name)
    {
        _requestedNames.Add(name);

        var handler = _handlers.GetValueOrDefault(name)
            ?? throw new InvalidOperationException($"No handler registered for HTTP client '{name}'.");

        return new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(name switch
            {
                CensusClientName => "https://geocoding.geo.census.gov/geocoder/",
                AccountClientName => "http://account-customer/",
                _ => "http://localhost/",
            })
        };
    }
}
