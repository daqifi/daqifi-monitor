namespace Daqifi.Monitor.Web;

/// <summary>What an alarm knows, also after a restart.</summary>
public sealed record AlarmState
{
    public DateTimeOffset? Since { get; init; }

    /// <summary>The trouble that the owner knows of.</summary>
    public string? Alerted { get; init; }
}

public sealed record Trouble(DateTimeOffset Since, string Text)
{
    /// <summary>A trouble that can pass by itself: a restart of the router, a long collection.</summary>
    public static readonly TimeSpan UsualWait = TimeSpan.FromMinutes(15);

    public TimeSpan Wait { get; init; } = UsualWait;

    /// <summary>
    /// What keeps the board from recording, or null. <paramref name="known"/> is since when something is wrong
    /// already, and <paramref name="at"/> is the time of the view.
    /// </summary>
    public static Trouble? WithRecording(MonitorView monitor, DateTimeOffset? known, DateTimeOffset at) => monitor switch
    {
        { Plan: null } => null,
        { Problem: { } problem } => new Trouble(monitor.LastSeenAt ?? at, $"no contact with the board. {problem}"),
        { Current.IsInDoubt: true } => new Trouble(known ?? at, "the board streams, but nothing proves that it is the recording. The monitor needs you to decide."),
        { Board.Recording: false, Activity: null } => new Trouble(known ?? at, "the board does not record, although it should."),
        _ => null,
    };

    /// <summary>A card that failed. The monitor waited before it said so, and data is lost already.</summary>
    public static Trouble? WithCard(MonitorView monitor) => monitor is { Plan: not null, CardTrouble: { } card }
        ? new Trouble(card.Since, card.Text + (card.DetourUntil is null
            ? " The monitor started a new recording on the card. Data is missing."
            : $" The samples come straight to the computer now, over {(monitor.IsUsb ? "USB" : "WiFi")}. Data is missing."))
        {
            Wait = TimeSpan.Zero,
        }
        : null;

    /// <summary>A disk that is nearly full. The owner needs the time that is left.</summary>
    public static Trouble? WithRoom(MonitorView monitor, DateTimeOffset? known, DateTimeOffset at) =>
        monitor is { Plan: not null, RoomTrouble: { } text } ? new Trouble(known ?? at, text) { Wait = TimeSpan.Zero } : null;
}

/// <summary>Sends an alert when a trouble lasts, and another when it is over.</summary>
public sealed class Alarm(
    string allWell, IAlertSender alerts, TimeProvider time, Func<string?> name, Func<AlarmState> read, Action<AlarmState> save)
{
    private string Sender => name() is { } board ? $"DAQiFi Monitor, {board}: " : "DAQiFi Monitor: ";

    public async Task WatchAsync(Trouble? trouble, bool isStopped, CancellationToken ct)
    {
        var state = read();
        if (trouble is null)
        {
            if (state.Alerted is not null)
            {
                await alerts.SendAsync(Sender + (isStopped ? "the recording was stopped. The trouble from before is over." : allWell), ct);
            }

            if (state != new AlarmState())
            {
                save(new AlarmState());
            }

            return;
        }

        // The first of several troubles counts, because one often follows from the other.
        var first = state.Since is { } known && known < trouble.Since ? known : trouble.Since;
        var now = time.GetUtcNow();
        if (first > now)
        {
            // The clock went back. By it, the trouble would last long enough only after days.
            first = now;
        }

        if (state.Since != first)
        {
            save(state = state with { Since = first });
        }

        if (state.Alerted is null && now - first >= trouble.Wait)
        {
            await alerts.SendAsync(Sender + trouble.Text, ct);

            // Only now: a message that did not go out is tried again at the next look.
            save(state with { Alerted = trouble.Text });
        }
    }
}

/// <summary>The alarms: one for a board that does not record, one for its card, and one for the disk of the computer.</summary>
/// <param name="name">Which board it is, or null if there is only one.</param>
public sealed class Alarms(IAlertSender alerts, TimeProvider time, Func<string?> name, Func<AlarmStates> read, Action<AlarmStates> save)
{
    private readonly Alarm _recording = new(
        "all is well again. The board records.", alerts, time, name, () => read().Recording, s => save(read() with { Recording = s }));

    private readonly Alarm _card = new(
        "the SD card takes all data again.", alerts, time, name, () => read().Card, s => save(read() with { Card = s }));

    private readonly Alarm _room = new(
        "the disk of the computer has room again.", alerts, time, name, () => read().Room, s => save(read() with { Room = s }));

    public async Task WatchAsync(Trouble? recording, Trouble? card, Trouble? room, bool isStopped, CancellationToken ct)
    {
        await _recording.WatchAsync(recording, isStopped, ct);
        await _card.WatchAsync(card, isStopped, ct);
        await _room.WatchAsync(room, isStopped, ct);
    }
}

public sealed record AlarmStates
{
    public AlarmState Recording { get; init; } = new();
    public AlarmState Card { get; init; } = new();
    public AlarmState Room { get; init; } = new();
}
