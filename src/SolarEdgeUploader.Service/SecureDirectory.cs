using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SolarEdgeUploader.Service;

/// <summary>
/// Limits the data folder (tokens, credit ledger, fetched data) to Administrators and SYSTEM and makes
/// Administrators its owner (an owner can always rewrite the ACL, so a folder pre-created by another account must
/// change hands). Done by the app as soon as the folder is used, so tokens saved by <c>authorize</c> before the service
/// is installed are covered too. The tokens are encrypted with machine-scope DPAPI, so this is what keeps other local
/// accounts out.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SecureDirectory
{
    public static void Restrict(string path)
    {
        var dir = new DirectoryInfo(path);
        dir.Create();
        var security = new DirectorySecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        dir.SetAccessControl(security);
    }
}
