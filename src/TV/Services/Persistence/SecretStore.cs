using System.Security.Cryptography;
using System.Text;

namespace TV.Services.Persistence;

public static class SecretStore
{
    public static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    public static string Unprotect(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException ex)
        {
            Diagnostics.Log($"DPAPI 解密失败: 0x{ex.HResult:X8}");
            return string.Empty;
        }
        catch (FormatException) { return string.Empty; }
    }
}
