using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class SecureStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WireNordAutomation.Auth.v1");
    private readonly FileLogger _logger;
    private readonly string _filePath;

    public SecureStore(FileLogger logger, string? appRootPath = null)
    {
        _logger = logger;
        var directory = AppDataPaths.ResolveAppRoot(appRootPath);
        _filePath = Path.Combine(directory, "auth.sec");
    }

    public AuthSecret? Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            var encrypted = File.ReadAllBytes(_filePath);
            var plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<AuthSecret>(json);
        }
        catch (Exception ex)
        {
            _logger.Error($"Secure store load failed: {ex}");
            return null;
        }
    }

    public void Save(AuthSecret secret)
    {
        try
        {
            var json = JsonSerializer.Serialize(secret);
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_filePath, encrypted);
        }
        catch (Exception ex)
        {
            _logger.Error($"Secure store save failed: {ex}");
        }
    }
}
