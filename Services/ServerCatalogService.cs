using System.Text.Json;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class ServerCatalogService : IServerCatalogService
{
    public static readonly TimeSpan DefaultCacheLifetime = TimeSpan.FromHours(12);
    private const double EarthRadiusKm = 6371.0;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly INordVpnApiClient _apiClient;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly string _cacheFilePath;
    private readonly Dictionary<string, long> _pingByHostname = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pingSync = new();
    private long _pingGeneration;
    private IReadOnlyList<ServerRecord> _currentServers = Array.Empty<ServerRecord>();

    public event EventHandler? PingMeasurementsChanged;

    public long PingGeneration
    {
        get { lock (_pingSync) return _pingGeneration; }
    }

    public ServerCatalogService(INordVpnApiClient apiClient, FileLogger logger, string? appRootPath = null)
    {
        _apiClient = apiClient;
        _logger = logger;
        _cacheFilePath = AppDataPaths.ResolveServerCachePath(appRootPath);
    }

    public IReadOnlyList<ServerRecord> CurrentServers => _currentServers;

    public bool HasFreshCache(TimeSpan? maximumAge = null)
    {
        if (!File.Exists(_cacheFilePath))
        {
            return false;
        }

        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(_cacheFilePath);
        return age >= TimeSpan.Zero && age < (maximumAge ?? DefaultCacheLifetime);
    }

    public async Task<IReadOnlyList<ServerRecord>> RefreshAsync(CancellationToken ct)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClearPingMeasurements();
            var geoTask = _apiClient.GetGeoAsync(ct);
            var serversTask = _apiClient.GetServersAsync(ct);
            await Task.WhenAll(geoTask, serversTask).ConfigureAwait(false);

            var (latitude, longitude) = geoTask.Result;
            var servers = serversTask.Result
                .Select(server =>
                {
                    server.DistanceKm = ComputeDistanceKm(latitude, longitude, server.Latitude, server.Longitude);
                    return server;
                })
                .OrderBy(server => server.Load)
                .ThenBy(server => server.DistanceKm)
                .ThenBy(server => server.Hostname, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            SaveCache(servers);
            // Invalidate measurements started against the old catalog while the API was loading.
            ClearPingMeasurements();
            _currentServers = Array.Empty<ServerRecord>();
            _logger.Info($"Server refresh succeeded. Count={servers.Length}.");
            return servers;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public IReadOnlyList<string> GetCountries(ServerTypeOption serverType = ServerTypeOption.Any)
    {
        return EnumerateCache()
            .Where(server => server.MatchesServerType(serverType))
            .Select(server => server.Country)
            .Where(country => !string.IsNullOrWhiteSpace(country))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(country => country, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> GetCities(string country, ServerTypeOption serverType = ServerTypeOption.Any)
    {
        return EnumerateCache()
            .Where(server =>
                server.MatchesServerType(serverType) &&
                string.Equals(server.Country, country, StringComparison.OrdinalIgnoreCase))
            .Select(server => server.City)
            .Where(city => !string.IsNullOrWhiteSpace(city))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(city => city, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<ServerRecord> Filter(string? country, string? city, ServerTypeOption serverType = ServerTypeOption.Any)
    {
        _currentServers = Filter(EnumerateCache(), country, city, serverType)
            .Select(ApplyCachedPing)
            .ToArray();
        return _currentServers;
    }

    public (IReadOnlyList<ServerRecord> Servers, int TotalCount) Search(
        string? query,
        bool lowLoadOnly,
        int offset,
        int pageSize)
    {
        var normalizedQuery = query?.Trim() ?? string.Empty;
        offset = Math.Max(0, offset);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var page = new List<ServerRecord>(pageSize);
        var totalCount = 0;

        foreach (var server in EnumerateCache())
        {
            if (lowLoadOnly && server.Load >= 40)
            {
                continue;
            }

            if (normalizedQuery.Length > 0 &&
                !server.Hostname.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) &&
                !server.Country.Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase) &&
                !server.City.Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase) &&
                !server.Station.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (totalCount >= offset && page.Count < pageSize)
            {
                page.Add(ApplyCachedPing(server));
            }

            totalCount++;
        }

        return (page, totalCount);
    }

    public long ClearPingMeasurements()
    {
        long generation;
        lock (_pingSync)
        {
            generation = ++_pingGeneration;
            _pingByHostname.Clear();
            foreach (var server in _currentServers)
                server.PingMs = null;
        }
        PingMeasurementsChanged?.Invoke(this, EventArgs.Empty);
        return generation;
    }

    public IReadOnlyList<ServerRecord> GetPingMeasurements()
    {
        lock (_pingSync)
            return _pingByHostname.Select(pair => new ServerRecord { Hostname = pair.Key, PingMs = pair.Value }).ToArray();
    }

    public bool UpdatePingMeasurements(long generation, IEnumerable<(string Hostname, long PingMs)> measurements)
    {
        lock (_pingSync)
        {
            if (generation != _pingGeneration)
                return false;

            foreach (var measurement in measurements)
            {
                if (!string.IsNullOrWhiteSpace(measurement.Hostname))
                {
                    _pingByHostname[measurement.Hostname] = measurement.PingMs;
                }
            }
        }
        PingMeasurementsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public ServerRecord? GetBestServer(string country, string city, ServerTypeOption serverType = ServerTypeOption.Any)
    {
        return BestForLocation(EnumerateCache(), country, city, serverType);
    }

    public ServerRecord? GetByHostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return null;
        }

        var server = EnumerateCache().FirstOrDefault(candidate =>
            string.Equals(candidate.Hostname, hostname, StringComparison.OrdinalIgnoreCase));
        return server is null ? null : ApplyCachedPing(server);
    }

    public static IReadOnlyList<ServerRecord> Sort(IEnumerable<ServerRecord> servers, string sortColumn, bool ascending)
    {
        var ordered = sortColumn switch
        {
            nameof(ServerRecord.Name) => ascending
                ? servers.OrderBy(server => server.Name, StringComparer.CurrentCultureIgnoreCase)
                : servers.OrderByDescending(server => server.Name, StringComparer.CurrentCultureIgnoreCase),
            nameof(ServerRecord.Hostname) => ascending
                ? servers.OrderBy(server => server.Hostname, StringComparer.CurrentCultureIgnoreCase)
                : servers.OrderByDescending(server => server.Hostname, StringComparer.CurrentCultureIgnoreCase),
            nameof(ServerRecord.Country) => ascending
                ? servers.OrderBy(server => server.Country, StringComparer.CurrentCultureIgnoreCase)
                : servers.OrderByDescending(server => server.Country, StringComparer.CurrentCultureIgnoreCase),
            nameof(ServerRecord.City) => ascending
                ? servers.OrderBy(server => server.City, StringComparer.CurrentCultureIgnoreCase)
                : servers.OrderByDescending(server => server.City, StringComparer.CurrentCultureIgnoreCase),
            nameof(ServerRecord.DistanceKm) => ascending
                ? servers.OrderBy(server => server.DistanceKm)
                : servers.OrderByDescending(server => server.DistanceKm),
            nameof(ServerRecord.PingMs) => ascending
                ? servers.OrderBy(server => server.PingMs ?? long.MaxValue).ThenBy(server => server.Load).ThenBy(server => server.DistanceKm)
                : servers.OrderByDescending(server => server.PingMs ?? long.MinValue).ThenBy(server => server.Load).ThenBy(server => server.DistanceKm),
            nameof(ServerRecord.GroupAliasesDisplay) => ascending
                ? servers.OrderBy(server => server.GroupAliasesDisplay, StringComparer.CurrentCultureIgnoreCase)
                : servers.OrderByDescending(server => server.GroupAliasesDisplay, StringComparer.CurrentCultureIgnoreCase),
            _ => ascending
                ? servers.OrderBy(server => server.Load).ThenBy(server => server.DistanceKm)
                : servers.OrderByDescending(server => server.Load).ThenBy(server => server.DistanceKm)
        };

        return ordered.ThenBy(server => server.Hostname, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<ServerRecord> Filter(
        IEnumerable<ServerRecord> servers,
        string? country,
        string? city,
        ServerTypeOption serverType = ServerTypeOption.Any)
    {
        return servers
            .Where(server =>
                server.MatchesServerType(serverType) &&
                (string.IsNullOrWhiteSpace(country) || string.Equals(server.Country, country, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(city) || string.Equals(server.City, city, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    public static ServerRecord? BestForLocation(
        IEnumerable<ServerRecord> servers,
        string country,
        string city,
        ServerTypeOption serverType = ServerTypeOption.Any)
    {
        return Filter(servers, country, city, serverType)
            .OrderBy(server => server.Load)
            .ThenBy(server => server.DistanceKm)
            .ThenBy(server => server.Hostname, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static double ComputeDistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        var lat1 = latitude1 * Math.PI / 180.0;
        var lon1 = longitude1 * Math.PI / 180.0;
        var lat2 = latitude2 * Math.PI / 180.0;
        var lon2 = longitude2 * Math.PI / 180.0;

        var dLat = lat2 - lat1;
        var dLon = lon2 - lon1;
        var sinLat = Math.Sin(dLat / 2.0);
        var sinLon = Math.Sin(dLon / 2.0);
        var a = sinLat * sinLat + Math.Cos(lat1) * Math.Cos(lat2) * sinLon * sinLon;
        a = Math.Clamp(a, 0.0, 1.0);
        return EarthRadiusKm * 2.0 * Math.Asin(Math.Sqrt(a));
    }

    private IEnumerable<ServerRecord> EnumerateCache()
    {
        if (!File.Exists(_cacheFilePath))
        {
            yield break;
        }

        using var stream = File.OpenRead(_cacheFilePath);
        var firstByte = stream.ReadByte();
        stream.Position = 0;

        if (firstByte == '[')
        {
            foreach (var server in EnumerateLegacyJsonArray(stream))
            {
                yield return server;
            }

            yield break;
        }

        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            ServerRecord? server = null;
            try
            {
                server = JsonSerializer.Deserialize<ServerRecord>(line, JsonOptions);
            }
            catch (Exception ex)
            {
                _logger.Error($"Server cache line load failed: {ex.Message}");
            }

            if (server is not null)
            {
                yield return server;
            }
        }
    }

    private IEnumerable<ServerRecord> EnumerateLegacyJsonArray(Stream stream)
    {
        List<ServerRecord>? cached = null;
        try
        {
            cached = JsonSerializer.Deserialize<List<ServerRecord>>(stream, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.Error($"Legacy server cache load failed: {ex}");
        }

        if (cached is null)
        {
            yield break;
        }

        foreach (var server in cached)
        {
            yield return server;
        }
    }

    private void SaveCache(IReadOnlyList<ServerRecord> servers)
    {
        try
        {
            using var stream = File.Create(_cacheFilePath);
            using var writer = new StreamWriter(stream);
            foreach (var server in servers)
            {
                writer.WriteLine(JsonSerializer.Serialize(server, JsonOptions));
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Server cache save failed: {ex}");
        }
    }

    private ServerRecord ApplyCachedPing(ServerRecord server)
    {
        lock (_pingSync)
        {
            server.PingMs = _pingByHostname.TryGetValue(server.Hostname, out var pingMs)
                ? pingMs
                : null;
        }

        return server;
    }
}
