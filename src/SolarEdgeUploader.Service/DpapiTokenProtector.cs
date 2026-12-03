using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SolarEdgeUploader.Core.SolarEdge;

namespace SolarEdgeUploader.Service;

/// <summary>
/// Encrypts the SolarEdge tokens with Windows DPAPI, machine scope, so both the account that runs <c>authorize</c>
/// and the service account can read them on this PC (and nowhere else). The install script also restricts the data
/// folder to Administrators and SYSTEM.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTokenProtector : ITokenProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SolarEdgeUploader/tokens/v1");

    public byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
    public byte[] Unprotect(byte[] protectedBytes) => ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.LocalMachine);
}
