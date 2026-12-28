using System.Globalization;
using System.IO.Hashing;
using System.Text.Json;
using System.Text.RegularExpressions;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Daqifi.Monitor.Boards;

namespace Daqifi.Monitor.Recordings;

/// <summary>What the monitor knows about a recording. It is saved beside the file, because the file has no volts and no date.</summary>
public sealed record RecordingInfo
{
    public required string Name { get; init; }
    public required string CardPath { get; init; }
    public required long Size { get; init; }
    public required string Crc32 { get; init; }
    public string? Label { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset DownloadedAt { get; init; }

    /// <summary>The scaling of the board, one entry for each analog input.</summary>
    public BoardScaling? Scaling { get; init; }
}

/// <summary>The part of the board state that turns the raw numbers of a file into volts.</summary>
public sealed record BoardScaling(
    int AnalogPorts,
    int DigitalPorts,
    uint TimestampHz,
    uint FullScale,
    double[]? CalM,
    double[]? CalB,
    double[]? Range,
    double[]? InternalM)
{
    public static BoardScaling From(SdCardDeviceConfiguration c) => new(
        c.AnalogPortCount,
        c.DigitalPortCount,
        c.TimestampFrequencyHz,
        c.FullScaleCount,
        c.CalibrationValues?.Select(v => v.Slope).ToArray(),
        c.CalibrationValues?.Select(v => v.Offset).ToArray(),
        c.PortRange?.ToArray(),
        c.InternalScaleM?.ToArray());

    public SdCardDeviceConfiguration ToConfiguration() => new()
    {
        AnalogPortCount = AnalogPorts,
        DigitalPortCount = DigitalPorts,
        TimestampFrequencyHz = TimestampHz,
        DeviceSerialNumber = null,
        DevicePartNumber = null,
        FirmwareVersion = null,
        CalibrationValues = CalM is not null && CalB is not null ? CalM.Zip(CalB).ToArray() : null,
        FullScaleCount = FullScale,
        PortRange = Range,
        InternalScaleM = InternalM,
    };
}

public sealed record PreviewSeries(string Name, double?[] Low, double?[] High);

/// <summary>A picture of a recording: the lowest and the highest value of each input, in slots of equal length.</summary>
public sealed record Preview(DateTimeOffset? StartedAt, double Seconds, long Rows, string? Unit, IReadOnlyList<PreviewSeries> Series);

/// <summary>The recordings on this computer, one folder with the files as they were on the card.</summary>
public sealed partial class RecordingLibrary
{
    private const int PreviewSlots = 300;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public RecordingLibrary(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);

        // The rest of downloads that a stop of the program cut off.
        foreach (var part in Directory.EnumerateFiles(folder, "*.part"))
        {
            File.Delete(part);
        }
    }

    public string Folder { get; }

    public IReadOnlyList<RecordingInfo> List() =>
        Directory.EnumerateFiles(Folder, "*.info.json")
            .Select(ReadInfo)
            .OfType<RecordingInfo>()
            .Where(i => File.Exists(PathOf(i.Name)))
            .OrderByDescending(i => i.StartedAt ?? i.DownloadedAt)
            .ToList();

    public RecordingInfo? Find(string name) =>
        IsSafeName(name) && File.Exists(PathOf(name)) ? ReadInfo(InfoPathOf(name)) : null;

    /// <summary>Finds a recording by its name on the card, in whichever folder of the card it was.</summary>
    public RecordingInfo? FindCardName(string fileName) =>
        List().FirstOrDefault(i => i.CardPath == fileName || i.CardPath.EndsWith("/" + fileName, StringComparison.Ordinal));

    public string PathOf(string name) =>
        IsSafeName(name) ? Path.Combine(Folder, name) : throw new ArgumentException("Not the name of a recording.", nameof(name));

    /// <summary>The name of a card file on this computer. A file in a folder of the card keeps that folder in its name.</summary>
    public static string LocalName(string cardPath)
    {
        var path = cardPath.TrimStart('/');
        path = path.StartsWith("DAQiFi/", StringComparison.OrdinalIgnoreCase) ? path["DAQiFi/".Length..] : path;
        var name = UnsafeCharacter().Replace(path, "_").TrimStart('.');
        return name.Length > 0 ? name : "_";
    }

    /// <summary>Copies a file from the board. The library has it only if it arrived in full.</summary>
    public async Task<RecordingInfo> AddAsync(
        Board board,
        string cardPath,
        long? expectedSize,
        string? label,
        DateTimeOffset? startedAt,
        SdCardDeviceConfiguration configuration,
        DateTimeOffset now,
        IProgress<(long, long)>? progress,
        CancellationToken ct)
    {
        var name = LocalName(cardPath);
        var part = PathOf(name) + ".part";
        try
        {
            Downloaded result;
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                result = await board.DownloadAsync(cardPath, target, progress, ct);
            }

            if (expectedSize is { } size && result.Size != size)
            {
                throw new BoardUnreachableException(
                    string.Create(CultureInfo.InvariantCulture, $"{name} has {size} bytes on the card, but {result.Size} arrived."));
            }

            var info = new RecordingInfo
            {
                Name = name,
                CardPath = cardPath,
                Size = result.Size,
                Crc32 = result.Crc32.ToString("X8", CultureInfo.InvariantCulture),
                Label = label,
                StartedAt = startedAt ?? DateFromName(name),
                DownloadedAt = now,
                Scaling = BoardScaling.From(configuration),
            };
            File.Delete(PreviewPathOf(name));
            File.Move(part, PathOf(name), overwrite: true);
            await File.WriteAllTextAsync(InfoPathOf(name), JsonSerializer.Serialize(info, _json), ct);
            return info;
        }
        finally
        {
            File.Delete(part);
        }
    }

    /// <summary>Takes a recording that another monitor has. The library has it only if it arrived in full.</summary>
    public async Task ReceiveAsync(RecordingInfo info, Stream source, CancellationToken ct)
    {
        if (!IsSafeName(info.Name) || info.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || info.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Not the name of a recording.");
        }

        // Each transfer has its own part, because a broken one can still be open on the server.
        var part = string.Create(CultureInfo.InvariantCulture, $"{PathOf(info.Name)}.{Guid.NewGuid():N}.part");
        try
        {
            var crc = new Crc32();
            long size = 0;
            await using (var target = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[1 << 16];
                int count;
                while ((count = await source.ReadAsync(buffer, ct)) > 0)
                {
                    size += count;
                    if (size > info.Size)
                    {
                        break;
                    }

                    crc.Append(buffer.AsSpan(0, count));
                    await target.WriteAsync(buffer.AsMemory(0, count), ct);
                }
            }

            if (size != info.Size || crc.GetCurrentHashAsUInt32().ToString("X8", CultureInfo.InvariantCulture) != info.Crc32)
            {
                throw new InvalidDataException($"{info.Name} did not arrive as it was sent.");
            }

            File.Delete(PreviewPathOf(info.Name));
            File.Move(part, PathOf(info.Name), overwrite: true);
            await File.WriteAllTextAsync(InfoPathOf(info.Name), JsonSerializer.Serialize(info, _json), CancellationToken.None);
        }
        finally
        {
            File.Delete(part);
        }
    }

    public async Task WriteCsvAsync(RecordingInfo info, TextWriter writer, CancellationToken ct)
    {
        var source = await OpenAsync(info, ct);
        await new CsvExporter().ExportAsync(
            source,
            writer,
            new CsvExportOptions
            {
                UseRelativeTime = info.StartedAt is null,
                ColumnHeader = (channel, unit) => unit is null ? channel.ChannelName : $"{channel.ChannelName} ({unit})",
            },
            cancellationToken: ct);
    }

    public async Task<Preview> GetPreviewAsync(RecordingInfo info, CancellationToken ct)
    {
        var saved = PreviewPathOf(info.Name);
        if (File.Exists(saved))
        {
            await using var stream = File.OpenRead(saved);
            if (await JsonSerializer.DeserializeAsync<Preview>(stream, _json, ct) is { } known)
            {
                return known;
            }
        }

        var preview = await ReadPreviewAsync(info, ct);
        await File.WriteAllTextAsync(saved, JsonSerializer.Serialize(preview, _json), ct);
        return preview;
    }

    private async Task<Preview> ReadPreviewAsync(RecordingInfo info, CancellationToken ct)
    {
        var session = await ParseAsync(info, ct);

        // The file is read twice, first for its length in time, so that a long one does not have to be in memory.
        DateTime? first = null, last = null;
        long rows = 0;
        var width = 0;
        await foreach (var entry in session.Samples.WithCancellation(ct))
        {
            first ??= entry.Timestamp;
            last = entry.Timestamp;
            width = Math.Max(width, entry.AnalogValues.Count);
            rows++;
        }

        var seconds = first is { } a && last is { } z ? Math.Max((z - a).TotalSeconds, 0) : 0;
        var slots = (int)Math.Clamp(rows, 1, PreviewSlots);
        var low = NewSlots(width, slots);
        var high = NewSlots(width, slots);
        await foreach (var entry in session.Samples.WithCancellation(ct))
        {
            var at = seconds > 0 ? (entry.Timestamp - first!.Value).TotalSeconds / seconds : 0;
            var slot = Math.Clamp((int)(at * slots), 0, slots - 1);
            for (var i = 0; i < entry.AnalogValues.Count; i++)
            {
                var value = entry.AnalogValues[i];
                low[i][slot] = low[i][slot] is { } l ? Math.Min(l, value) : value;
                high[i][slot] = high[i][slot] is { } h ? Math.Max(h, value) : value;
            }
        }

        var names = session.AnalogChannelNumbers;
        var series = Enumerable.Range(0, width)
            .Select(i => new PreviewSeries(
                string.Create(CultureInfo.InvariantCulture, $"AI{(names is not null && i < names.Count ? names[i] : i)}"), low[i], high[i]))
            .ToList();
        return new Preview(info.StartedAt, seconds, rows, session.RawAdcCodesScaled ? "V" : null, series);
    }

    private static double?[][] NewSlots(int width, int slots) =>
        Enumerable.Range(0, width).Select(_ => new double?[slots]).ToArray();

    /// <summary>One column for each input that was recorded. AsSampleSource of Core has one for each input of the board.</summary>
    private async Task<ISampleSource> OpenAsync(RecordingInfo info, CancellationToken ct)
    {
        var session = await ParseAsync(info, ct);
        return new SdCardLogSampleSource(
            session.Samples, session.ObservedAnalogValueCount, "DAQiFi", null, session.AnalogChannelNumbers)
        {
            ValueUnit = session.RawAdcCodesScaled ? "V" : null,
        };
    }

    private Task<SdCardLogSession> ParseAsync(RecordingInfo info, CancellationToken ct) =>
        SdCardLogFile.ParseFileAsync(
            PathOf(info.Name),
            new SdCardParseOptions
            {
                SessionStartTime = info.StartedAt?.DateTime,
                ConfigurationOverride = info.Scaling?.ToConfiguration(),
            },
            ct);

    /// <summary>The app and the monitor name a file by the time of its start.</summary>
    private static DateTimeOffset? DateFromName(string name)
    {
        var match = DatedName().Match(name);
        return match.Success && DateTime.TryParseExact(
            match.Groups[1].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date)
            ? new DateTimeOffset(date)
            : null;
    }

    private static RecordingInfo? ReadInfo(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<RecordingInfo>(File.ReadAllText(path), _json);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    private static bool IsSafeName(string name) =>
        name.Length is > 0 and < 200 && name[0] != '.' && !UnsafeCharacter().IsMatch(name);

    private string InfoPathOf(string name) => PathOf(name) + ".info.json";

    private string PreviewPathOf(string name) => PathOf(name) + ".preview.json";

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacter();

    [GeneratedRegex(@"^log_(\d{8}_\d{6})\.bin$", RegexOptions.IgnoreCase)]
    private static partial Regex DatedName();
}
