using System.Text.Json;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>The list of alarms on its way to the server: all of it, or only what changed.</summary>
/// <param name="Mark">Of the list with these changes.</param>
/// <param name="Base">The mark of the list to which the changes belong. Null: these are all alarms.</param>
/// <param name="Gone">The numbers of the alarms that the list does not have any more.</param>
/// <param name="MissingUntil">Alarms until then can be missing in it. Null: none is.</param>
/// <param name="Unread">The names of files that the monitor has not read for alarms yet.</param>
public sealed record SentAlarms(
    string Mark, string? Base, IReadOnlyList<ValueAlarm> Changed, IReadOnlyList<long> Gone, DateTimeOffset? MissingUntil, IReadOnlyList<string> Unread);

/// <summary>What the server has of the list.</summary>
public sealed record KeptAlarms(string Mark, IReadOnlyList<ValueAlarm> Alarms, DateTimeOffset? MissingUntil, IReadOnlyList<string> Unread)
{
    /// <summary>When the server got it. The monitor can have said later that it is still the same.</summary>
    public DateTimeOffset TakenAt { get; init; }

    /// <summary>The list after these changes. Null: they belong to another list, so the server needs all of it.</summary>
    public static KeptAlarms? From(KeptAlarms? before, SentAlarms sent)
    {
        if (sent.Base is not null && sent.Base != before?.Mark)
        {
            return null;
        }

        var all = (sent.Base is null ? [] : before!.Alarms).ToDictionary(a => a.Id);
        foreach (var id in sent.Gone)
        {
            all.Remove(id);
        }

        foreach (var alarm in sent.Changed)
        {
            all[alarm.Id] = alarm;
        }

        return new KeptAlarms(sent.Mark, [.. all.Values.OrderBy(a => a.Id)], sent.MissingUntil, sent.Unread);
    }
}

/// <summary>Sends the list once, and after that only what changed. An open alarm changes each second, and the list can have 1 MB.</summary>
internal sealed class AlarmsToSend
{
    /// <summary>What the server has, as it said itself. Null: nothing, or nobody knows.</summary>
    private KeptAlarms? _there;

    private KeptAlarms? _onItsWay;
    private bool _isTaken;

    /// <summary>Of the list that the server has, if it is still the same here. Null: it gets changes, or nobody knows what it has.</summary>
    public string? SameMark { get; private set; }

    /// <summary>Null: the server has all, or it is an older one that does not take them.</summary>
    public SentAlarms? Next(IReadOnlyList<ValueAlarm> alarms, DateTimeOffset? missingUntil, IReadOnlyList<string> unread)
    {
        (_onItsWay, SameMark) = (null, null);
        if (!_isTaken)
        {
            return null;
        }

        var before = _there?.Alarms.ToDictionary(a => a.Id) ?? [];
        var changed = alarms.Where(a => !before.Remove(a.Id, out var old) || old != a).ToList();
        if (_there is { } there && changed.Count == 0 && before.Count == 0 && there.MissingUntil == missingUntil && there.Unread.SequenceEqual(unread))
        {
            SameMark = there.Mark;
            return null;
        }

        _onItsWay = new KeptAlarms(Guid.NewGuid().ToString("N"), alarms, missingUntil, unread);
        return new SentAlarms(_onItsWay.Mark, _there?.Mark, changed, [.. before.Keys], missingUntil, unread);
    }

    /// <param name="mark">Of the list that the server has now. Empty: it has none. Null: it is older and knows no list.</param>
    public void Answered(string? mark)
    {
        _isTaken = mark is not null;
        _there = mark is null ? null : mark == _onItsWay?.Mark ? _onItsWay : mark == _there?.Mark ? _there : null;
        _onItsWay = null;
    }
}

/// <summary>The list of alarms of one board on the server, for reading only.</summary>
public sealed class WebAlarms
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private KeptAlarms? _kept;

    public WebAlarms(string path)
    {
        _path = path;
        try
        {
            _kept = PrivateFile.Read<KeptAlarms>(path);
        }
        catch (JsonException)
        {
            // The monitor sends all of it again.
        }
    }

    /// <summary>Null: the monitor has not sent it yet, or it is an older one.</summary>
    public KeptAlarms? Kept
    {
        get
        {
            lock (_lock)
            {
                return _kept;
            }
        }
    }

    /// <param name="same">The mark of the list that the monitor still has without a change.</param>
    /// <returns>The mark of the list that is here now, and whether the monitor has the same one now.</returns>
    public (string Mark, bool IsNow) Take(SentAlarms? sent, string? same, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (sent is not null && KeptAlarms.From(_kept, sent) is { } next)
            {
                next = next with { TakenAt = now };
                PrivateFile.Write(_path, next);
                _kept = next;
                return (next.Mark, true);
            }

            return (_kept?.Mark ?? "", _kept is { } kept && kept.Mark == same);
        }
    }

    /// <summary>When the monitor had this list last, and whether it has reported since then without saying so.</summary>
    public static (DateTimeOffset At, bool IsOld) AgeOf(KeptAlarms kept, WebState state)
    {
        var at = state.AlarmsSeen is { } seen && seen.Mark == kept.Mark && seen.At > kept.TakenAt ? seen.At : kept.TakenAt;
        return (at, state.ReportedAt > at);
    }

    public ReportAlarms? Of(RecordingSummary recording, WebState state)
    {
        if (Kept is not { } kept)
        {
            return null;
        }

        var (at, isOld) = AgeOf(kept, state);
        return ReportAlarms.Of(recording, kept.Alarms, kept.MissingUntil, file => kept.Unread.Contains(file.Name)) with { AsOf = at, IsOld = isOld };
    }
}
