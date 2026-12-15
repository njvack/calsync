using System.Text.Json;

namespace Calsync.Core;

/// <summary>
/// One file per account, holding JSON that <paramref name="protect"/> encrypts
/// before it touches disk. The Windows app passes DPAPI (current user), the
/// counterpart of the Mac app's Keychain items.
/// </summary>
public sealed class FileTokenStore(string directory, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
    : ITokenStore
{
    private readonly Lock _lock = new();

    private string PathFor(string key) => Path.Combine(directory, $"{key}.token");

    public TokenSet? Load(string key)
    {
        lock (_lock)
        {
            var path = PathFor(key);
            if (!File.Exists(path)) return null;
            try
            {
                return JsonSerializer.Deserialize<TokenSet>(unprotect(File.ReadAllBytes(path)));
            }
            catch (Exception e) when (e is JsonException or System.Security.Cryptography.CryptographicException)
            {
                // Unreadable (for example, copied from another Windows account): sign in again.
                return null;
            }
        }
    }

    public void Save(TokenSet tokens, string key)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(directory);
            var path = PathFor(key);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, protect(JsonSerializer.SerializeToUtf8Bytes(tokens)));
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void Delete(string key)
    {
        lock (_lock) File.Delete(PathFor(key));
    }
}
