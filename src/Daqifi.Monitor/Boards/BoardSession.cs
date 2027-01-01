using System.Globalization;
using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Daqifi.Monitor.Boards;

/// <summary>The board can't be reached, or the connection ended or went silent.</summary>
public sealed class BoardUnreachableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The board has a stream that is not known as the monitor's own, so nothing can be done with it.</summary>
public sealed class BoardInUseException(string message) : Exception(message);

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
/// One connection to a board, over the network or over its USB cable. The board serves one client at a time, so
/// a session is short: open it, ask, and dispose of it. Not safe for use by two callers at once.
/// </summary>
public sealed partial class BoardSession : IAsyncDisposable
{
    public const int DefaultPort = 9760;

    /// <summary>The longest wait for an answer. A start can take 5 s on the board, until the card has the file.</summary>
    private static readonly TimeSpan _answerTimeout = TimeSpan.FromSeconds(12);

    /// <summary>The wait for an answer on a cable with a stream, before the question goes again.</summary>
    private static readonly TimeSpan _greetingTimeout = TimeSpan.FromSeconds(2);

    private const string NotAnAnswer = "The board sends data that is not an answer.";

    /// <summary>The board puts this in front of the error when it finds no card.</summary>
    private const string NoCard = "Error !! No SD Card";

    private readonly IDisposable _connection;
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    private BoardSession(IDisposable connection, Stream stream) => (_connection, _stream) = (connection, stream);

    /// <summary>Whether an address is the name of a serial port, as the board has it on a USB cable.</summary>
    public static bool IsUsb(string address) => UsbAddress().IsMatch(address);

    /// <summary>What the board calls itself: maker, model, serial number and revision.</summary>
    public string Identification { get; private set; } = "";

    /// <summary>The serial number in it, as the state of the board has it.</summary>
    public string Serial => SerialOf(Identification);

    /// <summary>Connects to a board. What it sends before the first answer is the rest of an earlier client.</summary>
    /// <param name="isOurs">
    /// A stream that the board sends over this connection comes in between its answers. This decides whether to stop it.
    /// Without it, and when it says no, the stream goes on and the opening fails.
    /// </param>
    /// <param name="canStream">
    /// Whether the board can send a stream over the network to whoever connects. It does that when the connection of a
    /// recording straight to the computer broke. Over USB a stream is always possible.
    /// </param>
    public static async Task<BoardSession> OpenAsync(
        string host, int port, CancellationToken ct, Func<StreamFacts, bool>? isOurs = null, bool canStream = false)
    {
        var isUsb = IsUsb(host);
        var (connection, stream) = isUsb ? OpenPort(host) : await ConnectAsync(host, port, ct);
        return await GreetAsync(connection, stream, isUsb, isOurs, ct, canStream);
    }

    /// <summary>Talks to a board over a connection that is open already.</summary>
    public static async Task<BoardSession> GreetAsync(
        IDisposable connection, Stream stream, bool isUsb, Func<StreamFacts, bool>? isOurs, CancellationToken ct, bool canStream = false)
    {
        var session = new BoardSession(connection, stream);
        try
        {
            if (isUsb || canStream)
            {
                await session.EndStreamAsync(isUsb, isOurs, ct);
            }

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
        if (line.StartsWith(NoCard, StringComparison.Ordinal))
        {
            // The error itself comes after this text.
            await EmptyErrorQueueAsync(ct);
            throw new BoardRefusedException(query, "-200, the board finds no SD card");
        }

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
            Match entry;
            var skipped = 0;
            do
            {
                if (skipped++ > 100)
                {
                    throw new BoardUnreachableException(NotAnAnswer);
                }

                // The refusal itself, or the rest of a stream that just ended. That can also stand in front of the entry.
                line = await ReadLineAsync(_answerTimeout, ct);
                entry = QueueEntry().Match(line);
            }
            while (ErrorLine().IsMatch(line) || !entry.Success);

            if (entry.Value.EndsWith("\"No error\"", StringComparison.Ordinal))
            {
                return first;
            }

            first ??= entry.Value;
        }

        throw new BoardUnreachableException("The board reports one error after the other.");
    }

    /// <summary>
    /// Sends a query with an answer of many lines. The board does not mark its end, so a second question
    /// follows, and the answer to that one is the end.
    /// </summary>
    public async Task<IReadOnlyList<string>> AskLinesAsync(string query, CancellationToken ct)
    {
        await SendAsync(query, ct);
        await SendAsync("*IDN?", ct);
        var lines = new List<string>();
        while (lines.Count < 1000)
        {
            var line = await ReadLineAsync(_answerTimeout, ct);
            if (line.StartsWith("DAQiFi,", StringComparison.OrdinalIgnoreCase))
            {
                if (lines.Select(l => ErrorLine().Match(l)).FirstOrDefault(m => m.Success) is not { } refused)
                {
                    return lines;
                }

                await EmptyErrorQueueAsync(ct);
                throw new BoardRefusedException(query, refused.Groups[1].Value);
            }

            lines.Add(line);
        }

        throw new BoardUnreachableException(NotAnAnswer);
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
                    throw new BoardUnreachableException(NotAnAnswer);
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
        try
        {
            _connection.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // A cable that was pulled out: the port is gone already.
        }

        return ValueTask.CompletedTask;
    }

    private static async Task<(IDisposable, Stream)> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(host, port, limit.Token);
            return (client, client.GetStream());
        }
        catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            client.Dispose();
            throw new BoardUnreachableException(NoAnswer(host, port, e, OperatingSystem.IsMacOSVersionAtLeast(15)), e);
        }
    }

    /// <summary>
    /// macOS 15 and later can block the local network for one program. The error is then the same as for an address that
    /// nobody has, and a program can't ask which of the two it is. So this names the setting and no cause.
    /// </summary>
    internal static string NoAnswer(string host, int port, Exception e, bool isOnMac) =>
        $"No board answers at {host}:{port}."
        + (isOnMac && e is SocketException { SocketErrorCode: SocketError.HostUnreachable }
            ? " If it is on, open System Settings, Privacy & Security, Local Network on this Mac, and check that the monitor is on there. "
                + "If it is on already, restarting the Mac can help."
            : "");

    private static (IDisposable, Stream) OpenPort(string name)
    {
        // The board sends only while the computer says that it listens. A simulated port (/dev/pts) has no line for that.
        var port = new SerialPort(name, 115_200) { DtrEnable = !name.StartsWith("/dev/pts/", StringComparison.Ordinal) };
        try
        {
            port.Open();
            return (port, port.BaseStream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            port.Dispose();
            throw new BoardUnreachableException(
                File.Exists(name) || OperatingSystem.IsWindows()
                    ? $"The board at {name} can't be opened. Another program can be connected to it."
                    : $"No board is at {name}. Is the USB cable in?",
                e);
        }
    }

    /// <summary>Finds out if a stream comes over this connection, and ends it if it is ours.</summary>
    private async Task EndStreamAsync(bool isUsb, Func<StreamFacts, bool>? isOurs, CancellationToken ct)
    {
        await SendAsync("SYST:ECHO -1", ct);
        var state = await FindAsync("*IDN?;:SYST:StreamData?;:SYST:STR:INT?", t => StreamState().Match(t) is { Success: true } m ? m : null, ct)
            ?? throw new BoardUnreachableException("What answers there is not a DAQiFi board.");
        if (state.Groups[2].Value == "0" || (state.Groups[3].Value != "3" && state.Groups[3].Value != (isUsb ? "0" : "1")))
        {
            return;
        }

        // Only one program can have the connection, but another one can have started the stream and left.
        var target = int.Parse(state.Groups[3].Value, CultureInfo.InvariantCulture);
        var facts = new StreamFacts(SerialOf(state.Groups[1].Value), target, null, null, null);
        if (isOurs is not null && await FindAsync("*IDN?;:SYST:STOR:SD:MAXS?;:SYST:STR:START?", t => StreamMark().Match(t) is { Success: true } m ? m : null, ct) is { } mark)
        {
            facts = facts with
            {
                Mark = long.Parse(mark.Groups[1].Value, CultureInfo.InvariantCulture),
                RateHz = long.Parse(mark.Groups[2].Value, CultureInfo.InvariantCulture),
                Counters = await FindAsync("SYST:STR:STATS?", ReadCounters, ct),
            };
        }

        if (isOurs?.Invoke(facts) != true)
        {
            throw new BoardInUseException($"The board streams over {(isUsb ? "USB" : "WiFi")}. Another program started that. Stop it there first.");
        }

        await SendAsync("SYST:STR:STOP", ct);
        var until = DateTime.UtcNow + _answerTimeout;
        try
        {
            while (DateTime.UtcNow < until)
            {
                await ReadSomeAsync(_buffer.Length, TimeSpan.FromMilliseconds(500), ct);
            }
        }
        catch (BoardUnreachableException)
        {
            // Silence is what this waits for.
        }
    }

    /// <summary>
    /// Asks while a stream can come over the same connection. Its samples can be before, after and inside the answers. When
    /// the board had no room for a part of an answer, the question has to go again.
    /// </summary>
    private async Task<T?> FindAsync<T>(string question, Func<string, T?> find, CancellationToken ct)
        where T : class
    {
        for (var asked = 0; asked < 3; asked++)
        {
            await SendAsync(question, ct);
            var filter = new SampleFilter();
            var until = DateTime.UtcNow + _greetingTimeout;
            while (DateTime.UtcNow < until)
            {
                string text;
                try
                {
                    text = filter.Add((await ReadSomeAsync(_buffer.Length, _greetingTimeout, ct)).Span);
                }
                catch (BoardUnreachableException) when (asked < 2 && DateTime.UtcNow >= until)
                {
                    break;
                }

                if (find(text) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static StreamCounters? ReadCounters(string text)
    {
        try
        {
            return Board.ReadCounters(CounterLine().Matches(text).Select(m => m.Value.TrimEnd()));
        }
        catch (BoardRefusedException)
        {
            // Not all of them are here yet.
            return null;
        }
    }

    /// <summary>DAQiFi,Nq1,[serial number in hex],[revision]</summary>
    private static string SerialOf(string identification) =>
        ulong.TryParse(identification.Split(',').ElementAtOrDefault(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var serial)
            ? serial.ToString(CultureInfo.InvariantCulture)
            : "";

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
            if (at >= 0 && !line.Contains(';', StringComparison.Ordinal))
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
                string.Create(CultureInfo.InvariantCulture, $"Nothing came from the board for {timeout.TotalSeconds:0} seconds. Check its power, and its cable or WiFi."), e);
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

    [GeneratedRegex(@"\*\*ERROR: (-?\d+.*)$")]
    private static partial Regex ErrorLine();

    // The whole end of the line, because a single '\n' can be the length of a sample that is not whole yet.
    [GeneratedRegex(@"(DAQiFi,[^;\r\n]*);([01]);([0-3])\r\n", RegexOptions.IgnoreCase)]
    private static partial Regex StreamState();

    [GeneratedRegex(@"DAQiFi,[^;\r\n]*;(\d{1,18});(\d{1,18})\r\n", RegexOptions.IgnoreCase)]
    internal static partial Regex StreamMark();

    [GeneratedRegex(@"[A-Z][A-Za-z]+=\d{1,18}\r\n")]
    private static partial Regex CounterLine();

    [GeneratedRegex(@"^(/dev/(cu|tty|pts/)[\w./-]*|COM\d{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex UsbAddress();

    [GeneratedRegex("""(?<![\d-])-?\d+,"[^"]*"(?=\s*$)""")]
    private static partial Regex QueueEntry();
}
