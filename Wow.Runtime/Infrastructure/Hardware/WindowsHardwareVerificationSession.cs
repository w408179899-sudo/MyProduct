using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Wow.Infrastructure.Hardware;

/// <summary>Shared same-boot identity for hardware checks saved across application restarts.</summary>
public sealed class WindowsHardwareVerificationSession(string registryPath)
{
    private readonly Lazy<string> _session = new(() => ReadOrCreate(registryPath));

    public string CurrentId => _session.Value;

    public bool IsCurrent(string? savedSessionId) => IsCurrent(savedSessionId, CurrentId);

    public static bool IsCurrent(string? savedSessionId, string? currentSessionId) =>
        Guid.TryParseExact(currentSessionId, "N", out _) &&
        string.Equals(savedSessionId, currentSessionId, StringComparison.Ordinal);

    internal static string ReadOrCreate(string registryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryPath);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var identityKey = identity.User?.Value ?? Environment.UserName;
            var mutexKey = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(registryPath.ToUpperInvariant() + "|" + identityKey)));
            using var mutex = new Mutex(false, @"Global\WOWwow.HardwareVerification." + mutexKey);
            bool held;
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) return string.Empty;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(registryPath, writable: true, RegistryOptions.Volatile);
                if (key is null) return string.Empty;
                if (key.GetValue("SessionId") is string saved && Guid.TryParseExact(saved, "N", out _))
                    return saved;
                var session = Guid.NewGuid().ToString("N");
                key.SetValue("SessionId", session, RegistryValueKind.String);
                return session;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        { return string.Empty; }
    }
}
