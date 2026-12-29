using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Daqifi.Monitor.Web;

/// <summary>One link to one recording. The link itself is not in it, only its hash.</summary>
public sealed record Share(string Id, string Hash, string Name, DateTimeOffset Until);

/// <summary>The links that the owner made. Who has one sees its recording, and nothing else.</summary>
public sealed class ShareDesk
{
    public const int MaxDays = 365;

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private List<Share> _shares;

    public ShareDesk(string path, TimeProvider time)
    {
        (_path, _time) = (path, time);
        try
        {
            _shares = PrivateFile.Read<List<Share>>(path) ?? [];
        }
        catch (JsonException)
        {
            // Links that nobody can check are ended.
            _shares = [];
        }
    }

    public IReadOnlyList<Share> List()
    {
        lock (_lock)
        {
            return _shares.Where(IsOpen).OrderBy(s => s.Until).ToList();
        }
    }

    /// <summary>Makes a link. Its secret is only in the answer.</summary>
    public string Open(string name, int days)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        lock (_lock)
        {
            Save([
                .. _shares.Where(IsOpen),
                new Share(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), Hash(secret), name, _time.GetUtcNow().AddDays(days)),
            ]);
        }

        return secret;
    }

    public void End(string id)
    {
        lock (_lock)
        {
            Save(_shares.Where(s => s.Id != id && IsOpen(s)).ToList());
        }
    }

    /// <summary>The name of the recording that a link opens, or null.</summary>
    public string? Find(string secret)
    {
        var hash = Encoding.ASCII.GetBytes(Hash(secret));
        return List().FirstOrDefault(s => CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(s.Hash)))?.Name;
    }

    private bool IsOpen(Share share) => _time.GetUtcNow() < share.Until;

    private void Save(List<Share> shares) => PrivateFile.Write(_path, _shares = shares);

    // The secret is random and long, so it needs no slow hash.
    private static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
