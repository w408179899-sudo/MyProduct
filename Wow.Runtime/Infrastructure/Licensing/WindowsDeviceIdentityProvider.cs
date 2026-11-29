using System.Security.Cryptography;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Wow.Core.Common;
using Wow.Core.Licensing;

namespace Wow.Infrastructure.Licensing;

public sealed class WindowsDeviceIdentityProvider(string productId = "WOWwow") : IDeviceIdentityProvider
{
    private const string MachineGuidKeyPath = @"SOFTWARE\Microsoft\Cryptography";
    private const string MachineGuidValueName = "MachineGuid";

    public OperationResult<string> GetDeviceHash()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = localMachine.OpenSubKey(MachineGuidKeyPath, writable: false);
            var machineGuid = Convert.ToString(key?.GetValue(MachineGuidValueName))?.Trim();
            if (string.IsNullOrWhiteSpace(machineGuid))
            {
                return OperationResult<string>.Fail("Windows MachineGuid is unavailable.");
            }

            var material = productId + ".Device.v1|" + machineGuid.ToUpperInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            return OperationResult<string>.Ok(Convert.ToHexString(hash).ToLowerInvariant());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return OperationResult<string>.Fail("Failed to read Windows device identity: " + ex.Message);
        }
    }
}
