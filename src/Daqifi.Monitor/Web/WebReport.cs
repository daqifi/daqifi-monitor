using System.Text.Json;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>A recording that the monitor has, as it names it to the server.</summary>
public sealed record OfferedRecording(string Name, long Size, string Crc32);

/// <summary>What the monitor sends once a minute.</summary>
public sealed record WebReport(MonitorView Monitor, IReadOnlyList<OfferedRecording> Recordings);

/// <summary>The answer of the server: what it does not have yet, in the order of the offer.</summary>
public sealed record WebWishes(IReadOnlyList<string> Missing);

/// <summary>What survives a restart of the server.</summary>
public sealed record WebState
{
    public MonitorView? Monitor { get; init; }
    public DateTimeOffset? ReportedAt { get; init; }

    /// <summary>Since when something is wrong with a recording that should run.</summary>
    public DateTimeOffset? TroubleSince { get; init; }

    /// <summary>The trouble that the owner knows of.</summary>
    public string? Alerted { get; init; }
}

/// <summary>The last report, and what the server concludes from it.</summary>
public sealed class WebDesk
{
    /// <summary>After this time without a report, the page says that the monitor is silent.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(5);

    /// <summary>A trouble can pass by itself: a restart of the router, a long collection.</summary>
    public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(15);

    private readonly string _path;
    private readonly RecordingLibrary _library;
    private readonly IAlertSender _alerts;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly DateTimeOffset _startedAt;
    private WebState _state;

    public WebDesk(string path, RecordingLibrary library, IAlertSender alerts, TimeProvider time)
    {
        (_path, _library, _alerts, _time) = (path, library, alerts, time);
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
        var here = _library.List().Select(r => new OfferedRecording(r.Name, r.Size, r.Crc32)).ToHashSet();
        return new WebWishes(report.Recordings.Where(r => !here.Contains(r)).Select(r => r.Name).ToList());
    }

    /// <summary>One look at the last report. It sends an alert when a trouble lasts, and another when it is over.</summary>
    public async Task WatchAsync(CancellationToken ct)
    {
        var state = State;

        // The server itself was off. The monitor needs a moment to report again.
        if ((state.ReportedAt is not { } last || last < _startedAt) && _time.GetUtcNow() - _startedAt < AlertAfter)
        {
            return;
        }

        if (FindTrouble(state) is not var (since, text))
        {
            if (state.Alerted is not null)
            {
                await _alerts.SendAsync(state.Monitor?.Plan is null
                    ? "DAQiFi Monitor: the recording was stopped. The trouble from before is over."
                    : "DAQiFi Monitor: all is well again. The board records.", ct);
            }

            if (state.Alerted is not null || state.TroubleSince is not null)
            {
                Change(s => s with { Alerted = null, TroubleSince = null });
            }

            return;
        }

        // The first of several troubles counts, because one often follows from the other.
        var first = state.TroubleSince is { } known && known < since ? known : since;
        if (state.TroubleSince != first)
        {
            Change(s => s with { TroubleSince = first });
        }

        if (state.Alerted is null && _time.GetUtcNow() - first >= AlertAfter)
        {
            await _alerts.SendAsync($"DAQiFi Monitor: {text}", ct);
            // Only now: a message that did not go out is tried again at the next look.
            Change(s => s with { Alerted = text });
        }
    }

    private (DateTimeOffset Since, string Text)? FindTrouble(WebState state)
    {
        if (state is not { Monitor: { Plan: not null } monitor, ReportedAt: { } reportedAt })
        {
            return null;
        }

        if (IsSilent)
        {
            return (reportedAt, "the monitor is silent. Has its computer power and internet? The board may still record to its card.");
        }

        if (monitor.Problem is { } problem)
        {
            return (monitor.LastSeenAt ?? reportedAt, $"no contact with the board. {problem}");
        }

        return monitor is { Board.Recording: false, Activity: null }
            ? (state.TroubleSince ?? reportedAt, "the board does not record, although it should.")
            : null;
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
