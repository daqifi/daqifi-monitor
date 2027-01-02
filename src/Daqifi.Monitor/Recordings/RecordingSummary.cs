using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace Daqifi.Monitor.Recordings;

/// <summary>What a report is about: one recording by the name of its file, or all in a time.</summary>
/// <param name="Name">Null: all between the two times.</param>
/// <param name="Label">Only the recordings that the owner gave this name. Null: all.</param>
public sealed record ReportScope(string? Name, DateTimeOffset? From = null, DateTimeOffset? To = null, string? Label = null);

/// <summary>One file of a report, as it is on the disk now.</summary>
/// <param name="Sha256">Null: the file can't be read.</param>
/// <param name="Problem">What the reader has to know about it, or null.</param>
public sealed record SummaryFile(RecordingInfo Info, string? Sha256, string? Problem)
{
    /// <summary>The first and the last sample that the report takes from it. Null: none.</summary>
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }

    public bool IsComplete => Problem is null && Info.Health is { State: HealthState.Complete };
}

/// <summary>One input with the same sensor during the whole recording. After a change of the sensor, a new one begins.</summary>
public sealed record SummaryChannel(int Input, Sensor? Sensor, long Count, long WithoutValue, double? Lowest, DateTimeOffset LowestAt,
    double? Highest, DateTimeOffset HighestAt, double? Mean, double?[] Low, double?[] High)
{
    public string Name => Sensor?.Name ?? string.Create(CultureInfo.InvariantCulture, $"AI{Input}");
    public string Unit => Sensor?.Unit ?? "V";
}

/// <param name="Missing">So many samples of a recording are lost. 0: no recording ran, for example while the monitor collected a file.</param>
public sealed record SummaryGap(DateTimeOffset From, DateTimeOffset To, long Missing);

/// <summary>
/// Everything that a report says: all its files, read once, in the order of their times. A month does not fit in memory, so
/// each picture has a fixed number of slots, and a slot gets longer when the time does not fit.
/// </summary>
public sealed class RecordingSummary
{
    public const int Slots = 720;

    /// <summary>So many gaps have their own line: the longest ones. The report counts the others.</summary>
    public const int ListedGaps = 20;

    private readonly Dictionary<(int, Sensor?), Builder> _builders = [];
    private readonly List<Builder> _order = [];
    private readonly List<SummaryGap> _gaps = [];
    private RecordingInfo? _last;
    private TimeSpan _slot;

    private RecordingSummary(ReportScope scope, int rateHz) => (Scope, _slot) = (scope, TimeSpan.FromSeconds(2.0 / Math.Max(1, rateHz)));

    /// <summary>What the owner asked for.</summary>
    public ReportScope Scope { get; }
    public DateTimeOffset? From { get; private set; }
    public DateTimeOffset? To { get; private set; }
    public long Rows { get; private set; }
    public bool HasDigital { get; private set; }
    public IReadOnlyList<SummaryFile> Files { get; private set; } = [];
    public IReadOnlyList<SummaryChannel> Channels { get; private set; } = [];

    /// <summary>The longest ones, in the order of their times.</summary>
    public IReadOnlyList<SummaryGap> Gaps { get; private set; } = [];
    public long GapCount { get; private set; }

    /// <summary>The time without samples, of all gaps.</summary>
    public TimeSpan GapTime { get; private set; }
    public long Missing { get; private set; }

    /// <summary>The time that a picture shows, from <see cref="From"/>.</summary>
    public TimeSpan PictureLength => _slot * Slots;

    public static async Task<RecordingSummary> ReadAsync(RecordingLibrary library, ReportScope scope, CancellationToken ct)
    {
        var parts = Choose(library, scope);
        if (parts.Count == 0)
        {
            throw new MonitorException("No recording is here from this time.");
        }

        var summary = new RecordingSummary(scope, parts.Max(p => p.RateHz ?? 1));
        var files = new List<SummaryFile>();
        foreach (var part in parts)
        {
            var before = summary.Rows;
            var file = await summary.TakeAsync(library, part, ct);

            // The first file in the order can have ended before the chosen time. Nobody knows that of one that has changed or can't be read.
            if (summary.Rows > before || file.Problem is not null)
            {
                files.Add(file);
            }
        }

        if (summary.Rows == 0)
        {
            throw new MonitorException(string.Join(' ', files.Where(f => f.Problem is not null).Take(3).Select(f => $"{f.Info.Name}: {f.Problem}").Prepend(
                files.Count == 0 ? "No recording has samples from this time." : "No sample could be read, so there is no report.")));
        }

        summary.Files = files;
        summary.Gaps = [.. summary._gaps.OrderBy(g => g.From)];
        summary.Channels = [.. summary._order.OrderBy(b => b.Input).Select(b => b.ToChannel())];
        return summary;
    }

    private static List<RecordingInfo> Choose(RecordingLibrary library, ReportScope scope)
    {
        if (scope.Name is { } name)
        {
            var one = library.Find(name) ?? throw new MonitorException("This recording is not here any more.");
            return one.Recording is null ? [one] : [.. library.List().Where(r => r.Recording == one.Recording).OrderBy(r => r.SamplesFrom ?? DateTimeOffset.MaxValue)];
        }

        var all = library.List().Where(r => r.SamplesFrom is not null && (scope.Label is null || r.Label == scope.Label)).OrderBy(r => r.SamplesFrom).ToList();

        // Only reading it tells when a file ends, so the last one that began before the time belongs to it.
        var from = scope.From is { } start ? Math.Max(0, all.FindLastIndex(r => r.SamplesFrom <= start)) : 0;
        var chosen = all.Skip(from).Where(r => scope.To is null || r.SamplesFrom < scope.To);

        // The times of some files are not known. The report names each one that came after the chosen time began, because it can
        // belong to it. Also one that came much later: a file can stay on the card for long.
        var unplaced = library.List().Where(r => r.SamplesFrom is null && (scope.Label is null || r.Label == scope.Label) && !(r.DownloadedAt < scope.From));
        return [.. chosen, .. unplaced];
    }

    private async Task<SummaryFile> TakeAsync(RecordingLibrary library, RecordingInfo part, CancellationToken ct)
    {
        string? sha256 = null, problem = null;
        DateTimeOffset? first = null, last = null;
        try
        {
            (sha256, var crc) = await HashAsync(library, part, ct);
            problem = crc == part.Crc32 ? null : "This file has changed since it came. Its checksum is another one.";
            await foreach (var sample in library.ReadAsync(part, ct))
            {
                if (sample.At >= Scope.To)
                {
                    break;
                }

                if (Scope.From is null || sample.At >= Scope.From)
                {
                    Take(sample, part);
                    (first, last) = (first ?? sample.At, sample.At);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problem = $"{problem} It can't be read to its end. {e.Message}".Trim();
        }

        return new SummaryFile(part, sha256, problem) { From = first, To = last };
    }

    private static async Task<(string Sha256, string Crc32)> HashAsync(RecordingLibrary library, RecordingInfo part, CancellationToken ct)
    {
        await using var file = library.OpenFile(part);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var crc = new Crc32();
        var buffer = new byte[1 << 16];
        int count;
        while ((count = await file.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, count);
            crc.Append(buffer.AsSpan(0, count));
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), crc.GetCurrentHashAsUInt32().ToString("X8", CultureInfo.InvariantCulture));
    }

    private void Take(Sample sample, RecordingInfo part)
    {
        From ??= sample.At;
        if (To is { } before && RecordingLibrary.MissingIn(sample.At - before, TimeSpan.FromSeconds(1.0 / (part.RateHz is > 0 and var rate ? rate : 1))) is > 0 and var missing)
        {
            var isOne = _last!.Recording is not null && _last.Recording == part.Recording;
            GapCount++;
            GapTime += sample.At - before;
            Missing += isOne ? missing : 0;
            _gaps.Add(new SummaryGap(before, sample.At, isOne ? missing : 0));
            if (_gaps.Count > ListedGaps)
            {
                _gaps.Remove(_gaps.MinBy(g => g.To - g.From)!);
            }
        }

        _last = part;
        To = To is { } last && last > sample.At ? last : sample.At;
        Rows++;
        HasDigital |= sample.Digital is not null;
        while (sample.At - From.Value >= PictureLength)
        {
            _slot *= 2;
            _order.ForEach(b => b.Halve());
        }

        var slot = Math.Max(0, (int)((sample.At - From.Value) / _slot));
        foreach (var (input, volts) in sample.Volts)
        {
            var sensor = part.Sensors.FirstOrDefault(s => s.Input == input);
            if (!_builders.TryGetValue((input, sensor), out var builder))
            {
                _builders[(input, sensor)] = builder = new Builder(input, sensor);
                _order.Add(builder);
            }

            builder.Take(sample.At, slot, sensor is null ? volts : sensor.ToValue(volts));
        }
    }

    private sealed class Builder(int input, Sensor? sensor)
    {
        private readonly double?[] _low = new double?[Slots];
        private readonly double?[] _high = new double?[Slots];
        private (double Value, DateTimeOffset At)? _lowest, _highest;
        private double _sum;
        private long _count, _withoutValue;

        public int Input => input;

        public void Take(DateTimeOffset at, int slot, double? value)
        {
            if (value is not { } v)
            {
                _withoutValue++;
                return;
            }

            _count++;
            _sum += v;
            _lowest = _lowest is { } l && l.Value <= v ? l : (v, at);
            _highest = _highest is { } h && h.Value >= v ? h : (v, at);
            _low[slot] = _low[slot] is { } low ? Math.Min(low, v) : v;
            _high[slot] = _high[slot] is { } high ? Math.Max(high, v) : v;
        }

        /// <summary>A slot is twice as long now.</summary>
        public void Halve()
        {
            for (var i = 0; i < Slots; i++)
            {
                _low[i] = i < Slots / 2 ? Min(_low[2 * i], _low[(2 * i) + 1]) : null;
                _high[i] = i < Slots / 2 ? -Min(-_high[2 * i], -_high[(2 * i) + 1]) : null;
            }

            static double? Min(double? a, double? b) => a is { } x && b is { } y ? Math.Min(x, y) : a ?? b;
        }

        public SummaryChannel ToChannel() => new(input, sensor, _count, _withoutValue, _lowest?.Value, _lowest?.At ?? default,
            _highest?.Value, _highest?.At ?? default, _count > 0 ? _sum / _count : null, _low, _high);
    }
}
