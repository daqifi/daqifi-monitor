using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Daqifi.Monitor.Boards;

/// <summary>The key that a board and this monitor share. It has to be readable, because both sides calculate with it.</summary>
public sealed record BoardKey(string Key)
{
    public static BoardKey Create() => new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
}

/// <summary>
/// Where a board comes in that connects by itself (docs/DIAL_OUT.md of the firmware). Both sides prove that they
/// have the key, and then the connection carries the same commands as one that the monitor opened.
/// </summary>
public sealed partial class BoardDoor(BoardKey key) : IDisposable
{
    /// <summary>In place of a network address: the board that came in here.</summary>
    public const string Host = "calls-in";

    public const string Protocol = "daqifi-scpi";

    private const string Greeting = "DAQIFI-LINK 1";
    private const int MaxLine = 200;

    private readonly byte[] _key = Convert.FromHexString(key.Key);
    private readonly Lock _lock = new();
    private Link? _link;

    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The serial number of the board that is connected now.</summary>
    public string? Serial
    {
        get
        {
            lock (_lock)
            {
                return _link?.Serial;
            }
        }
    }

    /// <summary>What one side sends to show that it has the key.</summary>
    public static string Proof(byte[] key, string side, string serial, string serverNonce, string boardNonce) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{Greeting} {side} {serial} {serverNonce} {boardNonce}")));

    /// <summary>Checks who is there, and keeps the connection until it ends. The task ends with it.</summary>
    public async Task ReceiveAsync(Stream stream, CancellationToken ct)
    {
        if (await LogInAsync(stream, ct) is not { } serial)
        {
            return;
        }

        var link = new Link(stream, serial);
        lock (_lock)
        {
            // The board has one connection, so the one before is dead, even if nobody has noticed.
            _link?.End();
            _link = link;
        }

        try
        {
            await link.Ended.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // The program ends, or the board is gone.
        }

        Forget(link);
    }

    /// <summary>The connection of the board, for one session. A session that broke off ends it, and the board comes again.</summary>
    public (Stream Stream, Action<bool> GiveBack) Take()
    {
        lock (_lock)
        {
            var link = _link ?? throw new BoardUnreachableException("The board has not connected to this server yet.");
            return (link.Stream, isClean =>
            {
                if (!isClean)
                {
                    Forget(link);
                }
            });
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _link?.End();
            _link = null;
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        // Byte by byte, because what follows the line belongs to the first session.
        var line = new StringBuilder();
        var one = new byte[1];
        while (line.Length < MaxLine && await stream.ReadAsync(one, ct) == 1)
        {
            if (one[0] == (byte)'\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)one[0]);
        }

        return null;
    }

    private async Task<string?> LogInAsync(Stream stream, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LoginTimeout);
        try
        {
            var serverNonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{Greeting} {serverNonce}\r\n"), limit.Token);
            if (await ReadLineAsync(stream, limit.Token) is not { } line || Answer().Match(line) is not { Success: true } answer)
            {
                return null;
            }

            var (serial, boardNonce) = (answer.Groups[1].Value, answer.Groups[2].Value);
            var expected = Proof(_key, "board", serial, serverNonce, boardNonce);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(answer.Groups[3].Value)))
            {
                return null;
            }

            var proof = Proof(_key, "server", serial, serverNonce, boardNonce);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"OK {proof}\r\n"), limit.Token);
            return serial;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private void Forget(Link link)
    {
        link.End();
        lock (_lock)
        {
            if (_link == link)
            {
                _link = null;
            }
        }
    }

    [GeneratedRegex(@"^([0-9]{1,20}) ([0-9a-f]{32}) ([0-9a-f]{64})\z")]
    private static partial Regex Answer();

    private sealed class Link(Stream stream, string serial)
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Stream Stream { get; } = stream;

        public string Serial { get; } = serial;

        public Task Ended => _ended.Task;

        public void End() => _ended.TrySetResult();
    }
}
