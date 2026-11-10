using System.Text.Json.Serialization;

namespace WireNordAutomation.Models;

internal sealed class NordCredentialsResponse
{
    [JsonPropertyName("nordlynx_private_key")]
    public string NordLynxPrivateKey { get; set; } = string.Empty;
}

internal sealed class NordGeoResponse
{
    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }
}

internal sealed class RawServerDto
{
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("station")]
    public string Station { get; set; } = string.Empty;

    [JsonPropertyName("load")]
    public int Load { get; set; }

    [JsonPropertyName("locations")]
    public List<RawLocationDto> Locations { get; set; } = [];

    [JsonPropertyName("groups")]
    public List<RawGroupDto> Groups { get; set; } = [];

    [JsonPropertyName("technologies")]
    public List<RawTechnologyDto> Technologies { get; set; } = [];
}

internal sealed class RawLocationDto
{
    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }

    [JsonPropertyName("country")]
    public RawCountryDto Country { get; set; } = new();
}

internal sealed class RawCountryDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("city")]
    public RawCityDto City { get; set; } = new();
}

internal sealed class RawCityDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

internal sealed class RawGroupDto
{
    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = string.Empty;
}

internal sealed class RawTechnologyDto
{
    [JsonPropertyName("metadata")]
    public List<RawMetadataDto> Metadata { get; set; } = [];
}

internal sealed class RawMetadataDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}
