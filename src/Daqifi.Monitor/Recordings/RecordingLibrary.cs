using System.Globalization;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Daqifi.Core.Communication.Messages;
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

    /// <summary>The time of the first sample. Null: only the time of the start is known, or nothing for a later file of a recording.</summary>
    public DateTimeOffset? FirstSampleAt { get; init; }

    /// <summary>The best that is known for the time of the first sample.</summary>
    [JsonIgnore]
    public DateTimeOffset? SamplesFrom => FirstSampleAt ?? StartedAt;

    /// <summary>The month in which it began, by the clock where it was recorded: 2026-07.</summary>
    [JsonIgnore]
    public string Month => (StartedAt ?? DownloadedAt).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>The recording that this file is a part of, by the name of its first file. Null for a file that another program made.</summary>
    public string? Recording { get; init; }

    /// <summary>Whether the board sent it here while it measured, without its card.</summary>
    public bool IsLive { get; init; }

    public int? RateHz { get; init; }

    /// <summary>How many samples the board counted for the whole recording. Null: its counters are lost.</summary>
    public long? Counted { get; init; }

    /// <summary>What went wrong while the board recorded it.</summary>
    public IReadOnlyList<string> Faults { get; init; } = [];

    /// <summary>What the check of the recording found. Null: not checked yet.</summary>
    public RecordingHealth? Health { get; init; }

    /// <summary>The scaling of the board, one entry for each analog input.</summary>
    public BoardScaling? Scaling { get; init; }

    /// <summary>The sensors on its inputs, as they were at the start of the file.</summary>
    public IReadOnlyList<Sensor> Sensors { get; init; } = [];

    /// <summary>The board that made it. Null: another program started the file, or an older version brought it.</summary>
    public RecordedBy? Board { get; init; }

    /// <summary>A name can come again with another recording. The bytes tell.</summary>
    public bool IsSameFileAs(RecordingInfo other) => (Name, Size, Crc32) == (other.Name, other.Size, other.Crc32);
}

/// <summary>The board that made a recording. It is for the owner only, so no shared page has it.</summary>
public sealed record RecordedBy(string Model, string Serial, string Firmware);

[JsonConverter(typeof(JsonStringEnumConverter<HealthState>))]
public enum HealthState
{
    /// <summary>Nobody can say if samples are missing.</summary>
    Unknown,
    Complete,
    Gaps,
}

public sealed record RecordingHealth(HealthState State, string? Text = null);

/// <summary>What the monitor knows of a recording before its files come: who asked for it, and how it went.</summary>
public sealed record RecordingOrigin(string Recording, int RateHz, string? Label, DateTimeOffset? StartedAt, long? Counted, IReadOnlyList<string> Faults)
{
    public DateTimeOffset? FirstSampleAt { get; init; }
    public IReadOnlyList<Sensor> Sensors { get; init; } = [];
    public RecordedBy? Board { get; init; }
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

    /// <summary>The voltage for a raw number, by the rule of Daqifi.Core for a file. Null: the board did not tell its full scale.</summary>
    public double? ToVolts(int input, int raw)
    {
        double Of(double[]? values, double other) => input < values?.Length ? values[input] : other;
        return FullScale == 0 ? null : (raw / (double)FullScale * Of(Range, 1) * Of(CalM, 1) * Of(InternalM, 1)) + Of(CalB, 0);
    }
}

/// <summary>One moment of a recording.</summary>
/// <param name="Digital">One bit for each of the digital inputs. Null: the file has none.</param>
public sealed record Sample(DateTimeOffset At, IReadOnlyList<(int Input, double Volts)> Volts, uint? Digital, int DigitalInputs);

public sealed record PreviewSeries(string Name, double?[] Low, double?[] High)
{
    /// <summary>The unit of a sensor. Null: that of the whole preview.</summary>
    public string? Unit { get; init; }

    /// <summary>The input of a sensor and its setup, in words.</summary>
    public string? Note { get; init; }
}

/// <summary>A picture of a recording: the lowest and the highest value of each input, in slots of equal length.</summary>
public sealed record Preview(DateTimeOffset? StartedAt, double Seconds, long Rows, string? Unit, IReadOnlyList<PreviewSeries> Series);

/// <param name="Mark">Another list has another mark.</param>
public sealed record RecordingList(string Mark, IReadOnlyList<RecordingInfo> Recordings);

/// <summary>The recordings on this computer, one folder with the files as they were on the card.</summary>
public sealed partial class RecordingLibrary
{
    private const int PreviewSlots = 300;
    private const string LiveEnd = ".live";
    private const string InfoEnd = ".info.json";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Held while a file and its info change or are compared, so that they always belong together. Never held for the length of a file.</summary>
    private readonly Lock _pairs = new();

    /// <summary>Two starts of the program never give the same mark to different lists.</summary>
    private readonly string _opened = Guid.NewGuid().ToString("N");

    /// <summary>How often this program has written an info.</summary>
    private long _saves;

    // What the last look read. Each look puts a new one in its place, so that several can run at the same time.
    private volatile Dictionary<string, (DateTime WrittenAt, RecordingInfo Info)> _known = [];
    private volatile RecordingList? _last;

    public RecordingLibrary(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);

        // The rest of downloads that a stop of the program cut off.
        foreach (var part in Directory.EnumerateFiles(folder, "*.part"))
        {
            File.Delete(part);
        }

        // Recordings that ran while the computer stopped. All that arrived is in them.
        foreach (var live in Directory.EnumerateFiles(folder, "*" + LiveEnd))
        {
            FinishLive(Path.GetFileName(live)[..^LiveEnd.Length], "The monitor stopped during this recording, so its end is missing.");
        }
    }

    public string Folder { get; }

    /// <summary>How many bytes this program can still write here.</summary>
    public long FreeSpace()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DriveInfo(Folder).AvailableFreeSpace;
        }

        // DriveInfo takes only a drive letter there. The folder can be on another computer, or on a disk without a letter.
        return GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(Folder) + Path.DirectorySeparatorChar, out var free, out _, out _)
            ? (long)Math.Min(free, long.MaxValue)
            : throw new IOException(Marshal.GetLastPInvokeErrorMessage());
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out ulong free, out ulong total, out ulong allFree);

    /// <summary>The free space for the page. Null: the system does not tell it.</summary>
    public long? KnownFreeSpace()
    {
        try
        {
            return FreeSpace();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<RecordingInfo> List() => Look().Recordings;

    /// <summary>
    /// The recordings, and a mark that changes with them. It reads only what changed since the last look, because the page
    /// asks every 5 seconds, and a year with a file each hour is 8,760 files.
    /// </summary>
    public RecordingList Look()
    {
        var saves = Volatile.Read(ref _saves);
        var files = new DirectoryInfo(Folder).EnumerateFiles().ToDictionary(f => f.Name, StringComparer.Ordinal);
        var infos = files.Values.Where(f => f.Name.EndsWith(InfoEnd, StringComparison.Ordinal) && files.ContainsKey(f.Name[..^InfoEnd.Length]))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => (File: f, WrittenAt: f.LastWriteTimeUtc))
            .ToList();
        var mark = new XxHash128();
        foreach (var (file, writtenAt) in infos)
        {
            mark.Append(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{file.Name}/{writtenAt.Ticks}/")));
        }

        mark.Append(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{_opened}/{saves}")));
        var now = Convert.ToHexString(mark.GetCurrentHash());
        if (_last is { } last && last.Mark == now)
        {
            return last;
        }

        // A file can change twice within one step of the clock of its disk, which is 2 seconds on some. A young one is read again.
        var settled = DateTime.UtcNow - TimeSpan.FromSeconds(3);
        var known = _known;
        var next = new Dictionary<string, (DateTime WrittenAt, RecordingInfo Info)>(infos.Count, StringComparer.Ordinal);
        var recordings = new List<RecordingInfo>(infos.Count);
        var isSettled = true;
        foreach (var (file, writtenAt) in infos)
        {
            var info = known.TryGetValue(file.Name, out var before) && before.WrittenAt == writtenAt ? before.Info : ReadInfo(file.FullName);
            if (info is null)
            {
                // Another program can hold the file for a moment. The list without it must not have the mark of the whole one.
                mark.Append(Encoding.UTF8.GetBytes("/unread/" + file.Name));
                isSettled = false;
                continue;
            }

            if (files.ContainsKey(info.Name))
            {
                recordings.Add(info);
            }

            if (writtenAt < settled)
            {
                next[file.Name] = (writtenAt, info);
            }
            else
            {
                isSettled = false;
            }
        }

        var list = new RecordingList(Convert.ToHexString(mark.GetCurrentHash()), recordings.OrderByDescending(i => i.StartedAt ?? i.DownloadedAt).ToList());
        _known = next;
        _last = isSettled ? list : null;
        return list;
    }

    public RecordingInfo? Find(string name) =>
        IsSafeName(name) && File.Exists(PathOf(name)) ? ReadInfo(InfoPathOf(name)) : null;

    /// <summary>Finds a recording by its name on the card, in whichever folder of the card it was.</summary>
    public RecordingInfo? FindCardName(string fileName) =>
        List().FirstOrDefault(i => i.CardPath == fileName || i.CardPath.EndsWith("/" + fileName, StringComparison.Ordinal));

    /// <summary>Whether a recording, or one of its parts, has this name, also one that still runs.</summary>
    public bool Has(string recording) =>
        File.Exists(PathOf(recording)) || File.Exists(PathOf(recording) + LiveEnd) || File.Exists(InfoPathOf(recording))
        || FindCardName(recording) is not null || List().Any(i => i.Recording == recording);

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

    /// <summary>
    /// Copies a file from the board. The library has it only if it arrived in full. Null: the file is empty, as the
    /// first one is when the card fails at once.
    /// </summary>
    public async Task<RecordingInfo?> AddAsync(
        Board board,
        string cardPath,
        long? expectedSize,
        RecordingOrigin? origin,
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

                // The monitor never asks for this file again, so it has to be on the disk before that is noted.
                target.Flush(flushToDisk: true);
            }

            if (expectedSize is { } size && result.Size != size)
            {
                throw new BoardUnreachableException(
                    string.Create(CultureInfo.InvariantCulture, $"{name} has {size} bytes on the card, but {result.Size} arrived."));
            }

            if (result.Size == 0)
            {
                return null;
            }

            var info = new RecordingInfo
            {
                Name = name,
                CardPath = cardPath,
                Size = result.Size,
                Crc32 = result.Crc32.ToString("X8", CultureInfo.InvariantCulture),
                Label = origin?.Label,
                StartedAt = origin?.StartedAt ?? DateFromName(name),
                FirstSampleAt = origin?.FirstSampleAt,
                DownloadedAt = now,
                // A file that version 0.1.1 started has no rate, and without it there is no check.
                Recording = origin is { RateHz: > 0 } ? origin.Recording : null,
                RateHz = origin?.RateHz,
                Counted = origin?.Counted,
                Faults = origin?.Faults ?? [],
                Scaling = BoardScaling.From(configuration),
                Sensors = origin?.Sensors ?? [],
                Board = origin?.Board,
            };
            Put(part, info);
            return info;
        }
        finally
        {
            File.Delete(part);
        }
    }

    /// <summary>
    /// Moves a file that arrived to its place. Its info goes first and comes last, so that the info of an earlier file
    /// of this name never stands beside the bytes of the new one, also when the program stops in between.
    /// </summary>
    private void Put(string part, RecordingInfo info)
    {
        lock (_pairs)
        {
            if (ReadInfo(InfoPathOf(info.Name)) is { } before)
            {
                File.Delete(InfoPathOf(info.Name));
                File.Delete(PreviewPathOf(before));
            }

            File.Move(part, PathOf(info.Name), overwrite: true);
            SaveInfo(info);
        }
    }

    /// <summary>
    /// Deletes exactly this recording, and nothing if another one has its name now. The samples go first: if the program
    /// stops in between, no large file is left that the page does not show.
    /// </summary>
    /// <param name="stamp">Of the file that the owner saw, from <see cref="StampOf"/>.</param>
    /// <returns>False: it is not that file any more.</returns>
    public bool Delete(RecordingInfo info, string stamp)
    {
        lock (_pairs)
        {
            if (Find(info.Name) is not { } now || !now.IsSameFileAs(info) || StampOf(now) != stamp)
            {
                return false;
            }

            File.Delete(PathOf(now.Name));
            File.Delete(PreviewPathOf(now));
            File.Delete(InfoPathOf(now.Name));
            Interlocked.Increment(ref _saves);
            return true;
        }
    }

    /// <summary>
    /// The size and the times of the file itself, a quick look whether somebody has replaced or changed it. A program that
    /// puts the old times back is found by <see cref="IsIntactAsync"/> only. Null: it has not the size with which it came, or it is gone.
    /// </summary>
    public string? StampOf(RecordingInfo info)
    {
        var file = new FileInfo(PathOf(info.Name));
        return file.Exists && file.Length == info.Size
            ? string.Create(CultureInfo.InvariantCulture, $"{file.Length}/{file.LastWriteTimeUtc.Ticks}/{file.CreationTimeUtc.Ticks}") : null;
    }

    /// <summary>Reads the whole file. False: its bytes are not those that came.</summary>
    /// <param name="read">Gets the number of bytes after each piece.</param>
    /// <exception cref="FileNotFoundException">The recording is gone, or another one has its name now.</exception>
    public async Task<bool> IsIntactAsync(RecordingInfo info, Func<int, Task> read, CancellationToken ct)
    {
        await using var file = OpenFile(info);
        return await CopyAsync(info, file, Stream.Null, ct, read);
    }

    /// <summary>Whether this is a file of the recording by its name on the card, also if the owner copied it alone: log_….bin, log_…-1.bin and so on.</summary>
    public static bool IsFileOf(RecordingInfo info, string recording)
    {
        var name = info.CardPath.Length > 0 ? info.CardPath[(info.CardPath.LastIndexOf('/') + 1)..] : info.Name;
        return info.Recording == recording || PartNumber().Replace(name, ".bin").Equals(recording, StringComparison.OrdinalIgnoreCase)
            || name.Equals(recording, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opens the file of exactly this recording. If another one takes its name later, the open file stays what it was.</summary>
    /// <exception cref="FileNotFoundException">The recording is gone, or another one has its name now.</exception>
    internal FileStream OpenFile(RecordingInfo info)
    {
        lock (_pairs)
        {
            if (ReadInfo(InfoPathOf(info.Name)) is { } now && now.IsSameFileAs(info))
            {
                return new FileStream(PathOf(info.Name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, useAsync: true);
            }
        }

        throw new FileNotFoundException($"{info.Name} is not here any more.");
    }

    /// <summary>Where a recording that comes live is written. It counts as a recording after <see cref="FinishLive"/>.</summary>
    public string BeginLive(RecordingOrigin origin, SdCardDeviceConfiguration configuration, DateTimeOffset now)
    {
        if (Has(origin.Recording))
        {
            throw new InvalidOperationException($"There is a recording {origin.Recording} already.");
        }

        var info = new RecordingInfo
        {
            Name = origin.Recording,
            CardPath = "",
            Size = 0,
            Crc32 = "",
            Label = origin.Label,
            StartedAt = origin.StartedAt,
            DownloadedAt = now,
            Recording = origin.Recording,
            RateHz = origin.RateHz,
            IsLive = true,
            Scaling = BoardScaling.From(configuration),
            Sensors = origin.Sensors,
            Board = origin.Board,
        };
        lock (_pairs)
        {
            SaveInfo(info);
        }

        return PathOf(info.Name) + LiveEnd;
    }

    /// <summary>
    /// Makes a recording of the samples that came. It can be tried again after the disk took no file: the info has its place
    /// first, and the samples move last.
    /// </summary>
    public RecordingInfo? FinishLive(string name, string? fault, DateTimeOffset? firstSampleAt = null)
    {
        var live = PathOf(name) + LiveEnd;
        if (!File.Exists(live) && File.Exists(PathOf(name)))
        {
            return ReadInfo(InfoPathOf(name));
        }

        if (!File.Exists(live) || ReadInfo(InfoPathOf(name)) is not { } info)
        {
            File.Delete(InfoPathOf(name));
            return null;
        }

        if (info.Crc32.Length > 0)
        {
            // Only the move is left. What ended the recording is in the info already.
            lock (_pairs)
            {
                File.Move(live, PathOf(name), overwrite: false);
                Interlocked.Increment(ref _saves);
            }

            return info;
        }

        var crc = new Crc32();
        using (var file = File.OpenRead(live))
        {
            crc.Append(file);
        }

        info = info with
        {
            Size = new FileInfo(live).Length,
            Crc32 = crc.GetCurrentHashAsUInt32().ToString("X8", CultureInfo.InvariantCulture),
            FirstSampleAt = firstSampleAt?.ToOffset(info.StartedAt?.Offset ?? TimeSpan.Zero),
            Faults = fault is null ? info.Faults : [.. info.Faults, fault],
        };
        lock (_pairs)
        {
            SaveInfo(info);
            File.Move(live, PathOf(name), overwrite: false);
        }

        return info;
    }

    /// <summary>
    /// Reads the files of a recording, and says if samples are missing. The clock of the board shows a gap inside of a
    /// file. Its counter shows what is missing at the end, or between two files.
    /// </summary>
    public async Task<RecordingHealth> CheckAsync(string recording, bool isWhole, CancellationToken ct)
    {
        var parts = List().Where(i => i.Recording == recording).OrderBy(PartOf).ToList();

        // A large recording takes long to read. So a disk that can't keep the result has to say so first.
        foreach (var part in parts)
        {
            SetHealth(part, part.Health);
        }

        long rows = 0, missing = 0;
        string? unreadable = null;
        (int Part, uint Stamp)? end = null;
        foreach (var part in parts)
        {
            try
            {
                var step = TimeSpan.FromSeconds(1.0 / part.RateHz!.Value);
                var clock = await ReadClockAsync(part, distance =>
                {
                    rows++;
                    missing += MissingIn(distance, step);
                }, ct);
                if (clock is null)
                {
                    continue;
                }

                // The clock of the board goes on between two files.
                if (end is { } other && other.Part + 1 == PartOf(part))
                {
                    missing += MissingIn(PauseBetween(other.Stamp, clock.Start, clock.TicksPerSecond), step);
                }

                end = (PartOf(part), clock.End);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                unreadable = $"{part.Name} can't be read.";
            }
        }

        var health = Judge(parts, isWhole, rows, missing, unreadable);
        foreach (var part in parts)
        {
            SetHealth(part, health);
        }

        await PlacePartsAsync(recording, ct);
        return health;
    }

    /// <summary>What the samples of a recording, and the faults noted while it ran, say about it.</summary>
    /// <param name="rows">The samples that could be read, in all files.</param>
    /// <param name="missing">The samples that are missing between them.</param>
    /// <param name="unreadable">What to say about a file that can't be read, or null.</param>
    private static RecordingHealth Judge(IReadOnlyList<RecordingInfo> parts, bool isWhole, long rows, long missing, string? unreadable)
    {
        var first = parts[0];
        if (isWhole && first.Counted is { } counted)
        {
            // The board counts a sample a moment before it writes it. A second at the end is not a gap.
            var atEnd = counted - rows - missing;
            missing += atEnd > Math.Max(2, first.RateHz!.Value) ? atEnd : 0;
        }

        var faults = parts.SelectMany(p => p.Faults).Append(unreadable).OfType<string>().Distinct().ToList();
        if (missing > 0)
        {
            faults.Insert(0, string.Create(CultureInfo.InvariantCulture, $"{missing} of {rows + missing} samples are missing."));
        }

        return faults.Count > 0 ? new RecordingHealth(HealthState.Gaps, string.Join(' ', faults))
            : !isWhole ? new RecordingHealth(HealthState.Unknown, "Some of its files are still on the SD card.")
            : rows > 0 && (first.IsLive || first.Counted is not null) ? new RecordingHealth(HealthState.Complete)
            : new RecordingHealth(HealthState.Unknown, "The board has no counters of it any more, so the monitor can't tell if the end is missing.");
    }

    /// <summary>The clock of the board in one file: the stamps of its first and its last sample, and the time between them.</summary>
    private sealed record PartClock(uint Start, TimeSpan Length, uint TicksPerSecond)
    {
        /// <summary>The clock begins again after 2^32 ticks.</summary>
        public uint End => unchecked(Start + (uint)(ulong)(Length.TotalSeconds * TicksPerSecond));
    }

    /// <summary>Reads a whole file for its clock. Null: it has no sample, or no clock.</summary>
    /// <param name="onSample">Gets the time since the sample before, for each sample. Zero for the first one.</param>
    private async Task<PartClock?> ReadClockAsync(RecordingInfo part, Action<TimeSpan>? onSample, CancellationToken ct)
    {
        await using var file = OpenFile(part);
        var session = await ParseAsync(part, file, ct);
        DateTime? first = null, last = null;
        await foreach (var entry in session.Samples.WithCancellation(ct))
        {
            onSample?.Invoke(entry.Timestamp - (last ?? entry.Timestamp));
            first ??= entry.Timestamp;
            last = entry.Timestamp;
        }

        return last is { } end && session.TimestampFrequencyHz != 0 && FirstStampOf(part) is { } start
            ? new PartClock(start, end - first!.Value, session.TimestampFrequencyHz)
            : null;
    }

    /// <summary>How many samples are missing between two that are this far apart.</summary>
    internal static long MissingIn(TimeSpan distance, TimeSpan step) => distance / step is > 1.5 and var steps ? (long)Math.Round(steps) - 1 : 0;

    private static TimeSpan PauseBetween(uint end, uint next, uint ticksPerSecond) =>
        TimeSpan.FromSeconds(unchecked(next - end) / (double)ticksPerSecond);

    /// <summary>
    /// Finds the time of the first sample of each later file, from the stamps at the end of the file before it and at its
    /// own start. The clock of the board goes on between two files, also if samples are lost there.
    /// </summary>
    public async Task PlacePartsAsync(string recording, CancellationToken ct)
    {
        var parts = List().Where(i => i.Recording == recording).OrderBy(PartOf).ToList();
        for (var i = 1; i < parts.Count; i++)
        {
            var (before, part) = (parts[i - 1], parts[i]);
            if (part.SamplesFrom is not null)
            {
                continue;
            }

            if (before.SamplesFrom is not { } from || PartOf(part) != PartOf(before) + 1)
            {
                return;
            }

            try
            {
                if (await ReadClockAsync(before, null, ct) is not { } clock || FirstStampOf(part) is not { } next)
                {
                    return;
                }

                parts[i] = part with { FirstSampleAt = from + clock.Length + PauseBetween(clock.End, next, clock.TicksPerSecond) };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The check has said already that it can't be read.
                return;
            }

            lock (_pairs)
            {
                if (Find(part.Name) is { } now && now.IsSameFileAs(part))
                {
                    SaveInfo(now with { FirstSampleAt = parts[i].FirstSampleAt });
                }
            }
        }
    }

    /// <summary>0 for the first file of a recording, 1 for log_…-1.bin, and so on.</summary>
    private static int PartOf(RecordingInfo info) =>
        info.Name.EndsWith(info.Recording!, StringComparison.Ordinal) ? 0
        : PartNumber().Match(info.Name) is { Success: true } match ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
        : 0;

    /// <summary>The stamp of the first sample, as the board wrote it.</summary>
    private uint? FirstStampOf(RecordingInfo info)
    {
        using var file = OpenFile(info);
        while (file.Position < file.Length)
        {
            var message = DaqifiOutMessage.Parser.ParseDelimitedFrom(file);
            if (message.MsgTimeStamp != 0 && (message.AnalogInData.Count > 0 || message.DigitalData.Length > 0))
            {
                return message.MsgTimeStamp;
            }
        }

        return null;
    }

    /// <summary>The samples of a file with their times.</summary>
    public async IAsyncEnumerable<Sample> ReadAsync(RecordingInfo info, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var file = OpenFile(info);
        var session = await ParseAsync(info, file, ct);
        if (!session.RawAdcCodesScaled)
        {
            throw new InvalidDataException("Its numbers can't be turned into volts.");
        }

        var from = info.SamplesFrom ?? throw new InvalidDataException("Its time is not known.");
        var digitalInputs = info.Scaling?.DigitalPorts ?? 0;
        await foreach (var entry in session.Samples.WithCancellation(ct))
        {
            // Both lists have the numbers of the inputs themselves, in the order of the voltages.
            var inputs = entry.AnalogChannelNumbers ?? session.AnalogChannelNumbers;
            var analog = new (int, double)[entry.AnalogValues.Count];
            for (var i = 0; i < analog.Length; i++)
            {
                analog[i] = (inputs is not null && i < inputs.Count ? inputs[i] : i, entry.AnalogValues[i]);
            }

            // Not by the local time itself: an hour of it comes twice in autumn.
            yield return new Sample(from + (entry.Timestamp - from.DateTime), analog, entry.HasDigitalData ? entry.DigitalData : null, digitalInputs);
        }
    }

    /// <summary>The next check looks at this recording again, because more of it is known now.</summary>
    public void ForgetHealth(string recording)
    {
        foreach (var part in List().Where(i => i.Recording == recording && i.Health is not null))
        {
            SetHealth(part, null);
        }
    }

    /// <summary>Takes over what another monitor found out about a recording that is here already.</summary>
    public void TakeHealth(string name, long size, string crc32, RecordingHealth health)
    {
        if (Find(name) is { } info && info.Size == size && info.Crc32 == crc32 && info.Health != health)
        {
            SetHealth(info, health);
        }
    }

    /// <summary>Nothing happens if another recording has the name by now.</summary>
    private void SetHealth(RecordingInfo info, RecordingHealth? health)
    {
        lock (_pairs)
        {
            if (Find(info.Name) is { } now && now.IsSameFileAs(info))
            {
                SaveInfo(now with { Health = health });
            }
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
            await using (var target = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                if (!await CopyAsync(info, source, target, ct))
                {
                    throw new InvalidDataException($"{info.Name} did not arrive as it was sent.");
                }
            }

            Put(part, info);
        }
        finally
        {
            File.Delete(part);
        }
    }

    /// <summary>Copies the bytes of a recording. False: they are not those that its info names.</summary>
    private static async Task<bool> CopyAsync(
        RecordingInfo info, Stream source, Stream target, CancellationToken ct, Func<int, Task>? read = null)
    {
        var crc = new Crc32();
        long size = 0;
        var buffer = new byte[1 << 16];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            size += count;
            if (size > info.Size)
            {
                return false;
            }

            crc.Append(buffer.AsSpan(0, count));
            await target.WriteAsync(buffer.AsMemory(0, count), ct);
            if (read is not null)
            {
                await read(count);
            }
        }

        return size == info.Size && crc.GetCurrentHashAsUInt32().ToString("X8", CultureInfo.InvariantCulture) == info.Crc32;
    }

    public async Task WriteCsvAsync(RecordingInfo info, TextWriter writer, CancellationToken ct)
    {
        await using var file = OpenFile(info);
        var source = new SensorSampleSource(await OpenAsync(info, file, ct), info.Sensors);
        if (source.Titles.Any(t => !Ascii.IsValid(t)))
        {
            // Without this mark, Excel shows other characters in place of a degree sign.
            await writer.WriteAsync('\uFEFF');
        }

        await new CsvExporter().ExportAsync(
            source,
            writer,
            new CsvExportOptions
            {
                UseRelativeTime = info.SamplesFrom is null,

                // The offset of the recording, and not that of this computer: a server is often in another zone.
                TimeZone = info.SamplesFrom is { Offset: var offset } ? TimeZoneInfo.CreateCustomTimeZone("recording", offset, null, null) : null,
                ColumnHeader = (channel, unit) => source.TitleOf(channel) is { } title ? title : unit is null ? channel.ChannelName : $"{channel.ChannelName} ({unit})",
            },
            cancellationToken: ct);
    }

    public IReadOnlyList<RecordingInfo> InMonth(string month) => List().Where(r => r.Month == month).Reverse().ToList();

    /// <summary>
    /// Writes the original files and their infos into one ZIP. It ends with the list of its files, and without that list no
    /// program opens it. So the list comes only after every file went in whole.
    /// </summary>
    public async Task WriteZipAsync(IReadOnlyList<RecordingInfo> recordings, Stream target, CancellationToken ct)
    {
        var zip = await ZipArchive.CreateAsync(target, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        foreach (var info in recordings)
        {
            await using (var file = OpenFile(info))
            {
                await using var entry = await NewEntry(info.Name).OpenAsync(ct);

                // It looks at the bytes that went in, because another program can change the file at any moment.
                if (!await CopyAsync(info, file, entry, ct))
                {
                    throw new InvalidDataException($"{info.Name} is not as it arrived.");
                }
            }

            await using var about = await NewEntry(info.Name + InfoEnd).OpenAsync(ct);
            await JsonSerializer.SerializeAsync(about, info, _json, ct);

            ZipArchiveEntry NewEntry(string name)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                var at = info.StartedAt ?? info.DownloadedAt;
                if (at.Year is >= 1980 and < 2108)
                {
                    entry.LastWriteTime = at;
                }

                return entry;
            }
        }

        await zip.DisposeAsync();
    }

    public async Task<Preview> GetPreviewAsync(RecordingInfo info, CancellationToken ct)
    {
        var saved = PreviewPathOf(info);
        try
        {
            await using var stream = File.OpenRead(saved);
            if (await JsonSerializer.DeserializeAsync<Preview>(stream, _json, ct) is { Series: { } series } known
                && series.All(s => s is { Name: not null, Low: not null, High: not null }))
            {
                return known;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // None yet, or a broken one. It is made again from the recording.
        }

        var preview = await ReadPreviewAsync(info, ct);
        try
        {
            SafeFile.Replace(saved, stream => JsonSerializer.Serialize(stream, preview, _json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The disk is full, or takes no files. The owner still sees the chart, and the next look makes it again.
        }

        return preview;
    }

    private async Task<Preview> ReadPreviewAsync(RecordingInfo info, CancellationToken ct)
    {
        await using var file = OpenFile(info);
        var session = await ParseAsync(info, file, ct);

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
        var names = session.AnalogChannelNumbers;
        var inputs = Enumerable.Range(0, width).Select(i => names is not null && i < names.Count ? names[i] : i).ToList();
        var sensors = inputs.Select(i => session.RawAdcCodesScaled ? info.Sensors.FirstOrDefault(s => s.Input == i) : null).ToList();
        var low = NewSlots(width, slots);
        var high = NewSlots(width, slots);
        await foreach (var entry in session.Samples.WithCancellation(ct))
        {
            var at = seconds > 0 ? (entry.Timestamp - first!.Value).TotalSeconds / seconds : 0;
            var slot = Math.Clamp((int)(at * slots), 0, slots - 1);
            for (var i = 0; i < entry.AnalogValues.Count; i++)
            {
                // Each value, and not only the lowest and the highest: a thermistor turns them around.
                if ((sensors[i] is { } sensor ? sensor.ToValue(entry.AnalogValues[i]) : entry.AnalogValues[i]) is not { } value)
                {
                    continue;
                }

                low[i][slot] = low[i][slot] is { } l ? Math.Min(l, value) : value;
                high[i][slot] = high[i][slot] is { } h ? Math.Max(h, value) : value;
            }
        }

        var series = Enumerable.Range(0, width)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"AI{inputs[i]}") is var input && sensors[i] is { } sensor
                ? new PreviewSeries(sensor.Name, low[i], high[i]) { Unit = sensor.Unit, Note = $"{input}: {sensor.Text}" }
                : new PreviewSeries(input, low[i], high[i]))
            .ToList();
        return new Preview(info.StartedAt, seconds, rows, session.RawAdcCodesScaled ? "V" : null, series);
    }

    private static double?[][] NewSlots(int width, int slots) =>
        Enumerable.Range(0, width).Select(_ => new double?[slots]).ToArray();

    /// <summary>One column for each input that was recorded. AsSampleSource of Core has one for each input of the board.</summary>
    private static async Task<ISampleSource> OpenAsync(RecordingInfo info, FileStream file, CancellationToken ct)
    {
        var session = await ParseAsync(info, file, ct);
        return new SdCardLogSampleSource(
            session.Samples, session.ObservedAnalogValueCount, "DAQiFi", null, session.AnalogChannelNumbers)
        {
            ValueUnit = session.RawAdcCodesScaled ? "V" : null,
        };
    }

    private static Task<SdCardLogSession> ParseAsync(RecordingInfo info, FileStream file, CancellationToken ct) =>
        SdCardLogFile.ParseAsync(
            file,
            info.Name,
            new SdCardParseOptions
            {
                SessionStartTime = info.SamplesFrom?.DateTime,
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

    /// <summary>Call it with <see cref="_pairs"/> held.</summary>
    private void SaveInfo(RecordingInfo info)
    {
        SafeFile.Replace(InfoPathOf(info.Name), stream => JsonSerializer.Serialize(stream, info, _json));
        Interlocked.Increment(ref _saves);
    }

    private string InfoPathOf(string name) => PathOf(name) + InfoEnd;

    // With the checksum, so that a picture of an earlier file of this name is never taken for this one.
    private string PreviewPathOf(RecordingInfo info) => $"{PathOf(info.Name)}.{info.Crc32}.preview.json";

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacter();

    [GeneratedRegex(@"^log_(\d{8}_\d{6})\.bin$", RegexOptions.IgnoreCase)]
    private static partial Regex DatedName();

    [GeneratedRegex(@"-(\d{1,6})\.bin$", RegexOptions.IgnoreCase)]
    private static partial Regex PartNumber();
}
