using System.Text.Json;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>A recording that the monitor has, as it names it to the server.</summary>
/// <param name="Health">Null: not known, for example from an older monitor.</param>
public sealed record OfferedRecording(string Name, long Size, string Crc32, RecordingHealth? Health = null);

/// <summary>What the monitor sends once a minute.</summary>
/// <param name="Fleet">All boards of the monitor. Null: it is a monitor for one board.</param>
public sealed record WebReport(MonitorView Monitor, IReadOnlyList<OfferedRecording> Recordings, NamedFleet? Fleet = null);

/// <summary>The answer of the server: what it does not have yet, in the order of the offer.</summary>
public sealed record WebWishes(IReadOnlyList<string> Missing);

/// <summary>What survives a restart of the server.</summary>
public sealed record WebState
{
    public MonitorView? Monitor { get; init; }
    public DateTimeOffset? ReportedAt { get; init; }

    public AlarmStates Alarms { get; init; } = new();
}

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

    public WebDesk(string path, RecordingLibrary library, IAlertSender alerts, TimeProvider time, Func<string?> name)
    {
        (_path, _library, _time) = (path, library, time);
        _alarms = new Alarms(alerts, time, name, () => State.Alarms, a => Change(s => s with { Alarms = a }));
        _startedAt = time.GetUtcNow();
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

    public WebWishes Take(WebReport report)
    {
        Change(s => s with { Monitor = report.Monitor, ReportedAt = _time.GetUtcNow() });
        var here = _library.List().ToDictionary(r => (r.Name, r.Size, r.Crc32));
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

        return new WebWishes(missing);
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
