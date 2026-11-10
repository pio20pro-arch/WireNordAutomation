namespace WireNordAutomation.Models;

public sealed class AuthSecret
{
    public string AccessToken { get; set; } = string.Empty;
    public string NordLynxPrivateKey { get; set; } = string.Empty;
}
