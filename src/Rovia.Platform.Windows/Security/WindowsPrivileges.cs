using System.Security.Principal;

namespace Rovia.Platform.Windows.Security;

/// <summary>Checks the current Windows token without requesting elevation.</summary>
public static class WindowsPrivileges
{
    public static bool IsAdministrator
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
