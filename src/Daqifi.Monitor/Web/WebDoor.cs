using System.Security.Cryptography;

namespace Daqifi.Monitor.Web;

public enum LoginAnswer
{
    Welcome,
    Wrong,
    TooMany,
}

/// <summary>Lets the owner in. Logins are in memory, so a restart of the server ends them.</summary>
public sealed class WebDoor(WebSettings settings, TimeProvider time)
{
    public const string Cookie = "daqifi-monitor";
    public static readonly TimeSpan StaysOpen = TimeSpan.FromDays(30);

    private const int TriesPerMinute = 10;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _logins = [];
    private DateTimeOffset _minuteStart;
    private int _tries;

    public LoginAnswer LogIn(string password, out string? token)
    {
        token = null;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (now - _minuteStart >= TimeSpan.FromMinutes(1))
            {
                (_minuteStart, _tries) = (now, 0);
            }

            // Counted for all together: behind a proxy, all visitors can have the same address.
            // Before the hash, which is slow on purpose.
            if (_tries >= TriesPerMinute)
            {
                return LoginAnswer.TooMany;
            }

            _tries++;
        }

        if (!settings.IsPassword(password))
        {
            return LoginAnswer.Wrong;
        }

        token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (_lock)
        {
            var now = time.GetUtcNow();
            _tries--;
            foreach (var old in _logins.Where(l => l.Value <= now).Select(l => l.Key).ToList())
            {
                _logins.Remove(old);
            }

            _logins[token] = now + StaysOpen;
        }

        return LoginAnswer.Welcome;
    }

    public bool IsIn(string? token)
    {
        lock (_lock)
        {
            return token is not null && _logins.TryGetValue(token, out var until) && time.GetUtcNow() < until;
        }
    }

    public void LogOut(string? token)
    {
        lock (_lock)
        {
            _logins.Remove(token ?? "");
        }
    }
}
