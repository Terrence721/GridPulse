using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using GridPulse.GridOperationsGateway.Contracts;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperationsGateway;

public sealed class CensusGeocoder(
    IHttpClientFactory httpClientFactory,
    IOptions<GridOperationsGatewayOptions> options,
    ILogger<CensusGeocoder> logger)
{
    public async Task<GeocodeResultDto?> GeocodeAsync(int? streetNumber, string streetName, CancellationToken cancellationToken)
    {
        var address = $"{streetNumber} {streetName}, {options.Value.City}, MI {options.Value.ZipCode}";
        var requestUri = $"locations/onelineaddress?address={Uri.EscapeDataString(address)}&benchmark=Public_AR_Current&format=json";

        var httpClient = httpClientFactory.CreateClient("census-geocoder");

        // The Census geocoder is an external dependency, so a timeout, a non-success status
        // code or an unparsable payload is reported as "no result" and the caller degrades to
        // NotFound instead of surfacing a 500. Cancellation the caller asked for is not a
        // failure to degrade from, so it is rethrown.
        try
        {
            var response = await httpClient.GetFromJsonAsync<CensusGeocodeResponse>(requestUri, cancellationToken);
            var coordinates = response?.Result?.AddressMatches?.FirstOrDefault()?.Coordinates;
            return coordinates is null ? null : new GeocodeResultDto { Latitude = coordinates.Y, Longitude = coordinates.X };
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Census geocoding timed out for {Address}.", address);
            return null;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Census geocoding failed for {Address}.", address);
            return null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Census geocoding returned an unreadable response for {Address}.", address);
            return null;
        }
    }

    private sealed record CensusGeocodeResponse([property: JsonPropertyName("result")] CensusGeocodeResult? Result);

    private sealed record CensusGeocodeResult([property: JsonPropertyName("addressMatches")] List<CensusAddressMatch>? AddressMatches);

    private sealed record CensusAddressMatch([property: JsonPropertyName("coordinates")] CensusCoordinates? Coordinates);

    private sealed record CensusCoordinates([property: JsonPropertyName("x")] double X, [property: JsonPropertyName("y")] double Y);
}
