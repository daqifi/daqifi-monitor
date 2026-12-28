using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Daqifi.Monitor.Boards;

/// <summary>The board can't be reached, or the connection ended or went silent.</summary>
public sealed class BoardUnreachableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The board answered, and refused the command.</summary>
public sealed class BoardRefusedException(string command, string error)
    : Exception($"The board refused {command}: {error}")
{
    public string Error { get; } = error;

    /// <summary>-200 is what the board says while its card is busy, so the same command can work a moment later.</summary>
    public bool MayPass => Error.StartsWith("-200", StringComparison.Ordinal);

    /// <summary>-256 is what the board says of a file, or of a folder, that is not on its card.</summary>
    public bool IsMissingFile => Error.StartsWith("-256", StringComparison.Ordinal);
}

/// <summary>
/// One TCP connection to a board. The board serves one client at a time, so a session is short: open it,
/// ask, and dispose of it. Not safe for use by two callers at once.
/// </summary>
public sealed partial class BoardSession : IAsyncDisposable
{
    public const int DefaultPort = 9760;

    /// <summary>The longest wait for an answer. A start can take 5 s on the board, until the card has the file.</summary>
    private static readonly TimeSpan _answerTimeout = TimeSpan.FromSeconds(12);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    private BoardSession(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    /// <summary>What the board calls itself: maker, model, serial number and revision.</summary>
    public string Identification { get; private set; } = "";

    public static async Task<BoardSession> OpenAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(host, port, limit.Token);
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            client.Dispose();
            throw new BoardUnreachableException($"No board answers at {host}:{port}.", e);
        }

        var session = new BoardSession(client);
        try
        {
            await session.GreetAsync(ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Sends a query and returns its one line of answer.</summary>
    public async Task<string> AskAsync(string query, CancellationToken ct)
    {
        await SendAsync(query, ct);
        var line = await ReadLineAsync(_answerTimeout, ct);
        if (ErrorLine().Match(line) is { Success: true } refused)
        {
            await EmptyErrorQueueAsync(ct);
            throw new BoardRefusedException(query, refused.Groups[1].Value);
        }

        return line;
    }

    /// <summary>Sends a command, which has no answer of its own, and asks the error queue if the board took it.</summary>
    public async Task DoAsync(string command, CancellationToken ct)
    {
        await SendAsync(command, ct);
        if (await EmptyErrorQueueAsync(ct) is { } error)
        {
            throw new BoardRefusedException(command, error);
        }
    }

    /// <summary>Reads the error queue until it is empty, and returns the first error.</summary>
    public async Task<string?> EmptyErrorQueueAsync(CancellationToken ct)
    {
        string? first = null;
        for (var i = 0; i < 40; i++)
        {
            await SendAsync("SYST:ERR?", ct);
            string line;
            do
            {
                line = await ReadLineAsync(_answerTimeout, ct);
            }
            while (ErrorLine().IsMatch(line));

            if (line.StartsWith("0,", StringComparison.Ordinal))
            {
                return first;
            }

            if (!QueueEntry().IsMatch(line))
            {
                throw new BoardUnreachableException($"The board sent \"{Shorten(line)}\" in place of its error state.");
            }

            first ??= line;
        }

        throw new BoardUnreachableException("The board reports one error after the other.");
    }

    public async Task SendAsync(string command, CancellationToken ct)
    {
        try
        {
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"), ct);
        }
        catch (IOException e)
        {
            throw new BoardUnreachableException("The connection to the board ended.", e);
        }
    }

    /// <summary>Reads one line that is not empty, without the end of line.</summary>
    public async Task<string> ReadLineAsync(TimeSpan timeout, CancellationToken ct)
    {
        var line = new StringBuilder();
        while (true)
        {
            var b = await ReadByteAsync(timeout, ct);
            if (b == (byte)'\r')
            {
                continue;
            }

            if (b != (byte)'\n')
            {
                line.Append((char)b);
                if (line.Length > 4096)
                {
                    throw new BoardUnreachableException("The board sends data that is not an answer.");
                }
            }
            else if (line.Length > 0)
            {
                return line.ToString();
            }
        }
    }

    public async ValueTask<byte> ReadByteAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_start == _end)
        {
            await FillAsync(timeout, ct);
        }

        return _buffer[_start++];
    }

    /// <summary>Reads up to <paramref name="count"/> bytes, and at least one. The memory is valid until the next read.</summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadSomeAsync(long count, TimeSpan timeout, CancellationToken ct)
    {
        if (_start == _end)
        {
            await FillAsync(timeout, ct);
        }

        var length = (int)Math.Min(count, _end - _start);
        var part = _buffer.AsMemory(_start, length);
        _start += length;
        return part;
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task GreetAsync(CancellationToken ct)
    {
        // No echo and no prompt, so each line that comes is an answer.
        await SendAsync("SYST:ECHO -1", ct);
        await SendAsync("*IDN?", ct);

        // The rest of what an earlier client asked for can come first.
        for (var i = 0; i < 200; i++)
        {
            var line = await ReadLineAsync(_answerTimeout, ct);
            var at = line.IndexOf("DAQiFi,", StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
            {
                Identification = line[at..];
                await EmptyErrorQueueAsync(ct);
                return;
            }
        }

        throw new BoardUnreachableException("What answers there is not a DAQiFi board.");
    }

    private async Task FillAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        int read;
        try
        {
            read = await _stream.ReadAsync(_buffer, limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new BoardUnreachableException(
                string.Create(CultureInfo.InvariantCulture, $"The board sent nothing for {timeout.TotalSeconds:0} seconds."), e);
        }
        catch (IOException e)
        {
            throw new BoardUnreachableException("The connection to the board ended.", e);
        }

        if (read == 0)
        {
            throw new BoardUnreachableException("The board closed the connection. Another program can be connected to it.");
        }

        (_start, _end) = (0, read);
    }

    private static string Shorten(string line) => line.Length > 60 ? line[..60] + "…" : line;

    [GeneratedRegex(@"\*\*ERROR: (-?\d+.*)$")]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"^-?\d+,")]
    private static partial Regex QueueEntry();
}
