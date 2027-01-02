using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Alarms;

/// <summary>
/// Compares the samples of one source with the limits: those that come straight here, or those of the files from the card.
/// It takes the mean of each second, so that the noise of one sample is no alarm and does not hide one.
/// </summary>
internal sealed class LimitWatch(AlarmBook book)
{
    /// <summary>For so long the value has to be well again. A value that swings around its limit is one alarm.</summary>
    private static readonly TimeSpan _wellFor = TimeSpan.FromMinutes(1);

    /// <summary>After a longer gap, nobody knows what the value did, so the time outside begins again.</summary>
    private static readonly TimeSpan _gap = TimeSpan.FromSeconds(10);

    private readonly Dictionary<int, Input> _inputs = [];

    /// <summary>The samples of an input have to come in the order of their times.</summary>
    /// <param name="sinceFirst">The time since the first sample of its file.</param>
    /// <param name="times">Of the file to which the sample belongs.</param>
    public void Take(DateTimeOffset at, TimeSpan sinceFirst, double volts, Sensor sensor, ValueLimit limit, WatchedTimes times)
    {
        if (at < limit.Since)
        {
            return;
        }

        if (!_inputs.TryGetValue(sensor.Input, out var input))
        {
            _inputs[sensor.Input] = input = new Input();
        }

        var second = at.ToUnixTimeSeconds();
        if (!ReferenceEquals(input.Limit, limit) || input.Sensor != sensor || input.Second - second > MonitorEngine.SmallCorrection.TotalSeconds)
        {
            // After the clock went back, the second that had begun is over too: the book has closed what belongs to it.
            _inputs[sensor.Input] = input = new Input { Limit = limit, Sensor = sensor };
        }
        else if (input.Count > 0 && (input.Second != second || input.Times != times))
        {
            Judge(input, DateTimeOffset.FromUnixTimeSeconds(input.Second), sensor.ToValue(input.Sum / input.Count));

            // Only now: a second that does not end, or whose limit changes, is not compared with anything.
            input.Times!.Add(input.From, input.To, sensor, limit);
            (input.Sum, input.Count) = (0, 0);
        }

        if (input.Count == 0)
        {
            input.From = sinceFirst;
        }

        (input.Second, input.To, input.Times) = (second, sinceFirst, times);
        input.Sum += volts;
        input.Count++;
    }

    private void Judge(Input input, DateTimeOffset at, double? value)
    {
        if ((at - input.JudgedAt).Duration() > _gap)
        {
            foreach (var side in input.Sides)
            {
                side.BeginAgain();
            }
        }

        input.JudgedAt = at;
        var limit = input.Limit!;
        foreach (var side in input.Sides)
        {
            var (number, isOutside) = side.Name switch
            {
                AlarmSide.High => (limit.High, limit.High is null ? false : value > limit.High),
                AlarmSide.Low => (limit.Low, limit.Low is null ? false : value < limit.Low),
                _ => ((double?)null, value is null),
            };
            if (value is null && side.Name != AlarmSide.NoValue)
            {
                // Neither outside nor well, so both times begin again. An open alarm stays open.
                side.BeginAgain();
                continue;
            }

            if (isOutside)
            {
                Outside(input, side, number, at, value);
            }
            else
            {
                Well(input, side, at, value);
            }
        }

        book.Watched(input.Sensor!.Input, at);
    }

    private void Outside(Input input, Side side, double? number, DateTimeOffset at, double? value)
    {
        side.WellSince = null;
        if (side.OutsideSince is null)
        {
            (side.OutsideSince, side.OutsideIn) = (at, []);
        }

        if (input.Recording is { } recording && !side.OutsideIn.Contains(recording))
        {
            side.OutsideIn.Add(recording);
        }

        side.Worst = value is not { } v ? null : side.Name == AlarmSide.High ? Math.Max(side.Worst ?? v, v) : Math.Min(side.Worst ?? v, v);
        if (book.OpenAt(input.Sensor!.Input, side.Name, at) is { } open)
        {
            book.See(open.Id, at, value, input.Recording);
        }
        else if ((at - side.OutsideSince.Value).TotalSeconds >= input.Limit!.AfterSeconds && !book.Has(input.Sensor.Input, side.Name, at))
        {
            book.Begin(new ValueAlarm
            {
                Id = 0, Input = input.Sensor.Input, Name = input.Sensor.Name, Unit = input.Sensor.Unit, Setup = input.Sensor.Text,
                Side = side.Name, Limit = number, Began = side.OutsideSince.Value, Last = value, LastAt = at, Worst = side.Worst,
                SeenIn = string.Join('\n', side.OutsideIn),
            });
        }
    }

    private void Well(Input input, Side side, DateTimeOffset at, double? value)
    {
        (side.OutsideSince, side.Worst) = (null, null);
        if (book.OpenAt(input.Sensor!.Input, side.Name, at) is not { } open)
        {
            side.WellSince = null;
            return;
        }

        side.WellSince ??= at;
        book.See(open.Id, at, value, input.Recording);
        if (at - side.WellSince >= _wellFor)
        {
            book.End(open.Id, side.WellSince.Value);
            side.WellSince = null;
        }
    }

    private sealed class Input
    {
        public ValueLimit? Limit { get; init; }
        public Sensor? Sensor { get; init; }
        public long Second { get; set; }

        /// <summary>The file of the second that has begun, and its samples in it.</summary>
        public WatchedTimes? Times { get; set; }
        public TimeSpan From { get; set; }
        public TimeSpan To { get; set; }
        public string? Recording => Times?.Recording;
        public double Sum { get; set; }
        public int Count { get; set; }
        public DateTimeOffset JudgedAt { get; set; }
        public Side[] Sides { get; } = [new(AlarmSide.High), new(AlarmSide.Low), new(AlarmSide.NoValue)];
    }

    private sealed class Side(string name)
    {
        public string Name { get; } = name;
        public DateTimeOffset? OutsideSince { get; set; }
        public List<string> OutsideIn { get; set; } = [];
        public DateTimeOffset? WellSince { get; set; }
        public double? Worst { get; set; }

        public void BeginAgain() => (OutsideSince, WellSince, Worst) = (null, null, null);
    }
}
