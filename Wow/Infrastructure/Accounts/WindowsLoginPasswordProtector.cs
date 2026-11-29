using System.Security.Cryptography;
using System.Text;
using Wow.Core.Accounts;

namespace Wow.Infrastructure.Accounts;

internal sealed class WindowsLoginPasswordProtector : ILoginPasswordProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WOWwow.GameLogin.Password.v1");

    public string Protect(string password)
    {
        if (password.Length == 0)
            return "";
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException error)
        {
            throw new InvalidOperationException("无法加密游戏密码，请检查 Windows 用户配置。", error);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string Unprotect(string protectedPassword)
    {
        if (string.IsNullOrEmpty(protectedPassword))
            return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedPassword), Entropy,
                DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            throw new InvalidOperationException("已存密码无法在当前 Windows 用户下解密，请重新输入。", error);
        }
    }
}
