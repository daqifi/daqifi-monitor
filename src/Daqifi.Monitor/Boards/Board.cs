using System.Globalization;
using System.IO.Hashing;
using System.Numerics;
using System.Text;
using System.Text.Json.Serialization;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Monitor.Recordings;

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
    [property: JsonIgnore] SdCardDeviceConfiguration Configuration)
{
    /// <summary>Where a stream goes: 0 is USB, 1 is WiFi, 2 is the SD card. Null without a stream.</summary>
    [JsonIgnore]
    public int? Interface { get; init; }

    /// <summary>
    /// The resistance from an analog input of a Nyquist 1 to GND: 10 kΩ to the converter, and 10 kΩ from there to GND (schematic
    /// v2.0.0). A sensor that is a resistor gives a lower voltage with it. Null: not known for this board, so it does not count.
    /// </summary>
    [JsonIgnore]
    public double? InputLoad => Model.StartsWith("Nq1", StringComparison.OrdinalIgnoreCase) ? 20_000 : null;

    /// <summary>
    /// The most bytes of one analog value in a file. A value has 7 bits in each byte, and a bit for its sign. 2 for the 12 bits
    /// of a Nyquist 1, 3 for 18 bits. So the page can say how much a recording needs.
    /// </summary>
    public int BytesPerValue { get; init; } = 2;

    [JsonIgnore]
    public RecordedBy RecordedBy => new(Model, Serial, Firmware);

    /// <summary>The board refused to tell more than its stream, so the rest is from an earlier look, or not known.</summary>
    public bool IsOld { get; init; }
}

/// <summary>
/// What the board counted since the start of its stream. Bytes that the card refused can also be in
/// <paramref name="WrittenBytes"/>, so that number alone does not prove that the card has them.
/// </summary>
public sealed record StreamCounters(long Samples, long LostSamples, long Bytes, long WrittenBytes, long LostBytes, long WriteErrors)
{
    /// <summary>How many samples were due, with the lost ones. Null: the board does not tell it.</summary>
    public long? Ticks { get; init; }
}

/// <summary>
/// Where a stream is on the counter of the board, which runs from the start of the board and which no stream resets. All
/// samples of a stream have the same distance on it, so together with their number this tells where the stream began.
/// </summary>
/// <param name="Stamp">The counter at the last sample. It has 32 bits and begins again after about 102 s.</param>
/// <param name="First">The smallest number of samples that the stream can have had then.</param>
/// <param name="Last">The largest one. The board goes on between the questions.</param>
/// <param name="PerSample">The counts from one sample to the next.</param>
/// <param name="Hz">The counts in a second.</param>
public sealed record StreamClock(uint Stamp, long First, long Last, uint PerSample, uint Hz)
{
    /// <summary>
    /// So much of the stream may pass during two looks. A stream that began less than this after ours could fit, so it has to
    /// be clearly less than the time for which each start keeps its connection.
    /// </summary>
    public const double MostSeconds = 2;

    /// <summary>After this time the counter begins again. A stream that began exactly so much later has the same values.</summary>
    public TimeSpan Turn => TimeSpan.FromSeconds(4_294_967_296.0 / Hz);

    /// <summary>At most about half a second passed during the questions, so this look and another one leave little open.</summary>
    public bool IsNarrow => (Last - First - 1.0) * PerSample <= Hz / 2.0;

    /// <summary>The time from an earlier moment of the same stream until this one, by the board.</summary>
    public TimeSpan Since(StreamClock earlier) => TimeSpan.FromSeconds((double)(First - earlier.First) * PerSample / Hz);

    /// <summary>
    /// The same values with the numbers of samples that are still possible, when this can be a later moment of the same
    /// stream. Null when it is another stream, or when the values are not exact enough.
    /// </summary>
    public StreamClock? After(StreamClock earlier)
    {
        if (PerSample == 0 || (PerSample, Hz) != (earlier.PerSample, earlier.Hz))
        {
            return null;
        }

        // The board reads its counter a little after the sample. On a real board that time changed by 0.3 µs at most.
        var tolerance = Math.Min(Hz / 50_000, PerSample / 4);
        var least = Math.Max(0, First - earlier.Last);
        var most = Last - earlier.First;
        if ((double)(most - least) * PerSample > MostSeconds * Hz)
        {
            return null;
        }

        for (var samples = least; samples <= most; samples++)
        {
            var off = unchecked((int)(Stamp - earlier.Stamp - (uint)(samples * PerSample)));
            if (Math.Abs((long)off) <= tolerance)
            {
                return this with { First = Math.Max(First, earlier.First + samples), Last = Math.Min(Last, earlier.Last + samples) };
            }
        }

        return null;
    }
}

public sealed record CardFile(string Path, long Size)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

public sealed record CardSpace(long Free, long Total);

/// <summary>What the board has to record: which inputs, how often, and into which file.</summary>
public sealed record RecordingRequest(IReadOnlyList<int> Channels, bool Digital, int RateHz, string FileName)
{
    /// <summary>The largest file size for this recording. Each one has another, and that marks its stream as the monitor's own.</summary>
    public long Mark { get; init; } = Board.MaxFileSize;
}

/// <summary>Where a board streams to, as it tells it.</summary>
internal static class StreamTarget
{
    internal const int Usb = 0;
    internal const int Wifi = 1;
    internal const int Card = 2;
}

/// <summary>
/// What a board tells about a stream while it runs. It does not tell the name of the file then. The mark is the largest
/// file size that was set last. Null: the board did not tell it.
/// </summary>
public sealed record StreamFacts(string Serial, int? Interface, long? Mark, long? RateHz, StreamCounters? Counters)
{
    /// <summary>The question that the board did not answer, for the log.</summary>
    public string? Refusal { get; init; }

    /// <summary>Null: the board did not tell it.</summary>
    public StreamClock? Clock { get; init; }
}

/// <summary>A file that came from the card. The checksum is of what arrived.</summary>
public sealed record Downloaded(long Size, uint Crc32);

/// <summary>One file of a recording, as the board noted it at the end.</summary>
public sealed record NotedPart(string Path, long Size, uint Crc32, bool IsPartial);

/// <summary>
/// The commands that the monitor needs, by the rules of firmware 3.10.0. While the board records, it answers
/// only questions about its state: the list of files, the free space and a download are refused.
/// </summary>
public sealed class Board(BoardSession session)
{
    private const string Standby = "0";
    private const int UsbInterface = 0;
    private const int WifiInterface = 1;
    private const int SdInterface = 2;

    /// <summary>
    /// The largest file of a recording. The board goes on in a second file then. It can't send a file of 1 GB.
    /// </summary>
    public const long MaxFileSize = 500_000_000;

    /// <summary>The board has at most 64 files in a folder, and puts the next ones into P001 to P064.</summary>
    public const int MaxFolder = 64;

    /// <summary>The marks of the recordings are this much below the largest file at most, so that they change little.</summary>
    private const int Marks = 10_000_000;

    private const string EndOfList = "__END_OF_LIST__";
    private const string EndOfFile = "__END_OF_FILE__";

    /// <summary>The board itself tries for 10 s to get rid of a full send buffer.</summary>
    private static readonly TimeSpan _downloadSilence = TimeSpan.FromSeconds(25);

    private static int _tag = Random.Shared.Next(1, 100_000);

    /// <summary>The time between two tries of a command that the board refuses while its card is busy.</summary>
    public TimeSpan BusyRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The card needs a moment after the WiFi module went off. Without it, 1 of 3 recordings did not start.</summary>
    public TimeSpan WifiOffDelay => 2 * BusyRetryDelay;

    /// <summary>An input that was just switched on can hold an older value. The board measures all of them anew within 50 ms.</summary>
    private static readonly TimeSpan _inputDelay = TimeSpan.FromMilliseconds(200);

    public static long NewMark() => MaxFileSize - Random.Shared.Next(1, Marks);

    /// <summary>All that can tell whose stream runs. A board answers these questions during a stream.</summary>
    public async Task<StreamFacts> GetStreamFactsAsync(int? streamInterface, CancellationToken ct)
    {
        long? mark = null;
        long? rate = null;
        StreamCounters? counters = null;
        string? refusal = null;
        try
        {
            mark = await AskNumberAsync("SYST:STOR:SD:MAXS?", ct);
            rate = await AskNumberAsync("SYST:STR:START?", ct);
            counters = await GetCountersAsync(ct);
        }
        catch (BoardRefusedException e)
        {
            // Then nothing proves whose stream it is.
            refusal = e.Message;
        }

        return new StreamFacts(session.Serial, streamInterface, mark, rate, counters)
        {
            Refusal = refusal,
            Clock = counters is null ? null : await GetStreamClockAsync(counters, ct),
        };
    }

    /// <summary>
    /// Where the stream is on the counter of the board. Null when the board does not tell it, as an early build of firmware
    /// 3.10.0 during a recording, or any board over the connection that carries the stream.
    /// </summary>
    /// <param name="before">The counters, asked right before this.</param>
    public async Task<StreamClock?> GetStreamClockAsync(StreamCounters before, CancellationToken ct)
    {
        try
        {
            if (before.Ticks is not > 0)
            {
                return null;
            }

            // Over WiFi some answers take a second. So many samples pass meanwhile that they can prove nothing, and then it asks again.
            StreamClock? best = null;
            for (var i = 0; i < 3 && best?.IsNarrow != true; i++)
            {
                var info = await GetInfoAsync(ct);
                var after = await GetCountersAsync(ct);
                if (info is not { TimestampTicksPerSample: > 0, TimestampFreq: > 0 } || !(after.Ticks >= before.Ticks))
                {
                    return null;
                }

                var clock = new StreamClock(info.MsgTimeStamp, before.Ticks.Value, after.Ticks.Value, info.TimestampTicksPerSample, info.TimestampFreq);
                best = best is null || clock.Last - clock.First < best.Last - best.First ? clock : best;
                before = after;
            }

            return best;
        }
        catch (BoardRefusedException)
        {
            return null;
        }
    }

    private async Task<long?> AskNumberAsync(string question, CancellationToken ct) =>
        long.TryParse(await session.AskAsync(question, ct), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    public async Task<BoardStatus> GetStatusAsync(CancellationToken ct)
    {
        var info = await GetInfoAsync(ct);
        var streams = await session.AskAsync("SYST:StreamData?", ct) == "1";
        var target = streams ? await session.AskAsync("SYST:STR:INT?", ct) : null;
        var toCard = target == "2";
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
            })
        {
            BytesPerValue = info.AnalogInRes > 1 ? (BitOperations.Log2(info.AnalogInRes - 1) + 8) / 7 : 2,
            Interface = int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null,
        };
    }

    /// <summary>
    /// The state of a board that can be recording. Early builds of firmware 3.10.0 refuse to tell it then, but still say
    /// whether they stream. That has to be enough for a look and for a stop.
    /// </summary>
    /// <param name="last">What the board told before, or null.</param>
    /// <param name="hasRecording">
    /// The monitor has a recording there. Then a board that also refuses to tell if it streams counts as one that does.
    /// </param>
    /// <returns>When the board refuses to tell where its stream goes, <see cref="BoardStatus.Interface"/> is null.</returns>
    public async Task<BoardStatus> GetStatusAsync(BoardStatus? last, bool hasRecording, CancellationToken ct)
    {
        try
        {
            return await GetStatusAsync(ct);
        }
        catch (BoardRefusedException)
        {
            if (!await IsStreamingAsync(hasRecording, ct))
            {
                throw;
            }
        }

        int? target = null;
        try
        {
            target = int.Parse(await session.AskAsync("SYST:STR:INT?", ct), NumberStyles.None, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is BoardRefusedException or FormatException)
        {
            // Then nobody can tell whose stream it is.
        }

        last ??= new BoardStatus(
            session.Identification.Split(',').ElementAtOrDefault(1) ?? "",
            "",
            session.Serial,
            0, 0, 0, false, false,
            new SdCardDeviceConfiguration
            {
                AnalogPortCount = 0,
                DigitalPortCount = 0,
                TimestampFrequencyHz = 0,
                DeviceSerialNumber = null,
                DevicePartNumber = null,
                FirmwareVersion = null,
                CalibrationValues = null,
            });
        return last with
        {
            Recording = target == SdInterface,
            StreamsElsewhere = target != SdInterface,
            Interface = target,
            IsOld = true,
        };
    }

    /// <summary>Whether the card is in use. The board switches it off by itself when it does not come back after a write error.</summary>
    public async Task<bool> IsCardOnAsync(CancellationToken ct) => await session.AskAsync("SYST:STOR:SD:ENA?", ct) == "1";

    /// <summary>The counters of the stream. The board also gives them during a recording, and after it until the next start.</summary>
    public async Task<StreamCounters> GetCountersAsync(CancellationToken ct) =>
        ReadCounters(await session.AskLinesAsync("SYST:STR:STATS?", ct));

    internal static StreamCounters ReadCounters(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var parts = line.Split('=');
            if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            {
                values[parts[0]] = value;
            }
        }

        // A name that is missing must not look like a recording without a loss.
        long Of(string name) => values.TryGetValue(name, out var value)
            ? value
            : throw new BoardRefusedException("its counters", $"{name} is missing");
        return new StreamCounters(
            Of("TotalSamplesStreamed"),
            Of("QueueDroppedSamples") + Of("EncoderDroppedSamples") + Of("DioDroppedSamples"),
            Of("TotalBytesStreamed"),
            Of("SdBytesWritten"),
            Of("SdDroppedBytes"),
            Of("SdWriteErrors"))
        {
            Ticks = values.TryGetValue("TimerISRCalls", out var ticks) ? ticks : null,
        };
    }

    /// <summary>The last thing that the board noted about its card, or nothing. Reading its log empties it.</summary>
    public async Task<string> GetCardMessageAsync(CancellationToken ct) =>
        (await session.AskLinesAsync("SYST:LOG?", ct))
            .Where(l => l.Contains("[SD]", StringComparison.Ordinal) || l.Contains("SD Card", StringComparison.OrdinalIgnoreCase))
            .Where(l => !l.Contains("SD disabled", StringComparison.Ordinal))
            .Select(l => l[(l.IndexOf(']') + 1)..].Trim())
            .LastOrDefault() ?? "";

    /// <summary>Switches the card off and on, so that the board opens it anew.</summary>
    public async Task RestartCardAsync(CancellationToken ct)
    {
        await WhenCardIsFreeAsync(() => session.DoAsync("SYST:STOR:SD:ENA 0", ct), ct);
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
    }

    /// <summary>
    /// After a loss of power, the board comes back in standby: it answers questions, and refuses its card and its WiFi
    /// module. This switches it on, and waits until the module can be switched off.
    /// </summary>
    public async Task SwitchOnAsync(CancellationToken ct)
    {
        if (await session.AskAsync("SYST:POW:STAT?", ct) != Standby)
        {
            return;
        }

        await WhenCardIsFreeAsync(() => session.DoAsync("SYST:POW:STAT 1", ct), ct);
        for (var i = 0; await session.AskAsync("SYST:POW:STAT?", ct) == Standby; i++)
        {
            if (i == 10)
            {
                throw new BoardRefusedException("to switch itself on", "it is still in standby");
            }

            await Task.Delay(BusyRetryDelay, ct);
        }

        await Task.Delay(5 * BusyRetryDelay, ct);
    }

    /// <summary>
    /// Reads the voltages of all inputs again and again. A board in standby measures none, and for an input that is off it
    /// answers 0. So this switches both on, and afterwards puts them back.
    /// </summary>
    /// <param name="inputs">How many analog inputs the board has.</param>
    /// <param name="most">After so many answers it ends by itself.</param>
    /// <param name="show">Gets the volts of each input. Null: the board has no value for it.</param>
    /// <param name="end">Ends it between two questions, so that no answer is left on the connection.</param>
    public async Task WatchInputsAsync(
        int inputs, TimeSpan every, int most, Func<IReadOnlyList<double?>, Task> show, CancellationToken end)
    {
        var wasInStandby = await session.AskAsync("SYST:POW:STAT?", CancellationToken.None) == Standby;
        (uint Before, uint Now)? switched = null;
        try
        {
            await SwitchOnAsync(CancellationToken.None);
            var before = await GetInputsAsync();
            // For 32 inputs, 1u << 32 would be 1 again.
            var all = before | (uint)((1ul << inputs) - 1);
            switched = (before, all);
            if (all != before)
            {
                await SwitchInputsAsync(all, CancellationToken.None);
                await Task.Delay(_inputDelay, CancellationToken.None);
            }

            for (var i = 0; i < most && !end.IsCancellationRequested; i++)
            {
                await show(await ReadVoltsAsync(inputs));
                await Task.Delay(every, end).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (Exception e) when (e is BoardRefusedException or BoardUnreachableException)
        {
            try
            {
                await PutBackAsync(switched, wasInStandby);
            }
            catch (Exception again) when (again is BoardRefusedException or BoardUnreachableException)
            {
                // The first failure tells more.
            }

            throw;
        }

        await PutBackAsync(switched, wasInStandby);
    }

    private async Task PutBackAsync((uint Before, uint Now)? switched, bool wasInStandby)
    {
        // Another program can have come over the other connection, the cable or the network. It streams, or chooses its inputs first.
        if (await session.AskAsync("SYST:StreamData?", CancellationToken.None) == "1")
        {
            return;
        }

        if (switched is { } inputs)
        {
            if (await GetInputsAsync() != inputs.Now)
            {
                return;
            }

            if (inputs.Before != inputs.Now)
            {
                await SwitchInputsAsync(inputs.Before, CancellationToken.None);
            }
        }

        if (wasInStandby)
        {
            await WhenCardIsFreeAsync(() => session.DoAsync("SYST:POW:STAT 0", CancellationToken.None), CancellationToken.None);
        }
    }

    private async Task<uint> GetInputsAsync()
    {
        const string Question = "ENA:VOLT:DC?";
        var answer = await session.AskAsync(Question, CancellationToken.None);
        return uint.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var mask) ? mask : throw new BoardRefusedException(Question, answer);
    }

    private Task SwitchInputsAsync(uint mask, CancellationToken ct) =>
        session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"ENA:VOLT:DC {mask}"), ct);

    private async Task<IReadOnlyList<double?>> ReadVoltsAsync(int inputs)
    {
        // The board's own voltages, for example of its battery, come after those of the inputs.
        const string Question = "MEAS:VOLT:DC?";
        var answer = await session.AskAsync(Question, CancellationToken.None);
        var values = answer.Split(',', StringSplitOptions.TrimEntries);
        if (values.Length < inputs)
        {
            throw new BoardRefusedException(Question, answer);
        }

        // Another program can have switched an input off, and the board then gives 0 for it.
        var on = await GetInputsAsync();
        return [.. values.Take(inputs).Select((value, input) => (on >> input & 1) == 0 ? null : ToVolts(value))];
    }

    /// <summary>Without decimals, the board gives whole millivolts. 9.91E+37 is its word for no value.</summary>
    private static double? ToVolts(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var millivolts) ? millivolts / 1000.0
        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var volts) && Math.Abs(volts) < 1e30 ? volts : null;

    /// <summary>
    /// Switches the WiFi module on or off. It shares a bus with the card, and on two boards the card had write errors
    /// only while the module had power. Without it, only the USB cable reaches the board.
    /// </summary>
    public async Task SetWifiPowerAsync(bool isOn, CancellationToken ct)
    {
        if (!isOn)
        {
            await SwitchOnAsync(ct);
        }

        var wanted = isOn ? "1" : "0";
        if (await session.AskAsync("SYST:COMM:LAN:POW?", ct) == wanted)
        {
            return;
        }

        // A board that has just started can refuse this for a moment.
        await WhenCardIsFreeAsync(() => session.DoAsync($"SYST:COMM:LAN:POW {wanted}", ct), ct);
        for (var i = 0; await session.AskAsync("SYST:COMM:LAN:POW?", ct) != wanted; i++)
        {
            if (i == 10)
            {
                throw new BoardRefusedException($"to switch its WiFi module {(isOn ? "on" : "off")}", "it did not change");
            }

            await Task.Delay(BusyRetryDelay, ct);
        }

        if (!isOn)
        {
            await Task.Delay(WifiOffDelay, ct);
        }
    }

    /// <summary>
    /// Starts a stream over this connection. From then on it carries samples, and no other answer. The board does
    /// not stream over WiFi while its card is on, because both share one bus.
    /// </summary>
    public async Task StartStreamAsync(RecordingRequest request, bool isUsb, CancellationToken ct)
    {
        await SwitchOnAsync(ct);
        await WhenCardIsFreeAsync(() => session.DoAsync("SYST:STOR:SD:ENA 0", ct), ct);
        await session.DoAsync($"SYST:STR:INT {(isUsb ? UsbInterface : WifiInterface)}", ct);
        await ChooseInputsAsync(request, ct);
        await session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STOR:SD:MAXS {request.Mark}"), ct);
        await session.SendAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STR:START {request.RateHz}"), ct);
    }

    public async Task StartRecordingAsync(RecordingRequest request, CancellationToken ct)
    {
        await SwitchOnAsync(ct);
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        await session.DoAsync($"SYST:STR:INT {SdInterface}", ct);
        await ChooseInputsAsync(request, ct);
        await session.DoAsync(string.Create(CultureInfo.InvariantCulture, $"SYST:STOR:SD:MAXS {request.Mark}"), ct);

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
        if (await IsStreamingAsync(false, ct))
        {
            throw new BoardRefusedException("the stop of the recording", "it still records");
        }
    }

    /// <param name="ifRefused">What to go by when the board refuses the question.</param>
    private async Task<bool> IsStreamingAsync(bool ifRefused, CancellationToken ct)
    {
        try
        {
            return await session.AskAsync("SYST:StreamData?", ct) != "0";
        }
        catch (BoardRefusedException)
        {
            return ifRefused;
        }
    }

    /// <summary>
    /// Lists the recordings on the card, without the checksum files that the board writes beside them. Over WiFi
    /// a long list can come cut off, and a board stopped answering after that. So only the user asks for it.
    /// </summary>
    public async Task<IReadOnlyList<CardFile>> ListFilesAsync(CancellationToken ct)
    {
        await session.DoAsync("SYST:STOR:SD:ENA 1", ct);
        return await WhenCardIsFreeAsync(() => ListOnceAsync(ct), ct);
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
        return await WhenCardIsFreeAsync(() => DownloadOnceAsync(path, target, progress, ct), ct);
    }

    /// <summary>
    /// The files of a recording, from the list that the board writes beside the first one. Null: there is none, as
    /// after a loss of power.
    /// </summary>
    public async Task<IReadOnlyList<NotedPart>?> GetPartsAsync(string fileName, CancellationToken ct)
    {
        using var target = new MemoryStream();
        try
        {
            await DownloadAsync(fileName + ".mfst", target, null, ct);
        }
        catch (BoardRefusedException)
        {
            return null;
        }

        var parts = new List<NotedPart>();
        foreach (var line in Encoding.ASCII.GetString(target.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(',');
            if (fields.Length < 3
                || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                || !fields[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || !uint.TryParse(fields[2][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc))
            {
                return null;
            }

            var path = fields[0].StartsWith("DAQiFi/", StringComparison.OrdinalIgnoreCase) ? fields[0]["DAQiFi/".Length..] : fields[0];
            parts.Add(new NotedPart(path, size, crc, fields.Length > 3));
        }

        return parts;
    }

    private async Task ChooseInputsAsync(RecordingRequest request, CancellationToken ct)
    {
        var mask = request.Channels.Aggregate(0u, (sum, channel) => sum | (1u << channel));
        await session.DoAsync("SYST:STR:FOR 0", ct);
        await SwitchInputsAsync(mask, ct);
        await session.DoAsync($"DIO:PORT:ENA {(request.Digital ? 1 : 0)}", ct);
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

    /// <summary>Analog inputs, and as many digital ones. Each has one bit in a number of 32 bits.</summary>
    private const int MostInputs = 32;

    private async Task<DaqifiOutMessage> GetInfoAsync(CancellationToken ct)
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

            if (shift == 0 && b == (byte)'*')
            {
                // An error in place of the state. As the length of a state, this would be only 42 bytes.
                var line = await session.ReadLineAsync(TimeSpan.FromSeconds(12), ct);
                var error = await session.EmptyErrorQueueAsync(ct);
                throw new BoardRefusedException("to tell its state", error ?? "*" + line);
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
            return info.AnalogInPortNum == 0 ? throw new BoardUnreachableException("The board sent a state without its inputs.")
                : info.AnalogInPortNum > MostInputs || info.DigitalPortNum > MostInputs
                    ? throw new BoardUnreachableException($"The board says that it has more than {MostInputs} inputs of one kind. The monitor can't use it.")
                : info;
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
