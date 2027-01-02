using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Alarms;

/// <summary>What a report says about the alarms of its recordings.</summary>
/// <param name="Alarms">The oldest one is the first.</param>
/// <param name="Unread">So many files were not read for alarms yet.</param>
/// <param name="IsCut">The list does not reach back to the first sample: it was full, or an older one could not be read.</param>
public sealed record ReportAlarms(IReadOnlyList<ValueAlarm> Alarms, int Unread, bool IsCut)
{
    /// <summary>An alarm compares seconds, so its times can be a second beside those of the samples.</summary>
    private static readonly TimeSpan _around = TimeSpan.FromSeconds(1);

    /// <summary>Takes the alarms of the inputs in the report, and only while its files ran: between them, another recording can have had some.</summary>
    public static ReportAlarms Of(RecordingSummary recording, AlarmBook book, Func<RecordingInfo, bool> isUnread)
    {
        var all = book.All();
        var inputs = recording.Channels.Select(c => c.Input).ToHashSet();
        return new ReportAlarms(
            [.. all.Where(a => inputs.Contains(a.Input) && recording.Files.Any(f => a.Began <= f.To + _around && !(a.Ended < f.From - _around))).OrderBy(a => a.Began)],
            recording.Files.Count(f => isUnread(f.Info)),
            book.LostUntil >= recording.From || (all.Count >= AlarmBook.Kept && all[0].Began > recording.From));
    }
}
