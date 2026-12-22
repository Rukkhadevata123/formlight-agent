using System.Security.Cryptography;
using System.Text;

namespace Formlight.Agent.Models;

// The catalog decides when a profile can change. This class owns the platform-specific key representation.
internal sealed class ProviderCredentials(string directory)
{
    internal string Vault => Path.Combine(directory, "credentials");

    internal string Resolve(string path)
    {
        return Path.GetFullPath(path, directory);
    }

    internal static string Validate(string key)
    {
        return key.Length is 0 or > 4096 || key.Any(char.IsWhiteSpace)
            ? throw new InvalidDataException("请检查 API Key，不能包含空白。") : key;
    }

    internal async Task<string> ReadAsync(string id, Uri endpoint, string? file, string? protectedKey,
        CancellationToken token)
    {
        if (protectedKey is null)
            return Validate((await File.ReadAllTextAsync(Resolve(file!), token)).Trim());
        if (!OperatingSystem.IsWindows())
            throw new InvalidDataException("This provider needs the original Windows account.");
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedKey), Purpose(id, endpoint),
            DataProtectionScope.CurrentUser);
        try
        {
            return Validate(Encoding.UTF8.GetString(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal (string? File, string? ProtectedKey) Save(string id, Uri endpoint, string key, bool allowPrivateFile)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var encrypted = ProtectedData.Protect(bytes, Purpose(id, endpoint), DataProtectionScope.CurrentUser);
                return (null, Convert.ToBase64String(encrypted));
            }
            if (!allowPrivateFile)
                throw new InvalidDataException("需要明确同意以权限 0600 保存独立密钥文件。");
            var path = Path.Combine("credentials", $"{Guid.NewGuid():N}.secret");
            Directory.CreateDirectory(Vault, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var output = new FileStream(Resolve(path), new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            output.Write(bytes);
            output.Flush(true);
            return (path, null);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Purpose(string id, Uri endpoint)
    {
        return Encoding.UTF8.GetBytes($"Formlight.Agent\n{id}\n{endpoint.AbsoluteUri}");
    }
}
