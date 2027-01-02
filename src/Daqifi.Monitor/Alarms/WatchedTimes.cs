using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Alarms;

/// <summary>Limits with which the monitor has compared the samples of an input in one file. Only what it did, never what it was asked to do.</summary>
/// <param name="From">The distance from the first sample of the file, because the time of that one can become known better later.</param>
/// <param name="To">The last sample that was compared.</param>
public sealed record WatchedTime(int Input, string Name, string Unit, double? Low, double? High, int AfterSeconds, TimeSpan From, TimeSpan To)
{
    /// <summary>A longer time without a comparison divides it in two. A shorter one is that of a copy from the card, and the report lists it as a time without samples.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    /// <summary>In words: below 10 °C or above 80 °C for 60 seconds.</summary>
    public string Text => new ValueLimit { Input = Input, Low = Low, High = High, AfterSeconds = AfterSeconds }.TextIn(Unit);

    private bool HasLimitsOf(WatchedTime other) => this with { From = default, To = default } == other with { From = default, To = default };

    /// <summary>
    /// The times in which the files of a report were compared, for each input in its order. What goes on in the next file
    /// after a short pause is one time.
    /// </summary>
    public static IReadOnlyList<(WatchedTime Limits, DateTimeOffset From, DateTimeOffset To)> Of(IReadOnlyList<SummaryFile> files)
    {
        var times = new List<(WatchedTime Limits, DateTimeOffset From, DateTimeOffset To)>();
        var open = new Dictionary<int, (int Place, int File)>();
        for (var i = 0; i < files.Count; i++)
        {
            if (files[i] is not { From: { } first, To: { } last, Info.SamplesFrom: { } zero })
            {
                continue;
            }

            // If nobody changed a limit, the comparison begins with the first or second sample of a file and ends with its last whole second.
            var near = TimeSpan.FromSeconds(1 + (1.0 / (files[i].Info.RateHz ?? 1)));
            foreach (var limits in files[i].Info.Watched)
            {
                var (from, to) = (zero + limits.From, zero + limits.To);
                (from, to) = (from > first ? from : first, to < last ? to : last);
                if (from > to)
                {
                    continue;
                }

                if (open.TryGetValue(limits.Input, out var before) && before.File == i - 1 && times[before.Place] is var earlier
                    && earlier.Limits.HasLimitsOf(limits) && files[i - 1].To - earlier.To < near && from - first < near && from - earlier.To <= Pause)
                {
                    times[before.Place] = earlier with { To = to };
                    open[limits.Input] = (before.Place, i);
                }
                else
                {
                    open[limits.Input] = (times.Count, i);
                    times.Add((limits, from, to));
                }
            }
        }

        return [.. times.OrderBy(t => t.Limits.Input)];
    }
}

/// <summary>Collects with which limits the samples of one file are compared.</summary>
/// <param name="recording">To which the file belongs.</param>
internal sealed class WatchedTimes(string? recording)
{
    private readonly List<Time> _times = [];
    private readonly Dictionary<int, Time> _last = [];

    /// <summary>These samples were compared. The times are those since the first sample of the file.</summary>
    public void Add(TimeSpan from, TimeSpan to, Sensor sensor, ValueLimit limit)
    {
        if (!_last.TryGetValue(sensor.Input, out var time) || !ReferenceEquals(time.Limit, limit) || time.Sensor != sensor || from - time.To > WatchedTime.Pause)
        {
            _last[sensor.Input] = time = new Time(sensor, limit, from);
            _times.Add(time);
        }

        time.To = to;
    }

    public string? Recording => recording;

    public IReadOnlyList<WatchedTime> ToList() =>
        [.. _times.Select(t => new WatchedTime(t.Sensor.Input, t.Sensor.Name, t.Sensor.Unit, t.Limit.Low, t.Limit.High, t.Limit.AfterSeconds, t.From, t.To))];

    private sealed class Time(Sensor sensor, ValueLimit limit, TimeSpan from)
    {
        public Sensor Sensor => sensor;
        public ValueLimit Limit => limit;
        public TimeSpan From => from;
        public TimeSpan To { get; set; }
    }
}
