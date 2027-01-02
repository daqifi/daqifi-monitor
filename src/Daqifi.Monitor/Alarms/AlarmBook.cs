using System.Globalization;
using System.Text;
using System.Text.Json;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor.Alarms;

/// <summary>What survives a restart of the monitor.</summary>
public sealed record SavedAlarms
{
    /// <summary>The newest one is the last.</summary>
    public IReadOnlyList<ValueAlarm> Alarms { get; init; } = [];

    /// <summary>The newest files of the card that were read, by name.</summary>
    public IReadOnlyList<string> ReadFiles { get; init; } = [];

    /// <summary>All files that came until then were read, or nobody has to read them.</summary>
    public DateTimeOffset ReadUntil { get; init; }

    /// <summary>The latest end of an alarm that made room for a newer one. Null: the list has all.</summary>
    public DateTimeOffset? RemovedUntil { get; init; }
}

/// <summary>The alarms on values of one board: the open ones, and the list of the old ones with who confirmed them.</summary>
public sealed class AlarmBook
{
    public const int Kept = 2000;
    private const int KeptFiles = 200;
    private const int Shown = 30;

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly List<ValueAlarm> _alarms;
    private readonly SemaphoreSlim _news = new(0, 1);
    private SavedAlarms _saved;
    private bool _isUnsaved;

    public AlarmBook(string path, TimeProvider time)
    {
        (_path, _time) = (path, time);
        try
        {
            _saved = PrivateFile.Read<SavedAlarms>(path) ?? new SavedAlarms();
        }
        catch (JsonException)
        {
            // The list is for an audit, so the unreadable one stays.
            File.Move(path, path + ".unreadable", overwrite: true);
            (_saved, WasUnreadable) = (new SavedAlarms(), true);
        }

        _alarms = [.. _saved.Alarms];
        if (_alarms.Count >= Kept && _saved.RemovedUntil is null)
        {
            // An older version did not write down what it removed. It was older than the newest one here.
            _saved = _saved with { RemovedUntil = _alarms[^1].Began };
        }
    }

    /// <summary>The list was there and could not be read. It is kept beside the new one.</summary>
    public bool WasUnreadable { get; }

    /// <summary>Alarms until then can be missing, because the list was full or an older one could not be read. Null: none is.</summary>
    public DateTimeOffset? MissingUntil => LostUntil is { } lost && !(RemovedUntil > lost) ? lost : RemovedUntil;

    private DateTimeOffset? LostUntil => File.Exists(_path + ".unreadable") ? File.GetLastWriteTimeUtc(_path + ".unreadable") : null;

    private DateTimeOffset? RemovedUntil
    {
        get
        {
            lock (_lock)
            {
                return _saved.RemovedUntil;
            }
        }
    }

    /// <summary>For the list of events. It is never called with the lock held, because the engine has one of its own.</summary>
    internal Action<string, bool> Note { get; set; } = (_, _) => { };

    /// <summary>
    /// For the page: all open ones, the newest that nobody has confirmed, and the newest of all. The newest one is the first.
    /// The page gets them every few seconds, so a sensor that nobody looks after must not make them many.
    /// </summary>
    public IReadOnlyList<ValueAlarm> ToShow()
    {
        lock (_lock)
        {
            var unconfirmed = 0;
            return _alarms.AsEnumerable().Reverse()
                .Where((a, i) => (a.ConfirmedAt is null && ++unconfirmed <= Shown) || a.Ended is null || i < Shown).ToList();
        }
    }

    /// <summary>How many alarms wait for somebody, also those that the page does not get.</summary>
    public int Unconfirmed
    {
        get
        {
            lock (_lock)
            {
                return _alarms.Count(a => a.ConfirmedAt is null);
            }
        }
    }

    public IReadOnlyList<ValueAlarm> All()
    {
        lock (_lock)
        {
            return [.. _alarms];
        }
    }

    /// <summary>An alarm that is open on this side, and that a sample of this time can change. An older file must not end a newer alarm.</summary>
    internal ValueAlarm? OpenAt(int input, string side, DateTimeOffset at)
    {
        lock (_lock)
        {
            return _alarms.FindLast(a => a.Ended is null && a.Input == input && a.Side == side && a.LastAt <= at);
        }
    }

    /// <summary>After a restart in the middle of a file, its samples come again. What the list has of them already is no new alarm.</summary>
    internal bool Has(int input, string side, DateTimeOffset at)
    {
        lock (_lock)
        {
            return _alarms.Exists(a => !a.IsByOldClock && a.Input == input && a.Side == side && a.Began <= at && at <= (a.Ended ?? a.LastAt));
        }
    }

    internal long Begin(ValueAlarm alarm)
    {
        lock (_lock)
        {
            alarm = alarm with { Id = _alarms.Count == 0 ? 1 : _alarms.Max(a => a.Id) + 1 };
            if (_alarms.Count >= Kept)
            {
                var place = Math.Max(0, _alarms.FindIndex(a => !a.NeedsSomebody));
                var end = _alarms[place].Ended ?? alarm.Began;
                _saved = _saved with { RemovedUntil = _saved.RemovedUntil > end ? _saved.RemovedUntil : end };
                _alarms.RemoveAt(place);
            }

            _alarms.Add(alarm);
            TrySave();
        }

        Note(alarm.BeginText(_time.LocalTimeZone, _time.GetUtcNow()), true);
        Wake();
        return alarm.Id;
    }

    /// <summary>A new value of an open alarm. It is on the disk after the next look.</summary>
    internal void See(long id, DateTimeOffset at, double? value, string? recording) => Change(id, a => a with
    {
        SeenIn = recording,
        Last = value,
        LastAt = at,
        Worst = value is not { } v ? a.Worst : a.Side == AlarmSide.High ? Math.Max(a.Worst ?? v, v) : a.Side == AlarmSide.Low ? Math.Min(a.Worst ?? v, v) : null,
    }, mustSave: false);

    /// <summary>The sensor of an open alarm was looked at, whatever it gave.</summary>
    internal void Watched(int input, DateTimeOffset at)
    {
        lock (_lock)
        {
            for (var i = 0; i < _alarms.Count; i++)
            {
                if (_alarms[i] is { Ended: null } open && open.Input == input && open.WatchedAt < at)
                {
                    _alarms[i] = open with { WatchedAt = at };
                    _isUnsaved = true;
                }
            }
        }
    }

    internal void End(long id, DateTimeOffset at)
    {
        if (Change(id, a => a.Ended is null ? a with { Ended = at } : a) is { } ended)
        {
            Note(ended.EndText(_time.LocalTimeZone, _time.GetUtcNow()), false);
            Wake();
        }
    }

    /// <summary>Nothing watches this input any more. That is no message: the owner did it.</summary>
    internal void Close(int input, string because) => Close(a => a.Input == input, _ => _time.GetUtcNow(), because);

    /// <summary>
    /// The recording was stopped. The monitor can see that a minute later, or an hour for a file of the card, so the alarms
    /// end with the last second that it looked at, and not now.
    /// </summary>
    internal void CloseAtStop() => Close(_ => true, LastSecondOf, "the recording was stopped");

    private void Close(Func<ValueAlarm, bool> isMeant, Func<ValueAlarm, DateTimeOffset> endOf, string because)
    {
        lock (_lock)
        {
            for (var i = 0; i < _alarms.Count; i++)
            {
                if (_alarms[i] is { Ended: null } open && isMeant(open))
                {
                    _alarms[i] = open with { Ended = endOf(open), EndedBecause = because, IsEndTold = true };
                    _isUnsaved = true;
                }
            }

            if (_isUnsaved)
            {
                TrySave();
            }
        }
    }

    public void Confirm(long id, string? name)
    {
        name = name?.Trim();
        if (name is not { Length: > 0 and <= 60 } || name.Any(char.IsControl) || !char.IsLetterOrDigit(name[0]))
        {
            throw new MonitorException("Write your name, with 60 characters at most, so that the list shows who confirmed it.");
        }

        ValueAlarm confirmed;
        lock (_lock)
        {
            var place = _alarms.FindIndex(a => a.Id == id);
            if (place < 0)
            {
                throw new MonitorException("This alarm is not in the list any more.");
            }

            var alarm = _alarms[place];
            if (alarm.ConfirmedBy is { } other)
            {
                throw new MonitorException($"{other} has confirmed this alarm already.");
            }

            _alarms[place] = confirmed = alarm with { ConfirmedAt = _time.GetUtcNow(), ConfirmedBy = name };
            try
            {
                Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Nobody may believe that it is in the list when it is not.
                _alarms[place] = alarm;
                throw new MonitorException($"The confirmation could not be kept. {e.Message}");
            }
        }

        Note($"{name} confirmed the alarm of {confirmed.Name}.", false);
    }

    internal void Told(long id, bool isEnd) => Change(id, a => a with { ToldAt = _time.GetUtcNow(), IsEndTold = isEnd });

    /// <summary>Is over when an alarm began or ended, or after this time.</summary>
    internal Task WaitForNewsAsync(TimeSpan atMost, CancellationToken ct) => _news.WaitAsync(atMost, ct);

    /// <summary>A file of the card that nobody has read yet for its alarms.</summary>
    internal bool IsNew(RecordingInfo file)
    {
        lock (_lock)
        {
            return file.DownloadedAt > _saved.ReadUntil && !_saved.ReadFiles.Contains(file.Name);
        }
    }

    internal void HasRead(RecordingInfo file)
    {
        lock (_lock)
        {
            _saved = _saved with { ReadFiles = [.. _saved.ReadFiles, file.Name] };
            TrySave();
        }
    }

    /// <summary>The names of the files are needed only until all files before them were read.</summary>
    /// <param name="all">After the clock went back, some of them came "later" than the files that came now.</param>
    internal void HasReadAll(IReadOnlyList<RecordingInfo> files, IReadOnlyList<RecordingInfo> all)
    {
        lock (_lock)
        {
            if (_saved.ReadFiles.Count > KeptFiles)
            {
                var until = files.Max(f => f.DownloadedAt);
                var later = all.Where(f => f.DownloadedAt > until).Select(f => f.Name).ToHashSet();
                _saved = _saved with { ReadFiles = [.. _saved.ReadFiles.Where(later.Contains)], ReadUntil = until };
                TrySave();
            }
        }
    }

    /// <summary>The clock went back, perhaps by days. A file that comes now is new, although one that was read came "later".</summary>
    /// <param name="over">The names of the files that came after this time by the old clock, and that nobody has to read.</param>
    internal void ReadFrom(DateTimeOffset now, IReadOnlyList<string> over)
    {
        lock (_lock)
        {
            _saved = _saved with
            {
                ReadFiles = [.. _saved.ReadFiles.Union(over)],
                ReadUntil = _saved.ReadUntil > now ? now : _saved.ReadUntil,
            };
            TrySave();
        }
    }

    /// <summary>Whether the last file that was read came after this time.</summary>
    internal bool HasReadAfter(DateTimeOffset time)
    {
        lock (_lock)
        {
            return _saved.ReadUntil > time;
        }
    }

    /// <summary>
    /// What is still to come was written by a clock that then went back. Nobody knows how long ago that was. So an open alarm
    /// ends with its last second, and a value that is still outside begins another one. The same times come again, and they
    /// are not the samples that the list has already.
    /// </summary>
    internal void CloseWhatIsAhead(DateTimeOffset now)
    {
        var limit = now + MonitorEngine.SmallCorrection;
        var hasClosed = false;
        lock (_lock)
        {
            for (var i = 0; i < _alarms.Count; i++)
            {
                if (_alarms[i] is { IsByOldClock: false } alarm && (alarm.Ended ?? LastSecondOf(alarm)) > limit)
                {
                    hasClosed |= alarm.Ended is null;
                    _alarms[i] = alarm.Ended is null
                        ? alarm with { IsByOldClock = true, Ended = LastSecondOf(alarm), EndedBecause = ValueAlarm.ClockWentBack }
                        : alarm with { IsByOldClock = true };
                    _isUnsaved = true;
                }
            }

            if (_isUnsaved)
            {
                TrySave();
            }
        }

        if (hasClosed)
        {
            Wake();
        }
    }

    private static DateTimeOffset LastSecondOf(ValueAlarm alarm) => alarm.WatchedAt > alarm.LastAt ? alarm.WatchedAt : alarm.LastAt;

    internal void TrySaveAgain()
    {
        lock (_lock)
        {
            if (_isUnsaved)
            {
                TrySave();
            }
        }
    }

    /// <summary>All alarms as a table, for an audit.</summary>
    public string ToCsv() => ToCsv(All());

    public static string ToCsv(IEnumerable<ValueAlarm> alarms)
    {
        var csv = new StringBuilder("\uFEFFBegan,Ended,Input,Sensor,Unit,Alarm,Limit,Worst value,Confirmed by,Confirmed at,Ended because,Sensor setup\n");
        foreach (var a in alarms)
        {
            string?[] cells =
            [
                Iso(a.Began), Iso(a.Ended), $"AI{a.Input}", Words(a.Name), Words(a.Unit), a.Side switch { AlarmSide.High => "above", AlarmSide.Low => "below", _ => "no value" },
                a.Limit is { } limit ? ValueAlarm.Exact(limit) : null, a.Worst is { } worst ? ValueAlarm.Exact(worst) : null,
                Words(a.ConfirmedBy), Iso(a.ConfirmedAt), a.EndedBecause, Words(a.Setup),
            ];
            csv.AppendJoin(',', cells.Select(Cell)).Append('\n');
        }

        return csv.ToString();

        static string? Iso(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        // A spreadsheet would take such words for a formula. The mark is its own sign for text.
        static string? Words(string? text) => text is { Length: > 0 } && "=+-@\t\r＝＋－＠".Contains(text[0]) ? "'" + text : text;
        static string Cell(string? text) => text is null ? "" : text.AsSpan().IndexOfAny(",\"\n") < 0 ? text : $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private ValueAlarm? Change(long id, Func<ValueAlarm, ValueAlarm> change, bool mustSave = true)
    {
        lock (_lock)
        {
            var place = _alarms.FindIndex(a => a.Id == id);
            if (place < 0)
            {
                return null;
            }

            _alarms[place] = change(_alarms[place]);
            _isUnsaved = true;
            if (mustSave)
            {
                TrySave();
            }

            return _alarms[place];
        }
    }

    /// <summary>A full disk must not end a recording. The next look tries again.</summary>
    private void TrySave()
    {
        try
        {
            Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _isUnsaved = true;
        }
    }

    private void Save()
    {
        _saved = _saved with { Alarms = [.. _alarms] };
        PrivateFile.Write(_path, _saved);
        _isUnsaved = false;
    }

    private void Wake()
    {
        try
        {
            _news.Release();
        }
        catch (SemaphoreFullException)
        {
            // It is awake already.
        }
    }
}
