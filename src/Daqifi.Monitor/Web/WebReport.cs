using System.Text.Json;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>A recording that the monitor has, as it names it to the server.</summary>
/// <param name="Health">Null: not known, for example from an older monitor.</param>
public sealed record OfferedRecording(string Name, long Size, string Crc32, RecordingHealth? Health = null);

/// <summary>What the monitor sends once a minute.</summary>
/// <param name="Fleet">All boards of the monitor. Null: it is a monitor for one board.</param>
/// <param name="Mark">Another list of recordings has another mark. Null: from an older monitor.</param>
/// <param name="Alarms">What is new in the list of alarms. Null: nothing, or it is an older monitor.</param>
/// <param name="SameAlarms">The mark of the list of alarms that the server has, if nothing changed in it. Null: something did, or nobody knows what the server has.</param>
/// <param name="HasList">Whether the list is in this report. It is not if the server has settled the one with this mark.</param>
public sealed record WebReport(
    MonitorView Monitor, IReadOnlyList<OfferedRecording> Recordings, NamedFleet? Fleet = null, string? Mark = null, bool HasList = true, SentAlarms? Alarms = null, string? SameAlarms = null);

/// <summary>The answer of the server: what it does not have yet, in the order of the offer.</summary>
/// <param name="AlarmsMark">Of the list of alarms that the server has. Empty: it has none. Null: the server is older.</param>
/// <param name="Settled">The mark of a list of which the server has all. Null: the next report needs the list, or the server is older.</param>
public sealed record WebWishes(IReadOnlyList<string> Missing, string? Settled = null, string? AlarmsMark = null);

/// <summary>What survives a restart of the server.</summary>
public sealed record WebState
{
    public MonitorView? Monitor { get; init; }
    public DateTimeOffset? ReportedAt { get; init; }

    /// <summary>When the monitor said last that it has the list of alarms with this mark.</summary>
    public SeenAlarms? AlarmsSeen { get; init; }

    public AlarmStates Alarms { get; init; } = new();
}

public sealed record SeenAlarms(string Mark, DateTimeOffset At);

/// <summary>The last report, and what the server concludes from it.</summary>
public sealed class WebDesk
{
    /// <summary>After this time without a report, the page says that the monitor is silent.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(5);

    private readonly string _path;
    private readonly RecordingLibrary _library;
    private readonly Alarms _alarms;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly DateTimeOffset _startedAt;
    private WebState _state;

    /// <summary>The list of the monitor of which everything is here, and the list of this server at that time.</summary>
    private volatile Tuple<string, string>? _settled;

    public WebDesk(string path, RecordingLibrary library, IAlertSender alerts, TimeProvider time, Func<string?> name)
    {
        (_path, _library, _time) = (path, library, time);
        _alarms = new Alarms(alerts, time, name, () => State.Alarms, a => Change(s => s with { Alarms = a }));
        _startedAt = time.GetUtcNow();
        ValueAlarms = new WebAlarms(Path.Combine(Path.GetDirectoryName(path)!, "web-alarms.json"));
        try
        {
            _state = PrivateFile.Read<WebState>(path) ?? new WebState();
        }
        catch (JsonException)
        {
            // The next report brings all of it again.
            _state = new WebState();
        }
    }

    public WebState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    public bool IsSilent => State.ReportedAt is not { } at || _time.GetUtcNow() - at >= SilentAfter;

    /// <summary>The alarms of a board, as the monitor sent them.</summary>
    public WebAlarms ValueAlarms { get; }

    /// <summary>From when that list is. Null: there is none.</summary>
    public (DateTimeOffset At, bool IsOld)? AlarmsAge => ValueAlarms.Kept is { } kept ? WebAlarms.AgeOf(kept, State) : null;

    public WebWishes Take(WebReport report)
    {
        // One time for both: a list that is not from this report is then older than the report.
        var now = _time.GetUtcNow();
        var (mark, isNow) = ValueAlarms.Take(report.Alarms, report.SameAlarms, now);
        Change(s => s with { Monitor = report.Monitor, ReportedAt = now, AlarmsSeen = isNow ? new SeenAlarms(mark, now) : s.AlarmsSeen });
        return TakeList(report) with { AlarmsMark = mark };
    }

    private WebWishes TakeList(WebReport report)
    {
        var list = _library.Look();
        if (!report.HasList)
        {
            // Not if the server started again or a file is gone since then. The monitor sends the list then.
            return new WebWishes([], _settled is (var theirs, var ours) && theirs == report.Mark && ours == list.Mark ? report.Mark : null);
        }

        var here = list.Recordings.ToDictionary(r => (r.Name, r.Size, r.Crc32));
        var missing = new List<string>();
        foreach (var offered in report.Recordings)
        {
            if (!here.TryGetValue((offered.Name, offered.Size, offered.Crc32), out var info))
            {
                missing.Add(offered.Name);
            }
            else if (offered.Health is { } health && health != info.Health)
            {
                // The mark can change when more files of the recording arrive. The file is the same.
                _library.TakeHealth(offered.Name, offered.Size, offered.Crc32, health);
            }
        }

        // The mark of the list that was compared, not of a new look: a file can be gone since then.
        _settled = report.Mark is { } mark && missing.Count == 0 ? Tuple.Create(mark, list.Mark) : null;
        return new WebWishes(missing, _settled?.Item1);
    }

    /// <summary>One look at the last report. It sends an alert when a trouble lasts, and another when it is over.</summary>
    public async Task WatchAsync(CancellationToken ct)
    {
        var state = State;

        // The server itself was off. The monitor needs a moment to report again.
        if ((state.ReportedAt is not { } last || last < _startedAt) && _time.GetUtcNow() - _startedAt < Trouble.UsualWait)
        {
            return;
        }

        if (state is not { Monitor: { } monitor, ReportedAt: { } reportedAt })
        {
            return;
        }

        var trouble = IsSilent && monitor.Plan is not null
            ? new Trouble(reportedAt, "the monitor is silent. Has its computer power and internet? A recording on the card of the board can still run.")
            : Trouble.WithRecording(monitor, state.Alarms.Recording.Since, reportedAt);
        await _alarms.WatchAsync(trouble, Trouble.WithCard(monitor), Trouble.WithRoom(monitor, state.Alarms.Room.Since, reportedAt), isStopped: monitor.Plan is null, ct);
    }

    private void Change(Func<WebState, WebState> change)
    {
        lock (_lock)
        {
            _state = change(_state);
            PrivateFile.Write(_path, _state);
        }
    }
}
