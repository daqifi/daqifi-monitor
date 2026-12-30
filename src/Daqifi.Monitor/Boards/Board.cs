using System.Globalization;
using System.IO.Hashing;
using System.Text.Json.Serialization;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Monitor.Boards;

/// <summary>What the board is and how it is, at one moment.</summary>
public sealed record BoardStatus(
    string Model,
    string Firmware,
    string Serial,
    int AnalogChannels,
    int BatteryPercent,
    int TemperatureC,
    bool Recording,
    bool StreamsElsewhere,
    [property: JsonIgnore] SdCardDeviceConfiguration Configuration);

public sealed record CardFile(string Path, long Size)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

public sealed record CardSpace(long Free, long Total);

/// <summary>What the board has to record: which inputs, how often, and into which file.</summary>
public sealed record RecordingRequest(IReadOnlyList<int> Channels, bool Digital, int RateHz, string FileName);

/// <summary>A file that came from the card. The checksum is of what arrived.</summary>
public sealed record Downloaded(long Size, uint Crc32);

/// <summary>
/// The commands that the monitor needs, by the rules of firmware 3.10.0. While the board records, it answers
/// only questions about its state: the list of files, the free space and a download are refused.
/// </summary>
public sealed class Board(BoardSession session)
{
    private const int SdInterface = 2;

    /// <summary>
    /// The largest file of a recording. The board goes on in a second file then. It can't send a file of 1 GB.
    /// </summary>
    public const long MaxFileSize = 500_000_000;

    /// <summary>The board has at most 64 files in a folder, and puts the next ones into P001 to P064.</summary>
    public const int MaxFolder = 64;

    private const string EndOfList = "__END_OF_LIST__";
    private const string EndOfFile = "__END_OF_FILE__";

    /// <summary>The board itself tries for 10 s to get rid of a full send buffer.</summary>
    private static readonly TimeSpan _downloadSilence = TimeSpan.FromSeconds(25);

    private static int _tag = Random.Shared.Next(1, 100_000);

    /// <summary>The time between two tries of a command that the board refuses while its card is busy.</summary>
    public TimeSpan BusyRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<BoardStatus> GetStatusAsync(CancellationToken ct)
    {
        var info = await GetInfoAsync(ct);
        var streams = await session.AskAsync("SYST:StreamData?", ct) == "1";
        var toCard = streams && await session.AskAsync("SYST:STR:INT?", ct) == "2";
        var analog = (int)info.AnalogInPortNum;
        var calibration = info.AnalogInCalM.Zip(info.AnalogInCalB, (m, b) => ((double)m, (double)b)).ToArray();
        return new BoardStatus(
            info.DevicePn,
            info.DeviceFwRev,
            info.DeviceSn.ToString(CultureInfo.InvariantCulture),
            analog,
            (int)info.BattStatus,
            info.TempStatus,
            streams && toCard,
            streams && !toCard,
            new SdCardDeviceConfiguration
            {
                AnalogPortCount = analog,
                DigitalPortCount = (int)info.DigitalPortNum,
                TimestampFrequencyHz = info.TimestampFreq,
                // Left out, so that no export carries it.
                DeviceSerialNumber = null,
                DevicePartNumber = info.DevicePn,
                FirmwareVersion = info.DeviceFwRev,
                CalibrationValues = calibration.Length > 0 ? calibration : null,
                FullScaleCount = info.AnalogInRes,
                PortRange = info.AnalogInPortRange.Count > 0 ? info.AnalogInPortRange.Select(v => (double)v).ToArray() : null,
                InternalScaleM = info.AnalogInIntScaleM.Count > 0 ? info.AnalogInIntScaleM.Select(v => (double)v).ToArray() : null,
            });
    }

    public async Task StartRecordingAsync(RecordingRequest request, CancellationToken ct)
    {
        var mask = request.Channels.Aggregate(0u, (sum, channel) => sum | (1u << channel));

        await session.DoAsync("SYST:POW:STAT 1", ct);
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        await session.DoAsync($"SYST:STR:INT {SdInterface}", ct);
        await session.DoAsync("SYST:STR:FOR 0", ct);
        await session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"ENA:VOLT:DC {mask}"), ct);
        await session.DoAsync($"DIO:PORT:ENA {(request.Digital ? 1 : 0)}", ct);

        await session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STOR:SD:MAXS {MaxFileSize}"), ct);

        // Right after SD:ENA the card can still be busy. A name that is refused and not noticed would
        // send the recording into the file of an earlier one, so the board has to repeat the name.
        await WhenCardIsFreeAsync(() => session.DoAsync($"SYST:STOR:SD:FILE \"{request.FileName}\"", ct), ct);
        var staged = await session.AskAsync("SYST:STOR:SD:FILE?", ct);
        if (!staged.Contains(request.FileName, StringComparison.Ordinal))
        {
            throw new BoardRefusedException("the name of the recording", staged);
        }

        await session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STR:START {request.RateHz}"), ct);
        if (await session.AskAsync("SYST:StreamData?", ct) != "1")
        {
            throw new BoardRefusedException("the start of the recording", "it did not start");
        }
    }

    public async Task StopRecordingAsync(CancellationToken ct)
    {
        await session.DoAsync("SYST:STR:STOP", ct);
        if (await session.AskAsync("SYST:StreamData?", ct) != "0")
        {
            throw new BoardRefusedException("the stop of the recording", "it still records");
        }
    }

    /// <summary>
    /// Lists the recordings on the card, without the checksum files that the board writes beside them. Over WiFi
    /// a long list can come cut off, and a board stopped answering after that. So only the user asks for it.
    /// </summary>
    public async Task<IReadOnlyList<CardFile>> ListFilesAsync(CancellationToken ct)
    {
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        return await WhenCardIsFreeAsync(() => session.WholeAsync(() => ListOnceAsync(ct)), ct);
    }

    public async Task<CardSpace> GetSpaceAsync(CancellationToken ct)
    {
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        var answer = await WhenCardIsFreeAsync(() => session.AskAsync("SYST:STOR:SD:SPAC?", ct), ct);
        var parts = answer.Split(',');
        return parts.Length >= 2
               && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var free)
               && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var total)
            ? new CardSpace(free, total)
            : throw new BoardRefusedException("the free space of the card", answer);
    }

    /// <summary>
    /// Copies a file from the card. It throws unless the board says that it sent the whole file and that
    /// many bytes arrived.
    /// </summary>
    public async Task<Downloaded> DownloadAsync(string path, Stream target, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        return await WhenCardIsFreeAsync(
            () => session.WholeAsync(() => DownloadOnceAsync(path, target, progress, ct)), ct);
    }

    private async Task<Downloaded> DownloadOnceAsync(string path, Stream target, IProgress<(long, long)>? progress, CancellationToken ct)
    {
        // A tag that no earlier download had. It tells this answer from the rest of one that was cut off.
        var tag = Interlocked.Increment(ref _tag);
        var header = string.Create(CultureInfo.InvariantCulture, $"#SDGET {tag}");
        await session.SendAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STOR:SD:GET \"{path}\",{tag}"), ct);

        while (true)
        {
            var line = await session.ReadLineAsync(_downloadSilence, ct);
            if (line.EndsWith(header, StringComparison.Ordinal))
            {
                break;
            }

            if (line.Contains("**ERROR: ", StringComparison.Ordinal))
            {
                var error = await session.EmptyErrorQueueAsync(ct);
                throw new BoardRefusedException($"the download of {path}", error ?? line);
            }
        }

        if (await session.ReadByteAsync(_downloadSilence, ct) != (byte)'#')
        {
            throw new BoardUnreachableException("The board sent a file without its length.");
        }

        var digits = await session.ReadByteAsync(_downloadSilence, ct) - '0';
        long total = 0;
        for (var i = 0; i < digits; i++)
        {
            total = (total * 10) + (await session.ReadByteAsync(_downloadSilence, ct) - '0');
        }

        var crc = new Crc32();
        long done = 0;
        while (done < total)
        {
            var part = await session.ReadSomeAsync(total - done, _downloadSilence, ct);
            crc.Append(part.Span);
            await target.WriteAsync(part, ct);
            done += part.Length;
            progress?.Report((done, total));
        }

        var end = await session.ReadLineAsync(_downloadSilence, ct);
        if (end != string.Create(CultureInfo.InvariantCulture, $"{EndOfFile} OK {total}"))
        {
            // The end line is right: the board could not read its card, and the connection is still good.
            if (!end.StartsWith(EndOfFile + " FAILED", StringComparison.Ordinal))
            {
                throw new BoardUnreachableException($"The board did not send all of {path}.");
            }

            // The error queue has the reason for a file that did not open. It must be empty for the next command too.
            var reason = await session.EmptyErrorQueueAsync(ct);
            throw new BoardRefusedException($"the download of {path}", reason ?? end[EndOfFile.Length..].Trim());
        }

        return new Downloaded(total, crc.GetCurrentHashAsUInt32());
    }

    private async Task<IReadOnlyList<CardFile>> ListOnceAsync(CancellationToken ct)
    {
        await session.SendAsync("SYST:STOR:SD:LIS?", ct);
        var files = new List<CardFile>();
        while (true)
        {
            var line = await session.ReadLineAsync(_downloadSilence, ct);
            if (line.StartsWith(EndOfList, StringComparison.Ordinal))
            {
                // A list that was cut short must not look like a card with fewer files.
                return line.Contains("FAILED", StringComparison.Ordinal)
                    ? throw new BoardRefusedException("the list of files", line[EndOfList.Length..].Trim())
                    : files;
            }

            if (line.Contains("**ERROR: ", StringComparison.Ordinal))
            {
                var error = await session.EmptyErrorQueueAsync(ct);
                throw new BoardRefusedException("the list of files", error ?? line);
            }

            var space = line.LastIndexOf(' ');
            if (space > 0
                && long.TryParse(line[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                && !line[..space].EndsWith(".mfst", StringComparison.OrdinalIgnoreCase))
            {
                files.Add(new CardFile(line[..space], size));
            }
        }
    }

    private Task<DaqifiOutMessage> GetInfoAsync(CancellationToken ct) => session.WholeAsync(() => ReadInfoAsync(ct));

    private async Task<DaqifiOutMessage> ReadInfoAsync(CancellationToken ct)
    {
        await session.SendAsync("SYST:SYSInfoPB?", ct);
        long length = 0;
        for (var shift = 0; ; shift += 7)
        {
            var b = await session.ReadByteAsync(TimeSpan.FromSeconds(12), ct);
            if (shift == 0 && b is ((byte)'\r' or (byte)'\n'))
            {
                // The end of an earlier line. A state is never that short.
                shift -= 7;
                continue;
            }

            length |= (long)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                break;
            }

            if (shift > 14)
            {
                throw new BoardUnreachableException("The board sent a state that can't be read.");
            }
        }

        var bytes = new byte[length];
        for (var done = 0; done < bytes.Length;)
        {
            var part = await session.ReadSomeAsync(bytes.Length - done, TimeSpan.FromSeconds(12), ct);
            part.CopyTo(bytes.AsMemory(done));
            done += part.Length;
        }

        try
        {
            var info = DaqifiOutMessage.Parser.ParseFrom(bytes);
            return info.AnalogInPortNum > 0
                ? info
                : throw new BoardUnreachableException("The board sent a state without its inputs.");
        }
        catch (Google.Protobuf.InvalidProtocolBufferException e)
        {
            throw new BoardUnreachableException("The board sent a state that can't be read.", e);
        }
    }

    private Task WhenCardIsFreeAsync(Func<Task> action, CancellationToken ct) =>
        WhenCardIsFreeAsync(async () =>
        {
            await action();
            return true;
        }, ct);

    private async Task<T> WhenCardIsFreeAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (BoardRefusedException e) when (e.MayPass && attempt < 10)
            {
                await Task.Delay(BusyRetryDelay, ct);
            }
        }
    }
}
