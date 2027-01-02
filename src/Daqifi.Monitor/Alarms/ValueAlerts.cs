using Daqifi.Monitor.Web;

namespace Daqifi.Monitor.Alarms;

/// <summary>Sends the messages about the alarms on values, to the address that the owner set up.</summary>
internal sealed class ValueAlerts(AlarmBook book, IAlertSender alerts, TimeProvider time, Func<bool> isStopped, Func<string?> name)
{
    /// <summary>How often a message comes again while nobody has confirmed the alarm.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromMinutes(15);

    private string Sender => name() is { } board ? $"DAQiFi Monitor, {board}: " : "DAQiFi Monitor: ";

    /// <summary>Sends what is due. A message that does not go out throws, and stays due.</summary>
    public async Task SendAsync(CancellationToken ct)
    {
        foreach (var alarm in book.All().Where(a => !a.IsEndTold))
        {
            var (now, zone) = (time.GetUtcNow(), time.LocalTimeZone);

            // A last message that is still to come is from before the clock went back. Nobody knows how long ago that was.
            var text = alarm switch
            {
                { ToldAt: null, ConfirmedAt: null } => alarm.BeginText(zone, now),
                { ToldAt: not null, Ended: not null } => alarm.EndText(zone, now),
                { ToldAt: { } last, ConfirmedAt: null } when (now - last >= Again || last - now > MonitorEngine.SmallCorrection) && !isStopped() => alarm.AgainText(zone, now),
                _ => null,
            };
            if (text is not null)
            {
                await alerts.SendAsync(Sender + text, ct);
                book.Told(alarm.Id, isEnd: alarm.Ended is not null);
            }
        }
    }
}
