using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Alarms;

/// <summary>What a report says about the alarms of its recordings.</summary>
/// <param name="Alarms">The oldest one is the first.</param>
/// <param name="Unread">So many files were not read for alarms yet.</param>
/// <param name="IsCut">The list does not reach back to the first sample: it was full, or an older one could not be read.</param>
public sealed record ReportAlarms(IReadOnlyList<ValueAlarm> Alarms, int Unread, bool IsCut)
{
    /// <summary>The list is a copy from then. Null: it is the list of this computer itself.</summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>The monitor has reported since then, and nobody knows if its list is still the same.</summary>
    public bool IsOld { get; init; }

    /// <summary>Takes the alarms of the inputs in the report, and only while its files ran: between them, another recording can have had some.</summary>
    /// <param name="missingUntil">Alarms until then can be missing in the list. Null: none is.</param>
    public static ReportAlarms Of(RecordingSummary recording, IReadOnlyList<ValueAlarm> all, DateTimeOffset? missingUntil, Func<RecordingInfo, bool> isUnread)
    {
        var inputs = recording.Channels.Select(c => c.Input).ToHashSet();
        return new ReportAlarms(
            [.. all.Where(a => inputs.Contains(a.Input) && recording.Files.Any(f => WasOpenIn(a, f))).OrderBy(a => a.Began)],
            recording.Files.Count(f => isUnread(f.Info)),
            missingUntil >= recording.From);
    }

    /// <summary>
    /// The times alone are not enough: another recording can begin in the same second, or cover the same time because the clock
    /// went back. So the names of the recordings decide. An alarm of an older version has none, and is rather shown than left out.
    /// </summary>
    private static bool WasOpenIn(ValueAlarm alarm, SummaryFile file) =>
        file is { From: { } from, To: { } to } && alarm.Began <= to && !(alarm.Ended + TimeSpan.FromSeconds(1) <= from)
        && (alarm.SeenIn is null || alarm.IsSeenIn(file.Info.Recording));
}
