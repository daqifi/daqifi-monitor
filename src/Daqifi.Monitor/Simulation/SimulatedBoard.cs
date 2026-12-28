using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Monitor.Simulation;

/// <summary>
/// A board on this computer, for the tests and for a look at the monitor without hardware. It follows the rules
/// of firmware 3.10.0: one client at a time, and only questions about the state while it records.
/// Its recordings hold the samples that a board would have written since the start.
/// </summary>
public sealed class SimulatedBoard : IAsyncDisposable
{
    private const uint TimestampHz = 42_000_000;
    private const long CardSize = 7_800_000_000;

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
    private int _rate;
    private string _file = "default.bin";
    private DateTimeOffset _startedAt;

    public SimulatedBoard(TimeProvider? time = null, int port = 0)
    {
        _time = time ?? TimeProvider.System;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serving = ServeAsync(_listener);
    }

    public int Port { get; }

    public bool Streaming { get; private set; }

    /// <summary>0 is USB, 1 is WiFi, 2 is the SD card.</summary>
    public int Interface { get; set; }

    public int BatteryPercent { get; set; } = 87;

    /// <summary>Where new files go: 0 is the folder of the recordings. When it has 64 files, the board uses P001 in it.</summary>
    public int Folder { get; set; }

    /// <summary>The size at which the next file of a recording begins. A real board keeps its samples whole there.</summary>
    public long SplitsAt { get; init; } = Boards.Board.MaxFileSize;

    public ulong SerialNumber { get; init; } = 1234;

    /// <summary>The next downloads end after this many bytes, and the connection with them.</summary>
    public Queue<int> CutDownloads { get; } = new();

    /// <summary>The next downloads end with this reason in place of OK.</summary>
    public Queue<string> FailedDownloads { get; } = new();

    /// <summary>How many of the next card commands find the card busy.</summary>
    public int BusyAnswers { get; set; }

    /// <summary>Whether the next list ends early, as a card with a read error makes it.</summary>
    public bool FailsNextList { get; set; }

    /// <summary>Bytes that the next client gets before anything else, like the end of a cut-off download.</summary>
    public byte[]? Leftover { get; set; }

    /// <summary>Whether the next recording does not reach the card.</summary>
    public bool LosesNextFile { get; set; }

    /// <summary>Whether starts are refused, as with a card that is not FAT32.</summary>
    public bool RefusesStart { get; set; }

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
            Record(startedAt, duration, channels.Aggregate(0u, (sum, channel) => sum | (1u << channel)), rate, digital: false));

    /// <summary>The battery runs out or the card fails: the recording ends, and what it has is on the card.</summary>
    public void EndRecording()
    {
        lock (_lock)
        {
            Finish();
        }
    }

    /// <summary>Another program streams from the board.</summary>
    public void StreamTo(int streamInterface)
    {
        Interface = streamInterface;
        Streaming = true;
    }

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
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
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

            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (!await AnswerAsync(line.Trim(), stream))
                {
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client is gone. A recording goes on without one.
        }
        finally
        {
            client.Dispose();
            _client = null;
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
                answer = command == "SYST:SYSINFOPB?"
                    ? Delimited(State())
                    : Encoding.ASCII.GetBytes(Answer(command, arguments));
            }
        }

        // In parts, so that a client has to put them together.
        for (var i = 0; i < answer.Length; i += 1400)
        {
            await stream.WriteAsync(answer.AsMemory(i, Math.Min(1400, answer.Length - i)), _stop.Token);
        }

        return true;
    }

    private string Answer(string command, string arguments)
    {
        switch (command)
        {
            case "SYST:ECHO":
                return "";
            case "*IDN?":
                return "DAQiFi,Nq1,00000000000004D2,01-02\r\n";
            case "SYST:ERR?":
                return (_errors.TryDequeue(out var error) ? error : "0,\"No error\"") + "\r\n";
            case "SYST:STREAMDATA?":
                return Streaming ? "1\r\n" : "0\r\n";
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
                return "";
            case "SYST:STOR:SD:ENA":
                _sdEnabled = arguments == "1";
                return "";
            case "SYST:STOR:SD:MAXS":
                return "";
            case "SYST:STR:INT":
                Interface = int.Parse(arguments, CultureInfo.InvariantCulture);
                return "";
            case "SYST:STR:FOR":
                return arguments == "0" ? "" : Refuse("-224,\"Illegal parameter value\"");
            case "ENA:VOLT:DC":
                _mask = uint.Parse(arguments, CultureInfo.InvariantCulture);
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
        if (!_sdEnabled || Interface != 2 || _mask == 0 || RefusesStart || _files.ContainsKey("DAQiFi/" + _file))
        {
            return Refuse("-200,\"Execution error\"");
        }

        _rate = rate;
        _startedAt = _time.GetUtcNow();
        Streaming = true;
        return "";
    }

    private void Finish()
    {
        if (LosesNextFile)
        {
            LosesNextFile = false;
        }
        else if (Streaming && Interface == 2)
        {
            var folder = Folder > 0 ? string.Create(CultureInfo.InvariantCulture, $"P{Folder:000}/") : "";
            var content = Record(_startedAt, _time.GetUtcNow() - _startedAt, _mask, _rate, _digital);
            for (var (part, at) = (0, 0L); at < content.Length; part++, at += SplitsAt)
            {
                var name = part == 0 ? _file : _file.Replace(".bin", string.Create(CultureInfo.InvariantCulture, $"-{part}.bin"), StringComparison.Ordinal);
                _files["DAQiFi/" + folder + name] = content[(int)at..(int)Math.Min(content.Length, at + SplitsAt)];
            }

            _files["DAQiFi/" + _file + ".mfst"] = Encoding.ASCII.GetBytes(string.Create(
                CultureInfo.InvariantCulture,
                $"DAQiFi/{folder}{_file},{content.Length},0x{System.IO.Hashing.Crc32.HashToUInt32(content):X8}\n"));
        }

        Streaming = false;
    }

    private byte[] Download(string arguments, out bool cut)
    {
        cut = false;
        var end = arguments.LastIndexOf(',');
        var path = arguments[..end].Trim('"');
        var tag = arguments[(end + 1)..];
        if (Streaming || !_sdEnabled || IsBusy())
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
        if (CutDownloads.TryDequeue(out var after))
        {
            cut = true;
            return [.. start, .. content.AsSpan(0, Math.Min(after, content.Length))];
        }

        var last = FailedDownloads.TryDequeue(out var reason) ? "FAILED " + reason : "OK " + length;
        return [.. start, .. content, .. Encoding.ASCII.GetBytes("__END_OF_FILE__ " + last + "\r\n")];
    }

    private static byte[] Record(DateTimeOffset startedAt, TimeSpan duration, uint mask, int rate, bool digital)
    {
        var channels = Enumerable.Range(0, 16).Where(c => (mask >> c & 1) == 1).ToArray();
        var rows = (long)(duration.TotalSeconds * rate);
        using var file = new MemoryStream();
        var enabled = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(enabled, (ushort)mask);
        new DaqifiOutMessage
        {
            TimestampFreq = TimestampHz,
            AnalogInPortNum = 16,
            DigitalPortNum = 16,
            AnalogInRes = 4096,
            AnalogInPortEnabled = ByteString.CopyFrom(enabled),
            DevicePn = "Nq1",
            DeviceFwRev = "3.10.0",
        }.WriteDelimitedTo(file);

        var ticks = TimestampHz / (uint)rate;
        for (long row = 0; row < rows; row++)
        {
            // The clock of the board has 32 bits and starts again after about 102 s.
            var message = new DaqifiOutMessage { MsgTimeStamp = unchecked((uint)(1000 + (row * ticks))) };
            var at = startedAt.ToUnixTimeMilliseconds() / 1000.0 + ((double)row / rate);
            message.AnalogInData.AddRange(channels.Select(c => Signal(c, at)));
            if (digital)
            {
                message.DigitalData = ByteString.CopyFrom((byte)((long)at % 2), 0);
            }

            message.WriteDelimitedTo(file);
        }

        return file.ToArray();
    }

    /// <summary>A slow wave with a little noise, another one for each input. In counts of a 12-bit converter.</summary>
    private static int Signal(int channel, double seconds)
    {
        var volts = 1.5 + channel % 4 * 0.6
                    + 0.9 * Math.Sin(2 * Math.PI * seconds / (600 + 170 * channel))
                    + 0.04 * Math.Sin(seconds * 13.7 + channel);
        return (int)Math.Clamp(volts / 5 * 4096, 0, 4095);
    }

    private DaqifiOutMessage State()
    {
        var state = new DaqifiOutMessage
        {
            BattStatus = (uint)BatteryPercent,
            TempStatus = 31,
            PwrStatus = 1,
            TimestampFreq = TimestampHz,
            AnalogInPortNum = 16,
            AnalogInRes = 4096,
            DigitalPortNum = 16,
            DevicePn = "Nq1",
            DeviceFwRev = "3.10.0",
            DeviceSn = SerialNumber,
        };
        state.AnalogInPortRange.AddRange(Enumerable.Repeat(5f, 16));
        state.AnalogInIntScaleM.AddRange(Enumerable.Repeat(1f, 16));
        state.AnalogInCalM.AddRange(Enumerable.Repeat(1f, 16));
        state.AnalogInCalB.AddRange(Enumerable.Repeat(0f, 16));
        return state;
    }

    private static byte[] Delimited(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }
}
