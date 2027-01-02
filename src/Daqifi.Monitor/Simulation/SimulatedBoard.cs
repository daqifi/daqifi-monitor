using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Monitor.Simulation;

/// <summary>What a simulated board says about itself. The usual one is a Nyquist 1.</summary>
/// <param name="Lowest">The voltage at the lowest number of the converter.</param>
/// <param name="Highest">The voltage just above its highest number.</param>
/// <param name="FullScale">The number that the board gives as its resolution. It stands for <paramref name="Range"/>.</param>
/// <param name="Range">What the board gives as its range, which is the whole span for <paramref name="FullScale"/> counts.</param>
public sealed record SimulatedModel(string Name, int Analog, int Digital, double Lowest, double Highest, uint FullScale, float Range)
{
    public static SimulatedModel Nyquist1 { get; } = new("Nq1", 16, 16, 0, 5, 4096, 5);
}

/// <summary>
/// A board on this computer, for the tests and for a look at the monitor without hardware. It follows the rules
/// of firmware 3.10.0: one client at a time, and only questions about the state while it records.
/// Its recordings hold the samples that a board would have written since the start.
/// </summary>
public sealed partial class SimulatedBoard : IAsyncDisposable
{
    private const uint TimestampHz = 42_000_000;
    private const long CardSize = 7_800_000_000;

    /// <summary>What a board has until a program sets it, and again after a loss of power.</summary>
    private const long NoLargestFile = 4_185_448_858;

    /// <summary>For so long, an input that was just switched on gives the value of its last measurement. Here that is always -5 V.</summary>
    private const int OldValueMs = 50;

    private static int _lastPort = Random.Shared.Next(20_000, 30_000);

    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly Queue<string> _errors = new();
    private readonly List<string> _commands = [];
    private TcpListener _listener;
    private Task _serving;
    private TcpClient? _client;

    private bool _sdEnabled;
    private bool _digital;
    private uint _mask;
    private uint _justOn;
    private long _switchedAt;
    private int _rate;
    private long _largestFile = NoLargestFile;
    private string _file = "default.bin";
    private DateTimeOffset _startedAt;
    private DateTimeOffset _endedAt;
    private DateTimeOffset _bootedAt;
    private readonly List<(DateTimeOffset From, DateTimeOffset To)> _parts = [];
    private readonly List<string> _log = [];
    private DateTimeOffset? _partFrom;
    private int _writeErrors;
    private bool _wifiPower = true;
    private bool _isInStandby;
    private int _looksUntilOn;
    private long _sentRows;

    public SimulatedBoard(TimeProvider? time = null, int port = 0)
    {
        _time = time ?? TimeProvider.System;
        _bootedAt = _time.GetUtcNow() - TimeSpan.FromHours(1);
        if (port == 0)
        {
            _listener = ListenOnFreePort();
        }
        else
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
        }

        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serving = ServeAsync(_listener);
    }

    public int Port { get; }

    public bool Streaming { get; private set; }

    /// <summary>Choose it before a program connects.</summary>
    public SimulatedModel Model { get; init; } = SimulatedModel.Nyquist1;

    /// <summary>What a test puts on an analog input at a time. Null: the usual wave.</summary>
    public Func<int, DateTimeOffset, double?> Volts { get; set; } = (_, _) => null;

    /// <summary>0 is USB, 1 is WiFi, 2 is the SD card.</summary>
    public int Interface { get; set; }

    public int BatteryPercent { get; set; } = 87;

    /// <summary>Where new files go: 0 is the folder of the recordings. When it has 64 files, the board uses P001 in it.</summary>
    public int Folder { get; set; }

    /// <summary>The size at which the next file of a recording begins. A real board keeps its samples whole there.</summary>
    public long SplitsAt { get; init; } = Boards.Board.MaxFileSize;

    /// <summary>When the board made the first sample of the last recording.</summary>
    public DateTimeOffset FirstRowAt => _startedAt;

    public ulong SerialNumber { get; set; } = 1234;

    /// <summary>The next downloads end after this many bytes, and the connection with them.</summary>
    public Queue<int> CutDownloads { get; } = new();

    /// <summary>The next downloads end with this reason in place of OK.</summary>
    public Queue<string> FailedDownloads { get; } = new();

    /// <summary>The answer to a download waits for this, as with a large file or a slow connection.</summary>
    public Task HoldsDownloads { get; set; } = Task.CompletedTask;

    /// <summary>How many of the next card commands find the card busy.</summary>
    public int BusyAnswers { get; set; }

    /// <summary>Whether the next list ends early, as a card with a read error makes it.</summary>
    public bool FailsNextList { get; set; }

    /// <summary>Bytes that the next client gets before anything else, like the end of a cut-off download.</summary>
    public byte[]? Leftover { get; set; }

    /// <summary>Whether the next recording does not reach the card.</summary>
    public bool LosesNextFile { get; set; }

    /// <summary>Whether the question for the voltages is refused.</summary>
    public bool RefusesVoltages { get; set; }

    /// <summary>Whether starts are refused, as with a card that is not FAT32.</summary>
    public bool RefusesStart { get; set; }

    /// <summary>Puts a file into another folder of the card. A real board begins the next folder during a recording.</summary>
    public void MoveFile(string from, string to)
    {
        lock (_lock)
        {
            _files.Remove("DAQiFi/" + from, out var file);
            _files["DAQiFi/" + to] = file!;
        }
    }

    /// <summary>The card can't give this file.</summary>
    public string? UnreadableFile { get; set; }

    /// <summary>The connection ends in the middle of each download of this file.</summary>
    public string? BrokenFile { get; set; }

    /// <summary>Early builds of firmware 3.10.0 answer the question for their state with an error during a recording.</summary>
    public bool RefusesState { get; set; }

    /// <summary>Whether it refuses to tell its state and if it streams, always. No known board does.</summary>
    public bool RefusesAllState { get; set; }

    /// <summary>Whether it then also refuses to tell where its stream goes.</summary>
    public bool RefusesInterface { get; set; }

    /// <summary>The rest of a stream, which comes in front of the next answer of the error queue.</summary>
    public byte[] StreamRest { get; set; } = [];

    /// <summary>Comes once between two samples of a stream over this connection.</summary>
    public byte[] BetweenSamples { get; set; } = [];

    /// <summary>So many commands that switch the WiFi module off are still refused, as by a board that has just started.</summary>
    public int WifiOffRefusals { get; set; }

    /// <summary>So many starts of a recording to the card are still refused, as a real board did over WiFi.</summary>
    public int CardRefusals { get; set; }

    /// <summary>Whether the client is on the USB cable. A stream over USB comes to it between the answers then.</summary>
    public bool IsOnUsb { get; init; }

    /// <summary>Whether a client is connected. The board notices the end of one only some time later.</summary>
    public bool HasClient => _client is not null;

    /// <summary>How many samples of the stream went to the client.</summary>
    public long SentRows
    {
        get
        {
            lock (_lock)
            {
                return Streaming && Rows(_startedAt, _time.GetUtcNow()) + 1 > _sentRows ? long.MaxValue : _sentRows;
            }
        }
    }

    public bool WifiHasPower => _wifiPower;

    /// <summary>Whether it waits to be switched on, as after a loss of power.</summary>
    public bool IsInStandby => _isInStandby;

    /// <summary>Which analog inputs are on, one bit for each. Another program can change them over its own connection.</summary>
    public uint InputsOn
    {
        get => _mask;
        set => _mask = value;
    }

    /// <summary>The board has not measured this input since its start.</summary>
    public int? InputWithoutValue { get; set; }

    /// <summary>A program has set the board to no decimals. It then answers in whole millivolts.</summary>
    public bool GivesMillivolts { get; set; }

    /// <summary>How often the card was read while the WiFi module had power. On a real board that fails at times.</summary>
    public int CardReadsWithWifi { get; private set; }

    /// <summary>Whether the slot is empty for the board.</summary>
    public bool HasNoCard { get; set; }

    /// <summary>If set, the board loses its card so long after each start of a recording.</summary>
    public TimeSpan? CardLastsFor { get; set; }

    /// <summary>Whether it tells where its stream is on its counter. An early build of 3.10.0 does not.</summary>
    public bool TellsStamps { get; set; } = true;

    /// <summary>What happens after each answer with the whole state, as a pause of the WiFi.</summary>
    public Action StateTold { get; set; } = () => { };

    /// <summary>What happens between the command to start and the first sample.</summary>
    public Action Starting { get; set; } = () => { };

    /// <summary>Whether the board counts the data that a card without a sound does not take.</summary>
    public bool CountsLoss { get; set; } = true;

    /// <summary>Whether the note about the files of a recording is missing, as after a loss of power.</summary>
    public bool WritesNoNote { get; set; }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_lock)
            {
                return _commands.ToArray();
            }
        }
    }

    public IReadOnlyDictionary<string, byte[]> Files
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, byte[]>(_files);
            }
        }
    }

    public void AddFile(string path, byte[] content)
    {
        lock (_lock)
        {
            _files[path] = content;
        }
    }

    /// <summary>Puts a recording of another day on the card.</summary>
    public void AddRecording(DateTimeOffset startedAt, TimeSpan duration, IEnumerable<int> channels, int rate) =>
        AddFile(
            startedAt.ToString("'DAQiFi/log_'yyyyMMdd_HHmmss'.bin'", CultureInfo.InvariantCulture),
            Record(startedAt, 0, (long)(duration.TotalSeconds * rate), channels.Aggregate(0u, (sum, channel) => sum | (1u << channel)), rate, digital: false));

    /// <summary>The battery runs out or the card fails: the recording ends, and what it has is on the card.</summary>
    public void EndRecording()
    {
        lock (_lock)
        {
            Finish();
        }
    }

    /// <summary>
    /// A write to the card fails, and the card does not come back. The board switches it off and streams to USB,
    /// also when nobody is there. This is how firmware 3.10.0 does it.
    /// </summary>
    public void LoseCard()
    {
        lock (_lock)
        {
            LoseCardAt(_time.GetUtcNow());
        }
    }

    /// <summary>A write fails, and the card is back after some time. The board goes on in the next file.</summary>
    public void FailWrite(TimeSpan lost)
    {
        lock (_lock)
        {
            EndPart(_time.GetUtcNow());
            _partFrom = _time.GetUtcNow() + lost;
            _writeErrors++;
            _log.Add($"[SD] write failed - session continues in part {_parts.Count}, earlier data kept");
        }
    }

    /// <summary>From now on nothing reaches the card, and the board does not say so.</summary>
    public void StallCard()
    {
        lock (_lock)
        {
            EndPart(_time.GetUtcNow());
        }
    }

    /// <summary>The board had no power: it does not stream, and its counters are gone.</summary>
    public void LosePower()
    {
        lock (_lock)
        {
            Finish(losesPower: true);
            (_startedAt, _endedAt, _largestFile, _bootedAt) = (default, default, NoLargestFile, _time.GetUtcNow());
            _parts.Clear();
            (_sdEnabled, _wifiPower) = (true, true);
            // On the cable, a real board comes back in standby. Without one it stays off, and this board makes it easier.
            _isInStandby = IsOnUsb;
        }
    }

    /// <summary>Another program streams from the board.</summary>
    /// <param name="since">When it began. Without it, now.</param>
    public void StreamTo(int streamInterface, bool withCard = true, DateTimeOffset? since = null)
    {
        lock (_lock)
        {
            _parts.Clear();
            (_partFrom, _writeErrors, _startedAt, _sentRows) = (null, 0, since ?? _time.GetUtcNow(), 0);
            _rate = _rate == 0 ? 10 : _rate;
            (Interface, Streaming, _sdEnabled) = (streamInterface, true, withCard);
        }
    }

    /// <summary>The connection ends, and the board does not see it at once.</summary>
    public void CutConnection() => _client?.Dispose();

    /// <summary>The board leaves the network.</summary>
    public async Task GoOfflineAsync()
    {
        _listener.Stop();
        _client?.Dispose();
        await _serving;
    }

    public void ComeBack()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _serving = ServeAsync(_listener);
    }

    /// <summary>
    /// Takes each port once, and below those that a system gives out by itself. Otherwise somebody else can get the port of
    /// a board while it is offline.
    /// </summary>
    internal static TcpListener ListenOnFreePort()
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, Interlocked.Increment(ref _lastPort));
            try
            {
                listener.Start();
                return listener;
            }
            catch (SocketException)
            {
                // Another program has it.
                listener.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await GoOfflineAsync();
        _stop.Dispose();
    }

    private async Task ServeAsync(TcpListener listener)
    {
        var clients = new List<Task>();
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or InvalidOperationException)
            {
                break;
            }

            // The board has room for one client, and closes the door to the next.
            if (_client is not null)
            {
                client.Dispose();
                continue;
            }

            _client = client;
            clients.Add(TalkAsync(client));
        }

        await Task.WhenAll(clients);
    }

    private async Task TalkAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            if (Leftover is { } leftover)
            {
                Leftover = null;
                await stream.WriteAsync(leftover);
            }

            using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var pouring = PourAsync(stream, gone.Token);
            try
            {
                using var reader = new StreamReader(stream, Encoding.ASCII);
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    if (!await AnswerAsync(line.Trim(), stream))
                    {
                        break;
                    }
                }
            }
            finally
            {
                await gone.CancelAsync();
                await pouring;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException
                                  || (e is ArgumentException or InvalidOperationException && !client.Connected))
        {
            // The client is gone, maybe before the first word. A recording goes on without one.
        }
        finally
        {
            client.Dispose();
            _client = null;
        }
    }

    /// <summary>Sends the samples of a stream that goes over this connection, as the time passes.</summary>
    private async Task PourAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    SendDue(stream);
                }

                await Task.Delay(5, ct);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client is gone.
        }
    }

    private void SendDue(NetworkStream stream)
    {
        if (Streaming && Interface == (IsOnUsb ? 0 : 1))
        {
            stream.Write(BetweenSamples);
            BetweenSamples = [];
            // The first sample comes at once, so that a stream shows itself.
            var due = Rows(_startedAt, _time.GetUtcNow()) + 1;
            stream.Write(Samples(_startedAt, _sentRows, due, _mask, _rate, _digital));
            _sentRows = due;
        }
    }

    private async Task<bool> AnswerAsync(string line, NetworkStream stream)
    {
        var space = line.IndexOf(' ');
        var command = (space < 0 ? line : line[..space]).ToUpperInvariant();
        var arguments = space < 0 ? "" : line[(space + 1)..].Trim();
        byte[] answer;
        lock (_lock)
        {
            _commands.Add(line);
            SendDue(stream);
            if (CardLastsFor is { } lasts && Streaming && Interface == 2 && _time.GetUtcNow() >= _startedAt + lasts)
            {
                LoseCardAt(_startedAt + lasts);
            }

            if (_wifiPower && command is "SYST:STOR:SD:GET" or "SYST:STOR:SD:LIS?")
            {
                CardReadsWithWifi++;
            }

            if (command == "SYST:STOR:SD:GET")
            {
                answer = Download(arguments, out var cut);
                if (cut)
                {
                    stream.Write(answer);
                    return false;
                }
            }
            else
            {
                answer = command == "SYST:SYSINFOPB?" && !(RefusesState && Streaming)
                    ? Delimited(State())
                    : Encoding.ASCII.GetBytes(Answer(line, command, arguments));
                if (command == "SYST:ERR?" && StreamRest.Length > 0)
                {
                    (answer, StreamRest) = ([.. StreamRest, .. answer], []);
                }
            }
        }

        if (command == "SYST:SYSINFOPB?")
        {
            StateTold();
        }

        if (command == "SYST:STOR:SD:GET")
        {
            await HoldsDownloads.WaitAsync(_stop.Token);
        }

        if (Streaming && Interface == 1 && !IsOnUsb && command != "SYST:SYSINFOPB?")
        {
            await WriteBetweenSamplesAsync(answer, command, stream);
            return true;
        }

        // In parts, so that a client has to put them together.
        for (var i = 0; i < answer.Length; i += 1400)
        {
            await stream.WriteAsync(answer.AsMemory(i, Math.Min(1400, answer.Length - i)), _stop.Token);
        }

        return true;
    }

    /// <summary>
    /// Firmware 3.10.0 writes an answer in pieces, and the task that sends the samples goes first. So over WiFi, samples come
    /// between the pieces. Each line of the counters is one piece.
    /// </summary>
    private async Task WriteBetweenSamplesAsync(byte[] answer, string command, NetworkStream stream)
    {
        var pieces = (command == "SYST:STR:STATS?" ? AfterLine() : AroundSeparators()).Split(Encoding.ASCII.GetString(answer));
        foreach (var piece in pieces.Where(p => p.Length > 0))
        {
            await Task.Delay(2, _stop.Token);
            lock (_lock)
            {
                SendDue(stream);
                stream.Write(Encoding.ASCII.GetBytes(piece));
            }
        }
    }

    private string Answer(string line, string command, string arguments)
    {
        if (line.Contains(";:", StringComparison.Ordinal))
        {
            return string.Join(';', line.Split(";:").Select(q => Answer(q, q.ToUpperInvariant(), "").TrimEnd())) + "\r\n";
        }

        switch (command)
        {
            case "SYST:STOR:SD:ENA?":
                return _sdEnabled ? "1\r\n" : "0\r\n";
            case "SYST:COMM:LAN:POW?":
                return _wifiPower ? "1\r\n" : "0\r\n";
            case "SYST:STR:STATS?":
                return Counters();
            case "SYST:LOG?":
                var log = string.Concat(_log.Select(l => l + "\r\n"));
                _log.Clear();
                return log;
            case "SYST:ECHO":
                return "";
            case "*IDN?":
                return string.Create(CultureInfo.InvariantCulture, $"DAQiFi,{Model.Name},{SerialNumber:X16},01-02\r\n");
            case "SYST:ERR?":
                return (_errors.TryDequeue(out var error) ? error : "0,\"No error\"") + "\r\n";
            case "SYST:POW:STAT?":
                if (_looksUntilOn > 0 && --_looksUntilOn == 0)
                {
                    _isInStandby = false;
                }

                return _isInStandby ? "0\r\n" : "1\r\n";
            case "SYST:STR:START?":
                return string.Create(CultureInfo.InvariantCulture, $"{_rate}\r\n");
            case "SYST:STOR:SD:MAXS?":
                return string.Create(CultureInfo.InvariantCulture, $"{_largestFile}\r\n");
            case "SYST:STREAMDATA?" when RefusesAllState:
                return Refuse("-221,\"Settings conflict\"");
            case "SYST:STREAMDATA?":
                return Streaming ? "1\r\n" : "0\r\n";
            case "SYST:STR:INT?" when RefusesInterface && Streaming:
                return Refuse("-221,\"Settings conflict\"");
            case "SYST:STR:INT?":
                return Interface + "\r\n";
            case "SYST:STR:STOP":
                Finish();
                return "";
        }

        if (Streaming)
        {
            return Refuse("-221,\"Settings conflict\"");
        }

        switch (command)
        {
            case "SYST:POW:STAT":
                if (arguments == "0")
                {
                    _isInStandby = true;
                    return "";
                }

                // It takes a while after the answer.
                _looksUntilOn = _isInStandby ? 3 : 0;
                return "";
            case "SYST:COMM:LAN:POW" or "SYST:STR:START" or "SYST:STOR:SD:FILE" or "SYST:STOR:SD:SPAC?" or "SYST:STOR:SD:LIS?" when _isInStandby:
                return Refuse("-200,\"Execution error\"");
            case "SYST:STOR:SD:ENA":
                _sdEnabled = arguments == "1";
                return "";
            case "SYST:COMM:LAN:POW" when arguments == "0" && WifiOffRefusals > 0:
                WifiOffRefusals--;
                return Refuse("-200,\"Execution error\"");
            case "SYST:COMM:LAN:POW":
                _wifiPower = arguments == "1";
                return "";
            case "SYST:STOR:SD:FILE" or "SYST:STOR:SD:SPAC?" or "SYST:STOR:SD:LIS?" when HasNoCard:
                return "\r\nError !! No SD Card Detected\r\n" + Refuse("-200,\"Execution error\"");
            case "SYST:STOR:SD:MAXS":
                _largestFile = long.Parse(arguments, CultureInfo.InvariantCulture);
                return "";
            case "SYST:STR:INT":
                Interface = int.Parse(arguments, CultureInfo.InvariantCulture);
                return "";
            case "SYST:STR:FOR":
                return arguments == "0" ? "" : Refuse("-224,\"Illegal parameter value\"");
            case "ENA:VOLT:DC?":
                return string.Create(CultureInfo.InvariantCulture, $"{_mask}\r\n");
            case "MEAS:VOLT:DC?":
                return RefusesVoltages ? Refuse("-200,\"Execution error\"") : Voltages();
            case "ENA:VOLT:DC":
                var mask = uint.Parse(arguments, CultureInfo.InvariantCulture);
                (_justOn, _switchedAt, _mask) = (mask & ~_mask, Environment.TickCount64, mask);
                return "";
            case "DIO:PORT:ENA":
                _digital = arguments == "1";
                return "";
            case "SYST:STOR:SD:FILE?":
                return $"\"{_file}\",0,0\r\n";
            case "SYST:STOR:SD:FILE" when !IsBusy():
                _file = arguments.Trim('"');
                return "";
            case "SYST:STR:START":
                Starting();
                return Start(int.Parse(arguments, CultureInfo.InvariantCulture));
            case "SYST:STOR:SD:SPAC?" when _sdEnabled && !IsBusy():
                return string.Create(CultureInfo.InvariantCulture, $"{CardSize - _files.Values.Sum(f => (long)f.Length)},{CardSize}\r\n");
            case "SYST:STOR:SD:LIS?" when _sdEnabled && !IsBusy():
                return List();
            case "SYST:STOR:SD:SPAC?" or "SYST:STOR:SD:LIS?" or "SYST:STOR:SD:FILE":
                return Refuse("-200,\"Execution error\"");
            default:
                return Refuse("-113,\"Undefined header\"");
        }
    }

    /// <summary>
    /// The inputs, and then 32 voltages of the board itself. An input that is off gives 0. In standby the board measures none,
    /// and gives the SCPI number for that.
    /// </summary>
    private string Voltages()
    {
        var seconds = (_time.GetUtcNow() - _bootedAt).TotalSeconds;
        var inputs = Enumerable.Range(0, Model.Analog).Select(i => (_mask >> i & 1) == 0 ? "0.0000"
            : _isInStandby || i == InputWithoutValue ? "9.91E+37"
            : (_justOn >> i & 1) != 0 && Environment.TickCount64 - _switchedAt < OldValueMs ? "-5.0000"
            : GivesMillivolts ? string.Create(CultureInfo.InvariantCulture, $"{(long)(Signal(i, seconds) * 1000.0 * Model.Range / Model.FullScale)}")
            : string.Create(CultureInfo.InvariantCulture, $"{Signal(i, seconds) * (double)Model.Range / Model.FullScale:0.0000}"));
        return string.Join(',', inputs.Concat(Enumerable.Repeat("3.3000", 32))) + "\r\n";
    }

    private bool IsBusy() => BusyAnswers > 0 && BusyAnswers-- > 0;

    private string Refuse(string error)
    {
        _errors.Enqueue(error);
        return "**ERROR: " + error + "\r\n";
    }

    private string List()
    {
        var all = _files.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Key} {f.Value.Length}\r\n")).ToList();
        if (FailsNextList)
        {
            FailsNextList = false;
            return string.Concat(all.Take(all.Count / 2)) + "__END_OF_LIST__ FAILED read\r\n";
        }

        return string.Concat(all) + "__END_OF_LIST__ OK\r\n";
    }

    private string Start(int rate)
    {
        // A file that is there already is never written over without a yes to it.
        if (Interface == 2 && CardRefusals > 0)
        {
            // The board gives its card up with the refusal.
            CardRefusals--;
            (_sdEnabled, Interface) = (false, 0);
            return Refuse("-200,\"Execution error\"");
        }

        if (_mask == 0 || RefusesStart || (Interface == 2 && (!_sdEnabled || HasNoCard || _files.ContainsKey("DAQiFi/" + _file))))
        {
            return Refuse("-200,\"Execution error\"");
        }

        // The WiFi module and the card share a bus.
        if (Interface == 1 && _sdEnabled)
        {
            return Refuse("-221,\"Settings conflict\"");
        }

        _parts.Clear();
        (_rate, _startedAt, _writeErrors, _sentRows) = (rate, _time.GetUtcNow(), 0, 0);
        _partFrom = Interface == 2 ? _startedAt : null;
        Streaming = true;
        return "";
    }

    private void EndPart(DateTimeOffset at)
    {
        if (_partFrom is { } from)
        {
            _parts.Add((from, at > from ? at : from));
        }

        _partFrom = null;
    }

    private void LoseCardAt(DateTimeOffset at)
    {
        EndPart(at);
        WriteFiles(losesPower: false);
        _writeErrors++;
        (Interface, _sdEnabled) = (0, false);
        _log.AddRange([
            $"[SD] write failed - session continues in part {_parts.Count}, earlier data kept",
            "[SD] card not back 3000 ms after a write error",
            "[SD] SD disabled - re-run SYST:STOR:SD:ENAble 1 after inserting/fixing the card",
            "SD unavailable - streaming interface was 2 (SD); falling back to USB so the stream still has somewhere to go (#759)",
        ]);
    }

    private void Finish(bool losesPower = false)
    {
        if (Streaming)
        {
            _endedAt = _time.GetUtcNow();
        }

        if (LosesNextFile)
        {
            LosesNextFile = false;
        }
        else if (Streaming && Interface == 2)
        {
            EndPart(_endedAt);
            WriteFiles(losesPower);
        }

        Streaming = false;
    }

    /// <summary>
    /// A real board creates the note with the first file, and adds a line when it closes a file. So after a loss of
    /// power, the note is there without the last file.
    /// </summary>
    private void WriteFiles(bool losesPower)
    {
        var folder = Folder > 0 ? string.Create(CultureInfo.InvariantCulture, $"P{Folder:000}/") : "";
        var note = new List<string>();
        var number = 0;
        foreach (var (from, to) in _parts)
        {
            var first = Rows(_startedAt, from);
            var content = Rows(_startedAt, to) == first ? [] : Record(_startedAt, first, Rows(_startedAt, to), _mask, _rate, _digital);
            foreach (var file in Split(content, SplitsAt))
            {
                var path = "DAQiFi/" + folder + (number == 0
                    ? _file
                    : _file.Replace(".bin", string.Create(CultureInfo.InvariantCulture, $"-{number}.bin"), StringComparison.Ordinal));
                number++;
                _files[path] = file;
                note.Add(string.Create(CultureInfo.InvariantCulture, $"{path},{file.Length},0x{System.IO.Hashing.Crc32.HashToUInt32(file):X8}\n"));
            }
        }

        if (!WritesNoNote)
        {
            _files["DAQiFi/" + _file + ".mfst"] = Encoding.ASCII.GetBytes(string.Concat(note.Take(note.Count - (losesPower ? 1 : 0))));
        }
    }

    /// <summary>A real board ends a file after a whole sample that passes the limit. Each file begins with the message about the board.</summary>
    internal static IEnumerable<byte[]> Split(byte[] content, long limit)
    {
        var header = content.Length == 0 ? 0 : EndOfMessage(content, 0);
        var from = header;
        do
        {
            var to = from;
            while (to < content.Length && (to == from || header + to - from < limit))
            {
                to = EndOfMessage(content, to);
            }

            yield return [.. content.AsSpan(0, header), .. content.AsSpan(from, to - from)];
            from = to;
        }
        while (from < content.Length);
    }

    /// <summary>The length of a message is in one byte, or in two with 7 bits each.</summary>
    private static int EndOfMessage(byte[] content, int at) =>
        content[at] < 0x80 ? at + 1 + content[at] : at + 2 + ((content[at] & 0x7F) | content[at + 1] << 7);

    /// <summary>A sample is about 12 bytes. The board also gives counters that the monitor does not need.</summary>
    private string Counters()
    {
        var now = Streaming ? _time.GetUtcNow() : _endedAt;
        var samples = Rows(_startedAt, now);
        var written = _parts.Sum(p => Rows(p.From, p.To)) + (_partFrom is { } from && from < now ? Rows(from, now) : 0);
        var lost = CountsLoss && (_parts.Count > 0 || _partFrom is not null) ? samples - written : 0;
        return string.Create(CultureInfo.InvariantCulture, $"""
            TotalSamplesStreamed={samples}
            StopDiscardedSamples=0
            TotalBytesStreamed={samples * 12}
            QueueDroppedSamples=0
            SdDroppedBytes={lost * 12}
            SdBytesWritten={written * 12}
            SdWriteErrors={_writeErrors}
            SdFreeBytes=-1
            EncoderDroppedSamples=0
            DioDroppedSamples=0
            MidStreamRefusals=0
            {(TellsStamps ? $"TimerISRCalls={samples}" : "")}
            """).ReplaceLineEndings("\r\n") + "\r\n";
    }

    private long Rows(DateTimeOffset from, DateTimeOffset to) => Math.Max(0, (long)Math.Round((to - from).TotalSeconds * _rate, 3));

    private byte[] Download(string arguments, out bool cut)
    {
        cut = false;
        var end = arguments.LastIndexOf(',');
        var path = arguments[..end].Trim('"');
        var tag = arguments[(end + 1)..];
        if (Streaming || _isInStandby || !_sdEnabled || IsBusy())
        {
            return Encoding.ASCII.GetBytes(Refuse("-200,\"Execution error\""));
        }

        var header = $"#SDGET {tag}\r\n";
        // A path is one in the folder of the recordings, with or without that folder in front.
        if (!_files.TryGetValue(path, out var content) && !_files.TryGetValue("DAQiFi/" + path, out content))
        {
            _errors.Enqueue("-256,\"File name not found\"");
            return Encoding.ASCII.GetBytes(header + "#10__END_OF_FILE__ FAILED open\r\n");
        }

        var length = content.Length.ToString(CultureInfo.InvariantCulture);
        var start = Encoding.ASCII.GetBytes(header + "#" + length.Length + length);
        // The faults are for recordings, not for the notes about them.
        var isNote = path.EndsWith(".mfst", StringComparison.Ordinal);
        if (BrokenFile is not null && path.EndsWith(BrokenFile, StringComparison.Ordinal))
        {
            cut = true;
            return [.. start, .. content.AsSpan(0, content.Length / 2)];
        }

        if (!isNote && CutDownloads.TryDequeue(out var after))
        {
            cut = true;
            return [.. start, .. content.AsSpan(0, Math.Min(after, content.Length))];
        }

        var last = !isNote && (FailedDownloads.TryDequeue(out var reason) || IsUnreadable(path, out reason)) ? "FAILED " + reason : "OK " + length;
        return [.. start, .. content, .. Encoding.ASCII.GetBytes("__END_OF_FILE__ " + last + "\r\n")];
    }

    private bool IsUnreadable(string path, out string? reason)
    {
        reason = UnreadableFile is { } name && path.EndsWith(name, StringComparison.Ordinal) ? "read" : null;
        return reason is not null;
    }

    private byte[] Record(DateTimeOffset startedAt, long first, long end, uint mask, int rate, bool digital)
    {
        using var file = new MemoryStream();
        var enabled = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(enabled, mask);
        new DaqifiOutMessage
        {
            TimestampFreq = TimestampHz,
            AnalogInPortNum = (uint)Model.Analog,
            DigitalPortNum = (uint)Model.Digital,
            AnalogInRes = Model.FullScale,
            AnalogInPortEnabled = ByteString.CopyFrom(enabled, 0, (Model.Analog + 7) / 8),
            DevicePn = Model.Name,
            DeviceFwRev = "3.10.0",
        }.WriteDelimitedTo(file);
        file.Write(Samples(startedAt, first, end, mask, rate, digital));
        return file.ToArray();
    }

    private byte[] Samples(DateTimeOffset startedAt, long first, long end, uint mask, int rate, bool digital)
    {
        var channels = Enumerable.Range(0, Model.Analog).Where(c => (mask >> c & 1) == 1).ToArray();
        using var file = new MemoryStream();
        var ticks = TimestampHz / (uint)rate;
        for (var row = first; row < end; row++)
        {
            // The clock of the board has 32 bits and starts again after about 102 s.
            var message = new DaqifiOutMessage { MsgTimeStamp = unchecked((uint)(1000 + (row * ticks))) };
            var at = startedAt.ToUnixTimeMilliseconds() / 1000.0 + ((double)row / rate);
            message.AnalogInData.AddRange(channels.Select(c => Signal(c, at)));
            if (digital)
            {
                message.DigitalData = ByteString.CopyFrom(DigitalAt(at));
            }

            message.WriteDelimitedTo(file);
        }

        return file.ToArray();
    }

    /// <summary>A slow wave with a little noise, another one for each input. In counts of the converter.</summary>
    private int Signal(int channel, double seconds)
    {
        var volts = Volts(channel, DateTimeOffset.UnixEpoch.AddSeconds(seconds)) ?? 1.5 + channel % 4 * 0.6
                    + 0.9 * Math.Sin(2 * Math.PI * seconds / (600 + 170 * channel))
                    + 0.04 * Math.Sin(seconds * 13.7 + channel);
        var perVolt = Model.FullScale / (double)Model.Range;
        return (int)Math.Clamp(volts * perVolt, Model.Lowest * perVolt, (Model.Highest * perVolt) - 1);
    }

    /// <summary>The first and the last input change each second. Two bytes, or four with more than 16 inputs.</summary>
    private byte[] DigitalAt(double seconds)
    {
        var bytes = new byte[4];
        var last = Model.Digital > 16 ? 1u << (Model.Digital - 1) : 0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (long)seconds % 2 == 0 ? 0 : 1 | last);
        return bytes[..(Model.Digital > 16 ? 4 : 2)];
    }

    private DaqifiOutMessage State()
    {
        var state = new DaqifiOutMessage
        {
            BattStatus = (uint)BatteryPercent,
            TempStatus = 31,
            PwrStatus = 1,
            TimestampFreq = TimestampHz,
            AnalogInPortNum = (uint)Model.Analog,
            AnalogInRes = Model.FullScale,
            DigitalPortNum = (uint)Model.Digital,
            DevicePn = Model.Name,
            DeviceFwRev = "3.10.0",
            DeviceSn = SerialNumber,
        };
        if (TellsStamps && _rate > 0)
        {
            // The counter runs from the start of the board, and no stream resets it. Here, up to 0.01 ms pass until it is read.
            var samples = Rows(_startedAt, Streaming ? _time.GetUtcNow() : _endedAt);
            var perSample = TimestampHz / (uint)_rate;
            state.TimestampTicksPerSample = perSample;
            state.MsgTimeStamp = unchecked((uint)((long)((_startedAt - _bootedAt).TotalSeconds * TimestampHz) + (samples * perSample) + (samples * 997 % 420)));
        }

        state.AnalogInPortRange.AddRange(Enumerable.Repeat(Model.Range, Model.Analog));
        state.AnalogInIntScaleM.AddRange(Enumerable.Repeat(1f, Model.Analog));
        state.AnalogInCalM.AddRange(Enumerable.Repeat(1f, Model.Analog));
        state.AnalogInCalB.AddRange(Enumerable.Repeat(0f, Model.Analog));
        return state;
    }

    private static byte[] Delimited(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    [GeneratedRegex(@"(?<=[,;])|(?=[,;])|(?=\r\n)")]
    private static partial Regex AroundSeparators();

    [GeneratedRegex(@"(?<=\n)")]
    private static partial Regex AfterLine();
}
