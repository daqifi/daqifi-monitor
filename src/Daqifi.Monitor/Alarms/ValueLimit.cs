using System.Globalization;
using System.Text.Json.Serialization;

namespace Daqifi.Monitor.Alarms;

/// <summary>When the value of a sensor is an alarm. It is in the unit of the sensor.</summary>
public sealed record ValueLimit
{
    public required int Input { get; init; }

    public double? Low { get; init; }
    public double? High { get; init; }

    /// <summary>For how long the value has to be outside before it is an alarm.</summary>
    public int AfterSeconds { get; init; }

    /// <summary>When the owner set it. No older sample counts.</summary>
    public DateTimeOffset Since { get; init; }

    /// <summary>What is wrong with it, or null.</summary>
    public string? FindFault() => this switch
    {
        { Low: null, High: null } => "Give a lowest value, a highest value, or both.",
        _ when !double.IsFinite(Low ?? 0) || !double.IsFinite(High ?? 0) => "Give numbers as limits.",
        _ when Low >= High => "The lowest value must be less than the highest one.",
        { AfterSeconds: < 0 or > 3600 } => "Choose 0 to 3600 seconds until the alarm.",
        _ => null,
    };

    /// <summary>In words, for the list of events.</summary>
    public string TextIn(string unit)
    {
        var sides = new[] { Low is { } low ? $"below {ValueAlarm.Exact(low)} {unit}" : null, High is { } high ? $"above {ValueAlarm.Exact(high)} {unit}" : null };
        return string.Join(" or ", sides.Where(s => s is not null))
            + (AfterSeconds > 0 ? string.Create(CultureInfo.InvariantCulture, $" for {AfterSeconds} seconds") : "");
    }
}

/// <summary>On which side the value left its limits. Texts and not an enum: a list from a newer version has to stay readable.</summary>
public static class AlarmSide
{
    public const string High = "high";
    public const string Low = "low";

    /// <summary>The sensor can't give the voltage. A broken wire must not look like a good value.</summary>
    public const string NoValue = "noValue";
}

/// <summary>One time at which a value was outside its limits. It keeps what was true then, whatever the owner sets up later.</summary>
public sealed record ValueAlarm
{
    public required long Id { get; init; }
    public required int Input { get; init; }
    public required string Name { get; init; }
    public required string Unit { get; init; }

    /// <summary>The setup of the sensor in words.</summary>
    public required string Setup { get; init; }

    public required string Side { get; init; }

    /// <summary>The limit that the value passed. Null: there was no value.</summary>
    public double? Limit { get; init; }

    public required DateTimeOffset Began { get; init; }

    /// <summary>The newest value, and its time.</summary>
    public double? Last { get; init; }
    public DateTimeOffset LastAt { get; init; }

    /// <summary>The newest second in which the sensor was looked at, also without a value. A stop ends the alarm there.</summary>
    public DateTimeOffset WatchedAt { get; init; }

    /// <summary>The value that was the farthest outside.</summary>
    public double? Worst { get; init; }

    public DateTimeOffset? Ended { get; init; }

    /// <summary>Why it ended, if the value did not come back: for example, the recording was stopped.</summary>
    public string? EndedBecause { get; init; }

    /// <summary>All recordings in which samples were compared for it, one on each line. Null: an older version found it, and nobody knows.</summary>
    public string? SeenIn { get; init; }

    public bool IsSeenIn(string? recording) => recording is not null && SeenIn?.Split('\n').Contains(recording) == true;

    /// <summary>The same list with one more, if it is not in it.</summary>
    internal ValueAlarm AlsoIn(string? recording) =>
        recording is null || SeenIn is null || IsSeenIn(recording) ? this : this with { SeenIn = $"{SeenIn}\n{recording}" };

    internal const string ClockWentBack = "the clock of the computer went back";

    /// <summary>Its times are from before the clock of the computer went back. Later alarms can have the same times.</summary>
    public bool IsByOldClock { get; init; }

    public DateTimeOffset? ConfirmedAt { get; init; }

    /// <summary>The name that this person wrote.</summary>
    public string? ConfirmedBy { get; init; }

    /// <summary>When the last message about it went out.</summary>
    public DateTimeOffset? ToldAt { get; init; }

    public bool IsEndTold { get; init; }

    [JsonIgnore]
    public bool NeedsSomebody => Ended is null || ConfirmedAt is null;

    private string Outside => Side switch
    {
        AlarmSide.High => $"above the limit of {Exact(Limit ?? 0)} {Unit}",
        AlarmSide.Low => $"below the limit of {Exact(Limit ?? 0)} {Unit}",
        _ => "without a value",
    };

    private string WorstText => Worst is not { } worst ? "" : $" The {(Side == AlarmSide.High ? "highest" : "lowest")} value was {Rounded(worst)} {Unit}.";

    private string WireText => Side is AlarmSide.High or AlarmSide.Low ? "" : " The sensor can't give this voltage, so look at its wire.";

    public string BeginText(TimeZoneInfo zone, DateTimeOffset now) => Ended is { } end
        ? $"{Name} was {Outside} from {Clock(Began, zone, now)} to {Clock(end, zone, now)}.{WorstText}{WireText}"
        : $"{Name} is {(Last is { } value && WireText == "" ? $"{Rounded(value)} {Unit}, " : "")}{Outside} since {Clock(Began, zone, now)}.{WireText}";

    public string AgainText(TimeZoneInfo zone, DateTimeOffset now) =>
        $"{Name} is still {Outside}.{(Last is { } value && WireText == "" ? $" It was {Rounded(value)} {Unit} at {Clock(LastAt, zone, now)}." : "")} Nobody has confirmed this alarm yet.";

    public string EndText(TimeZoneInfo zone, DateTimeOffset now) => EndedBecause == ClockWentBack
        ? $"The clock of the computer went back, so the alarm of {Name} ended in the list. If the value is still outside, a new alarm begins.{WorstText}"
        : $"{Name} is well again since {Clock(Ended ?? now, zone, now)}.{WorstText}";

    /// <summary>A limit, as the owner wrote it.</summary>
    internal static string Exact(double value) => value.ToString(CultureInfo.InvariantCulture);

    internal static string Rounded(double value) =>
        value.ToString(Math.Abs(value) switch { >= 1000 => "0", >= 10 => "0.0", _ => "0.000" }, CultureInfo.InvariantCulture);

    private static string Clock(DateTimeOffset at, TimeZoneInfo zone, DateTimeOffset now)
    {
        var (local, today) = (TimeZoneInfo.ConvertTime(at, zone), TimeZoneInfo.ConvertTime(now, zone));
        return local.ToString(local.Date == today.Date ? "HH:mm" : "MMM d, HH:mm", CultureInfo.InvariantCulture);
    }
}
