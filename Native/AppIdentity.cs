using System.Runtime.InteropServices;

namespace WireNordAutomation.Native;

internal static class AppIdentity
{
    public static readonly Guid TrayIconGuid = new("8D7B0E58-EF8D-4C1E-A456-56B4F9312A64");
    private const string AppUserModelId = "WireNordAutomation.8D7B0E58-EF8D-4C1E-A456-56B4F9312A64";

    public static void ConfigureProcessIdentity()
    {
        SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);
}
