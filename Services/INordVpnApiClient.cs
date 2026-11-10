using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public interface INordVpnApiClient : IDisposable
{
    Task<string> GetNordLynxPrivateKeyAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<ServerRecord>> GetServersAsync(CancellationToken ct);
    Task<(double Latitude, double Longitude)> GetGeoAsync(CancellationToken ct);
}
