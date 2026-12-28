using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Daqifi.Monitor.Web;

/// <summary>Who may open the web version, and who may send data to it. It has hashes only, so a copy of the file opens nothing.</summary>
public sealed record WebSettings(string PasswordSalt, string PasswordHash, string KeyHash, string? AlertAddress)
{
    public const int MinPasswordLength = 12;

    private const int Rounds = 600_000;

    /// <summary>Makes a new key. It is only in the answer, and can't be read again later.</summary>
    public static (WebSettings Settings, string Key) Create(string password, string? alertAddress)
    {
        if (password.Length < MinPasswordLength)
        {
            throw new MonitorException($"Choose a password of at least {MinPasswordLength} characters.");
        }

        if (alertAddress is not null && !WebAddress.IsSafe(alertAddress))
        {
            throw new MonitorException("The address for alerts has to start with https://.");
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return (new WebSettings(Convert.ToBase64String(salt), Hash(password, salt), HashKey(key), alertAddress), key);
    }

    public bool IsPassword(string password) => AreEqual(Hash(password, Convert.FromBase64String(PasswordSalt)), PasswordHash);

    public bool IsKey(string key) => AreEqual(HashKey(key), KeyHash);

    private static string Hash(string password, byte[] salt) =>
        Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, Rounds, HashAlgorithmName.SHA256, 32));

    // The key is random and long, so it needs no slow hash.
    private static string HashKey(string key) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static bool AreEqual(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}

/// <summary>Where the monitor sends its data.</summary>
public sealed record WebLink(string Address, string Key);

public static class WebAddress
{
    /// <summary>A key or an alert must not cross the internet in the open.</summary>
    public static bool IsSafe(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
}

/// <summary>A small file with secrets, or hashes of them, that only the owner of the computer account can read.</summary>
public static class PrivateFile
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static T? Read<T>(string path)
        where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), _json) : null;

    public static void Write<T>(string path, T content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        // The rest of a write that a stop cut off could have other rights.
        File.Delete(path + ".new");
        using (var stream = new FileStream(path + ".new", options))
        {
            JsonSerializer.Serialize(stream, content, _json);
        }

        File.Move(path + ".new", path, overwrite: true);
    }
}
