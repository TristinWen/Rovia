using System.Security.AccessControl;
using System.Security.Principal;

namespace Rovia.Platform.Windows.Security;

/// <summary>Restricts temporary backend configuration to the launching user.</summary>
public static class PrivateTaskDirectory
{
    public static void Create(string path)
    {
        if (Directory.Exists(path))
            throw new IOException("Task directory already exists.");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }

        using WindowsIdentity current = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = current.User ?? throw new UnauthorizedAccessException();
        DirectorySecurity acl = new();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(acl);
    }
}
