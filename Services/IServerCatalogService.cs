using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public interface IServerCatalogService
{
    IReadOnlyList<ServerRecord> CurrentServers { get; }
    Task<IReadOnlyList<ServerRecord>> RefreshAsync(CancellationToken ct);
    IReadOnlyList<string> GetCountries(ServerTypeOption serverType = ServerTypeOption.Any);
    IReadOnlyList<string> GetCities(string country, ServerTypeOption serverType = ServerTypeOption.Any);
    IReadOnlyList<ServerRecord> Filter(string? country, string? city, ServerTypeOption serverType = ServerTypeOption.Any);
    (IReadOnlyList<ServerRecord> Servers, int TotalCount) Search(
        string? query,
        bool lowLoadOnly,
        int offset,
        int pageSize);
    ServerRecord? GetBestServer(string country, string city, ServerTypeOption serverType = ServerTypeOption.Any);
    ServerRecord? GetByHostname(string? hostname);
}
