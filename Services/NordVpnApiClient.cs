using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class NordVpnApiClient : INordVpnApiClient
{
    private const string ServersUrl = "https://api.nordvpn.com/v1/servers?limit=16384&filters[servers_technologies][identifier]=wireguard_udp&fields[station]=1&fields[hostname]=1&fields[load]=1&fields[technologies.metadata]=1&fields[locations.country.name]=1&fields[locations.country.code]=1&fields[locations.country.city.name]=1&fields[locations.latitude]=1&fields[locations.longitude]=1&fields[groups.identifier]=1";
    private const string GeoUrl = "https://api.nordvpn.com/v1/helpers/ips/insights";
    private const string CredentialsUrl = "https://api.nordvpn.com/v1/users/services/credentials";

    private static readonly Dictionary<string, string> GroupAliases = new(StringComparer.Ordinal)
    {
        ["legacy_standard"] = "standard",
        ["legacy_p2p"] = "p2p",
        ["legacy_dedicated_ip"] = "dedicated",
        ["legacy_onion_over_vpn"] = "onion",
        ["legacy_double_vpn"] = "double"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly FileLogger _logger;
    private readonly HttpClient _httpClient;

    public NordVpnApiClient(FileLogger logger)
        : this(logger, CreateDefaultHttpClient())
    {
    }

    public NordVpnApiClient(FileLogger logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(25);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("WireNordAutomation/1.0");
        _httpClient.DefaultRequestVersion = HttpVersion.Version11;
        _httpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    }

    public async Task<string> GetNordLynxPrivateKeyAsync(string token, CancellationToken ct)
    {
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"token:{token}"));
        var payload = await ExecuteWithRetryAsync(
            "NordVPN credentials",
            async retryCt =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, CredentialsUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
                request.Version = HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                request.Headers.ConnectionClose = true;

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, retryCt).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(retryCt).ConfigureAwait(false);
                return await JsonSerializer.DeserializeAsync<NordCredentialsResponse>(stream, JsonOptions, retryCt).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("NordVPN credentials response was empty.");
            },
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(payload.NordLynxPrivateKey))
        {
            throw new InvalidOperationException("NordVPN did not return nordlynx_private_key.");
        }

        return payload.NordLynxPrivateKey;
    }

    public async Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken ct)
    {
        var payload = await ExecuteWithRetryAsync(
            "NordVPN servers",
            async retryCt =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ServersUrl)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                request.Headers.ConnectionClose = true;

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, retryCt).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(retryCt).ConfigureAwait(false);
                return await JsonSerializer.DeserializeAsync<List<RawServerDto>>(stream, JsonOptions, retryCt).ConfigureAwait(false) ?? [];
            },
            ct).ConfigureAwait(false);

        var unique = new Dictionary<string, ServerRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var server in payload)
        {
            if (string.IsNullOrWhiteSpace(server.Hostname) || server.Locations.Count == 0)
            {
                continue;
            }

            var publicKey = server.Technologies
                .SelectMany(technology => technology.Metadata)
                .FirstOrDefault(metadata => string.Equals(metadata.Name, "public_key", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(metadata.Value))
                ?.Value;

            if (string.IsNullOrWhiteSpace(publicKey))
            {
                continue;
            }

            var location = server.Locations[0];
            var groupAliases = server.Groups
                .Select(group => GroupAliases.TryGetValue(group.Identifier, out var alias) ? alias : null)
                .Where(alias => !string.IsNullOrWhiteSpace(alias))
                .Cast<string>()
                .Distinct(StringComparer.Ordinal)
                .OrderBy(alias => alias, StringComparer.Ordinal)
                .ToArray();

            unique[server.Hostname] = new ServerRecord
            {
                Hostname = server.Hostname,
                Station = server.Station,
                Load = server.Load,
                Country = location.Country.Name,
                CountryCode = location.Country.Code,
                City = location.Country.City.Name,
                PublicKey = publicKey,
                Latitude = location.Latitude,
                Longitude = location.Longitude,
                GroupAliases = groupAliases
            };
        }

        _logger.Info($"Fetched {unique.Count} WireGuard servers from NordVPN.");
        return unique.Values.ToArray();
    }

    public async Task<(double Latitude, double Longitude)> GetGeoAsync(CancellationToken ct)
    {
        var payload = await ExecuteWithRetryAsync(
            "NordVPN geo",
            async retryCt =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, GeoUrl)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                request.Headers.ConnectionClose = true;

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, retryCt).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(retryCt).ConfigureAwait(false);
                return await JsonSerializer.DeserializeAsync<NordGeoResponse>(stream, JsonOptions, retryCt).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("NordVPN geo response was empty.");
            },
            ct).ConfigureAwait(false);

        return (payload.Latitude, payload.Longitude);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private async Task<T> ExecuteWithRetryAsync<T>(string operationName, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        const int maxAttempts = 3;
        Exception? lastException = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ShouldRetry(ex, ct))
            {
                lastException = ex;
                if (attempt >= maxAttempts)
                {
                    break;
                }

                _logger.Info($"{operationName} attempt {attempt} failed, retrying: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
            }
        }

        throw lastException ?? new InvalidOperationException($"{operationName} failed.");
    }

    private static bool ShouldRetry(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        return ex is HttpRequestException or IOException || IsRequestTimeout(ex);
    }

    private static bool IsRequestTimeout(Exception ex)
    {
        if (ex is TimeoutException)
        {
            return true;
        }

        if (ex is TaskCanceledException taskCanceledException)
        {
            return taskCanceledException.InnerException is TimeoutException or TaskCanceledException ||
                   taskCanceledException.Message.Contains("HttpClient.Timeout", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
    }
}
