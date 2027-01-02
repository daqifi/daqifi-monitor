using System.Globalization;
using System.IO.Ports;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor;

/// <summary>What the monitor does with the board at this moment, with the bytes of a download.</summary>
public sealed record Activity(string Text, long Done = 0, long Total = 0);

/// <summary>All that the page shows, except the recordings on this computer.</summary>
public sealed record MonitorView(
    string? Host,
    int Port,
    bool Online,
    string? Problem,
    DateTimeOffset? LastSeenAt,
    BoardStatus? Board,
    RecordingPlan? Plan,
    StartedFile? Current,
    DateTimeOffset? NextCollectionAt,
    DateTimeOffset? LastCollectedAt,
    CardSpace? Space,
    IReadOnlyList<CardFile>? CardFiles,
    Activity? Activity,
    IReadOnlyList<MonitorEvent> Events)
{
    /// <summary>Whether the board is on a USB cable.</summary>
    public bool IsUsb { get; init; }

    public CardTrouble? CardTrouble { get; init; }

    /// <summary>The disk of this computer is nearly full, for the owner. Null: it has room for another day.</summary>
    public string? RoomTrouble { get; init; }

    /// <summary>The samples of a recording that comes straight to this computer.</summary>
    public long? LiveRows { get; init; }

    /// <summary>A recording should run, or a file of one has still to come.</summary>
    [JsonIgnore]
    public bool HasWork { get; init; }

    /// <summary>What the board counted in the file that it writes to its card. Null: not known.</summary>
    [JsonIgnore]
    public StreamCounters? Counters { get; init; }

    /// <summary>The inputs at this moment. Null: no samples come straight here. The board gives no voltage while it records to its card.</summary>
    [JsonIgnore]
    public InputValues? Values { get; init; }

    /// <summary>What the owner has set up on the analog inputs. A file has the sensors of its start.</summary>
    public IReadOnlyList<Sensor> Sensors { get; init; } = [];

    /// <summary>The limits of the sensors.</summary>
    public IReadOnlyList<ValueLimit> Limits { get; init; } = [];

    /// <summary>The alarms on values that need somebody, and the newest of the others.</summary>
    public IReadOnlyList<ValueAlarm> ValueAlarms { get; init; } = [];

    /// <summary>The sensors by which other programs get values now. During a live file, those of its start count for its inputs.</summary>
    [JsonIgnore]
    public IReadOnlyList<Sensor> SensorsInUse => Current is { IsLive: true } file && Plan is { } plan
        ? [.. file.Sensors, .. Sensors.Where(s => !plan.Channels.Contains(s.Input))]
        : Sensors;
}

/// <param name="Volts">For each analog input of the recording, by its number.</param>
/// <param name="Digital">For DIO0 and up. Empty if the recording has no digital inputs.</param>
public sealed record InputValues(IReadOnlyDictionary<int, double> Volts, IReadOnlyList<bool> Digital)
{
    /// <summary>Each sensor of the recording with its value. Null: the sensor can't give this voltage.</summary>
    public IReadOnlyList<(Sensor Sensor, double? Value)> Sensors { get; init; } = [];
}

/// <summary>How the card did since the start of the file, as far as the looks at it can tell.</summary>
internal sealed record CardWatch(string File, StreamCounters Last, DateTimeOffset GoodSince)
{
    public int BadLooks { get; init; }

    /// <summary>What the board had streamed when the card last got something.</summary>
    public long StreamedAtLastWrite { get; init; }

    public bool HasLost { get; init; }
}

/// <summary>A request that can't be done as asked. The message is for the user.</summary>
public sealed class MonitorException(string message) : Exception(message);

/// <summary>An input has another sensor than its page knows, or none any more. Nothing was saved.</summary>
public sealed class SensorChangedException(int input, Sensor? now)
    : Exception(now is null ? $"AI{input} has no sensor any more." : $"AI{input} has the sensor {now.Name}.")
{
    public Sensor? Now => now;
}

/// <summary>
/// Keeps the board recording and brings its files here. The board can't send a file while it records, so
/// a collection stops the recording, copies the file and starts the next one. When the card of the board fails,
/// the samples come straight to this computer for a while.
/// One operation at a time talks to the board.
/// </summary>
public sealed class MonitorEngine : ICopyHost, IDisposable
{
    /// <summary>A time server sets a clock back by less than this. The monitor ignores that.</summary>
    internal static readonly TimeSpan SmallCorrection = TimeSpan.FromMinutes(1);

    private const int KeptEvents = 60;
    private const int FailuresBeforeSearch = 3;
    private const int FailuresBetweenSearches = 15;
    private const int FailuresBetweenUsbSearches = 5;
    private const int BadLooksBeforeRestart = 3;
    private const int FailuresBeforeDetour = 3;

    /// <summary>After this time without a sample, the last one is no value of this moment.</summary>
    private static readonly TimeSpan _valuesLast = TimeSpan.FromSeconds(10);

    /// <summary>After a broken connection, the waits between the first tries to record on. Later ones come with the usual looks.</summary>
    private static readonly TimeSpan[] _waitsAfterBreak = [.. new[] { 2, 4, 8, 16, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>A recording that broke off sooner can break off each time, so its next file waits for the usual look.</summary>
    private static readonly TimeSpan _ranWell = TimeSpan.FromMinutes(1);

    private const string NotWhileRecording = "The inputs can be checked only while the board does not record.";
    private const string Stopped = "Recording stopped.";
    private const string StopNotReached = "The stop did not reach the board, so it can still record. The monitor tries again at each look.";
    private const string NoRoom = "The disk of the computer is full. A recording on the SD card goes on there, and its files come when there is room.";
    private const string TakesNoFile = "The disk of the computer takes no file. A recording on the SD card goes on there, and its files come when the disk takes them.";
    private const string Unreadable = "The settings of this board can't be read, so the monitor does not know its board or its recording. "
        + "Choose the board and start the recording again. The board can still record to its card, and all files stay.";
    private const string UnreadableAlarms = "The list of alarms on values can't be read. It is kept beside a new one, as value-alarms.json.unreadable.";
    private const string InDoubt = "The board streams, and nothing proves that it is the recording of the monitor. It can be another program, so the monitor leaves it alone.";

    /// <summary>The slowest recording writes a sector of 512 bytes after some looks, so less than this tells nothing.</summary>
    private const long EnoughToWrite = 4096;

    /// <summary>For so long the card has to take all data until its trouble is over.</summary>
    private static readonly TimeSpan _proof = TimeSpan.FromMinutes(30);

    /// <summary>For so long a start keeps its connection, until the recording is older than each later stream can be.</summary>
    private static readonly TimeSpan _headStart = TimeSpan.FromSeconds(5);

    /// <summary>What stays free on the disk of this computer, so that the monitor can keep its settings and end a file well.</summary>
    private const long RoomToWork = 20_000_000;

    private readonly StateStore _store;
    private readonly RecordingLibrary _library;
    private readonly IBoardFinder _finder;
    private readonly TimeProvider _time;
    private readonly ILogger<MonitorEngine> _log;
    private readonly CardCopier _copier;
    private readonly LimitWatch _liveWatch;
    private readonly LimitWatch _fileWatch;
    private HalfRead? _halfRead;

    /// <summary>
    /// Held while a sample is compared with a limit, and while the owner changes one and its alarm closes. So no sample opens
    /// an alarm for a limit that is gone. Take it before the other lock.
    /// </summary>
    private readonly Lock _limits = new();
    private readonly SemaphoreSlim _board = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _lock = new();

    private SavedState _saved;
    private BoardStatus? _status;
    private DateTimeOffset? _lastSeenAt;
    private string? _problem;
    private int _failures;
    private CardSpace? _space;
    private IReadOnlyList<CardFile>? _cardFiles;
    private Activity? _activity;
    private CardWatch? _watch;

    /// <summary>How many recordings in a row ended between two looks with the card off, without a proof of the reason.</summary>
    private int _endsWithCardOff;
    private LiveRecording? _live;
    private bool _isCopying;
    private string? _roomTrouble;
    private bool _hasNoRoom;

    /// <summary>Whether the time for the next file has come, but this computer can't save anything.</summary>
    private bool _takesNoFile;

    /// <summary>The recordings whose check waits, because its result could not be saved. The log has them already.</summary>
    private readonly HashSet<string> _waitingChecks = [];

    /// <summary>The recording whose samples stopped coming, until its next file runs. Another one has another plan.</summary>
    private RecordingPlan? _interrupted;

    /// <summary>How many of the short waits after a broken connection are over.</summary>
    private int _waitsTaken = _waitsAfterBreak.Length;

    /// <summary>Whether the last change is not on the disk.</summary>
    private bool _isUnsaved;
    private bool _isStopCertain;

    /// <summary>Whether the owner has heard that the last stop did not reach the board, and not yet that it stopped.</summary>
    private bool _owesStop;

    /// <summary>The newest check of a month. <see cref="DeleteMonth"/> needs it, once.</summary>
    private MonthCheck? _monthCheck;
    private volatile bool _isRetired;

    /// <summary>Ends the check of the inputs that runs or waits. Under the lock.</summary>
    private CancellationTokenSource? _check;

    public MonitorEngine(StateStore store, RecordingLibrary library, IBoardFinder finder, TimeProvider time, ILogger<MonitorEngine> log)
    {
        (_store, _library, _finder, _time, _log) = (store, library, finder, time, log);
        _saved = store.Load();
        _copier = new CardCopier(this, library, time);
        Alarms = new AlarmBook(store.PathBeside("value-alarms.json"), time) { Note = Note };
        (_liveWatch, _fileWatch) = (new LimitWatch(Alarms), new LimitWatch(Alarms));
        FreeSpace = library.FreeSpace;

        if (store.WasUnreadable)
        {
            _log.LogError("{Event}", Unreadable);
            (_saved, _isUnsaved) = (_saved with { Events = [new MonitorEvent(time.GetUtcNow(), IsProblem: true, Unreadable)] }, true);
        }

        if (Alarms.WasUnreadable)
        {
            _log.LogError("{Event}", UnreadableAlarms);
            (_saved, _isUnsaved) = (_saved with { Events = [new MonitorEvent(time.GetUtcNow(), IsProblem: true, UnreadableAlarms), .. _saved.Events] }, true);
        }

        // The monitor stopped during a recording straight to this computer. Its file has ended.
        _interrupted = _saved.Current is { IsLive: true } ? _saved.Plan : null;
    }

    /// <summary>The alarms on values.</summary>
    public AlarmBook Alarms { get; }

    /// <summary>The wait between two tries to connect, and between two tries of a card command.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The time between two readings while the owner checks the inputs.</summary>
    private static readonly TimeSpan CheckedMonthCounts = TimeSpan.FromMinutes(1);

    internal TimeSpan CheckEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>After so many readings the check ends. A forgotten page must not keep the board from other programs.</summary>
    internal int CheckMost { get; init; } = 300;

    /// <summary>How long the last samples of a stream may take to arrive after its stop.</summary>
    public TimeSpan LastWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Opens a connection to a board. The third argument decides whether to end a stream that comes over it, and the fourth says whether one can come over the network.</summary>
    internal Func<string, int, Func<StreamFacts, bool>, bool, CancellationToken, Task<BoardSession>> Open { get; init; } =
        (host, port, isOurs, canStream, ct) => BoardSession.OpenAsync(host, port, ct, isOurs, canStream);

    internal Func<TimeSpan, CancellationToken, Task> Wait { get; init; } = Task.Delay;

    /// <summary>The name under which the monitor looks after a board with this serial number already, at another place. Null: it does not.</summary>
    internal Func<string, string?> WhoHas { get; init; } = _ => null;

    /// <summary>The serial number of the board. It is not for the page.</summary>
    internal string? Serial
    {
        get
        {
            lock (_lock)
            {
                return _saved.Serial;
            }
        }
    }

    /// <summary>The time since the computer started.</summary>
    internal Func<RunTime?> Run { get; init; } = RunTime.Read;

    /// <summary>How many bytes are free where the recordings are.</summary>
    internal Func<long> FreeSpace { get; init; }

    /// <summary>Makes the file of a recording that comes straight here.</summary>
    internal Func<string, FileStream> CreateLive { get; init; } = path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 14);

    /// <summary>Brings all bytes of a recording that came straight here to the disk, at its end.</summary>
    internal Action<FileStream> ToDisk { get; init; } = file => file.Flush(flushToDisk: true);

    /// <summary>Whether the clock of the computer follows a time server.</summary>
    internal Func<bool> IsClockSynced { get; init; } = RunTime.IsClockSynced;

    /// <summary>Whether the computer still has this USB port.</summary>
    internal Func<string, bool> PortIsThere { get; init; } =
        port => port.StartsWith('/') ? File.Exists(port) : SerialPort.GetPortNames().Contains(port, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether nothing more comes from the recording straight to the computer.</summary>
    internal bool LiveHasEnded => _live is null or { HasEnded: true };

    public MonitorView View()
    {
        lock (_lock)
        {
            return new MonitorView(
                _saved.Host,
                _saved.Port,
                _status is not null && _problem is null,
                _problem,
                _lastSeenAt,
                _status,
                _saved.Plan,
                _saved.Current,
                NextCollectionAt(),
                _saved.LastCollectedAt,
                _space,
                _cardFiles,
                _activity,
                _saved.Events)
            {
                IsUsb = IsUsb,
                CardTrouble = _saved.CardTrouble,
                RoomTrouble = _roomTrouble,
                LiveRows = _live?.Rows,
                HasWork = _saved.Plan is not null || _saved.Current is not null || _saved.ToCollect.Count > 0,
                Counters = _watch is { } watch && watch.File == _saved.Current?.Name ? watch.Last : null,
                Values = ValuesNow(),
                Sensors = _saved.Sensors,
                Limits = _saved.Limits,
                ValueAlarms = Alarms.ToShow(),
            };
        }
    }

    private InputValues? ValuesNow()
    {
        if (_live is not { HasEnded: false, Last: { } last } || _saved.Plan is not { } plan || _status is not { } status
            || (_time.GetUtcNow() - last.At).Duration() > _valuesLast)
        {
            return null;
        }

        // The board sends the inputs by their numbers. When one is missing, nobody can tell which.
        var inputs = plan.Channels.Order().ToList();
        var scaling = BoardScaling.From(status.Configuration);
        var volts = new Dictionary<int, double>();
        for (var i = 0; i < inputs.Count && last.Analog.Count == inputs.Count; i++)
        {
            if (scaling.ToVolts(inputs[i], last.Analog[i]) is { } value)
            {
                volts[inputs[i]] = value;
            }
        }

        var digital = plan.Digital ? last.Digital.ToArray().SelectMany(b => Enumerable.Range(0, 8).Select(bit => (b >> bit & 1) == 1)).ToList() : [];
        return new InputValues(volts, digital)
        {
            Sensors = (_saved.Current?.Sensors ?? []).Where(s => volts.ContainsKey(s.Input)).Select(s => (s, s.ToValue(volts[s.Input]))).ToList(),
        };
    }

    /// <summary>
    /// One look at the board, and what follows from it: collect the files when it is time, or start again
    /// when the board does not record although it should.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await _board.WaitAsync(ct);
        try
        {
            TrySaveAgain();
            if (_saved.Host is null || _isRetired)
            {
                return;
            }

            if (_takesNoFile)
            {
                // The next file can be far away, and until then nothing else would end the warning.
                CanSave();
            }

            LookAtRoom();
            try
            {
                if (!await IsLiveGoodAsync())
                {
                    await LookAsync(ct);
                    await StartLiveAsync(ct);
                }
            }
            catch (BoardUnreachableException) when (IsTimeToSearch)
            {
                await SearchAgainAsync(ct);
            }
        }
        catch (Exception e) when (IsExpected(e))
        {
            // It is on the page, and the next look tries again.
            _log.LogInformation("{Problem}", OneLine(e.Message));
            ShowProblem(e.Message);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            ShowProblem($"The monitor failed: {e.Message}");
            throw;
        }
        finally
        {
            _board.Release();
        }

        await ReadForAlarmsAsync(ct);
        await CheckRecordingsAsync(ct);
    }

    /// <summary>Keeps the monitor from this board until the hold is given back. Null: the monitor was busy with it all this time.</summary>
    internal async Task<IDisposable?> TryHoldAsync(TimeSpan patience, CancellationToken ct)
    {
        if (patience > TimeSpan.Zero)
        {
            EndCheck();
        }

        return await _board.WaitAsync(patience, ct) ? new Hold(_board) : null;
    }

    /// <summary>The owner has removed the board. A request that came before can't start a recording any more.</summary>
    internal void Retire() => _isRetired = true;

    /// <summary>The wait for the next look. It ends early when a stop left files to copy, or when a recording straight to this computer broke off.</summary>
    public Task WaitForNextLookAsync(TimeSpan every, CancellationToken ct) => _wake.WaitAsync(TakeWait(every), ct);

    /// <summary>How long to wait after this look. Short while the board is away after a broken connection.</summary>
    internal TimeSpan TakeWait(TimeSpan every)
    {
        lock (_lock)
        {
            if (_problem is null || _saved.Plan is null)
            {
                _waitsTaken = _waitsAfterBreak.Length;
            }

            return _waitsTaken < _waitsAfterBreak.Length && _waitsAfterBreak[_waitsTaken++] is var wait && wait < every ? wait : every;
        }
    }

    private void Wake()
    {
        lock (_lock)
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
    }

    private static bool BrokeOffAfterRunningWell(LiveRecording live) => live.Fault is not null && live.LastRow.At - live.FirstRow >= _ranWell;

    public Task ConnectAsync(string host, int port, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("Stop the recording before you choose another board.");
        }

        await FinishStoppedLiveAsync();
        var status = await UseBoardAsync(host, port, async board =>
        {
            var status = await board.GetStatusAsync(ct);
            return WhoHas(status.Serial) is { } name ? throw new MonitorException($"This board is here already, as {name}.") : status;
        }, ct, isAnyBoard: true);
        lock (_lock)
        {
            (_status, _space, _cardFiles, _watch) = (status, null, null, null);
        }

        if (_saved.Current is { } left && status.Serial != _saved.Serial)
        {
            Change(s => s with { Current = null, ToCollect = left.IsLive ? s.ToCollect : [.. s.ToCollect, left] });
            Note($"The stop of {left.Name} did not reach the earlier board, so that one can still record.", isProblem: true);
        }
        else if (_owesStop && status.Serial != _saved.Serial)
        {
            // Its file is finished, but this board can't tell whether the earlier one has stopped.
            Note("The last stop did not reach the earlier board, so that one can still record.", isProblem: true);
        }

        if (_saved.Sensors.Count > 0 && _saved.Serial is not null && status.Serial != _saved.Serial)
        {
            Note("This is another board, and the sensors stay set up as they were. Check that they are connected to the same inputs.");
        }

        // The files stay on the card of their board, and no other board is asked for them.
        var owesStop = _owesStop && status.Serial == _saved.Serial;
        var leftThere = status.Serial == _saved.Serial ? 0 : _saved.ToCollect.Count(_copier.IsHere);
        SaveFirst(s => s with
        {
            Host = host,
            Port = port,
            Serial = status.Serial,
            CardTrouble = null,
            CardFolder = status.Serial == s.Serial ? s.CardFolder : 0,
            ToCollect = s.ToCollect.Select(f => f.Serial is null && s.Serial != status.Serial ? f with { Serial = s.Serial } : f).ToList(),
        });
        _owesStop = owesStop;
        Note(IsUsb ? $"Connected to the board on the USB cable, {host}." : $"Connected to the board at {host}.");
        if (leftThere > 0)
        {
            Note(leftThere == 1
                ? "One recording is still on the card of the earlier board. It comes when you choose that board again."
                : string.Create(CultureInfo.InvariantCulture, $"{leftThere} recordings are still on the card of the earlier board. They come when you choose that board again."));
        }

        if (!status.Recording && !status.StreamsElsewhere)
        {
            await UseBoardAsync(board => TryReadSpaceAsync(board, ct), ct);
        }
    }, ct);

    /// <summary>Sets up what is connected to an input. The file that runs now keeps what it has. It needs no answer of the board.</summary>
    /// <param name="sensor">The sensor of its input from now on.</param>
    /// <param name="mayReplace">Gets what the input has now, or null. Without a yes, nothing changes.</param>
    /// <exception cref="SensorChangedException"><paramref name="mayReplace"/> said no.</exception>
    public void SetSensor(Sensor sensor, Predicate<Sensor?>? mayReplace = null)
    {
        // The load comes from the board, not from the page.
        sensor = sensor with { Name = sensor.Name?.Trim()!, Unit = sensor.Unit?.Trim()!, InputLoad = null };
        lock (_lock)
        {
            if (_saved.Host is null)
            {
                throw new MonitorException("Choose the board first.");
            }

            if (sensor.FindFault(_status?.AnalogChannels is > 0 and var inputs ? inputs : 16) is { } fault)
            {
                throw new MonitorException(fault);
            }

            if (_saved.Limits.Any(l => l.Input == sensor.Input) && _saved.Sensors.First(s => s.Input == sensor.Input).Unit is var unit && unit != sensor.Unit)
            {
                throw new MonitorException($"The limits of this sensor are in {unit}. Turn its alarm off first, and set it again after the change.");
            }

            var others = _saved.Sensors.Where(s => s.Input != sensor.Input).ToList();
            if (others.FirstOrDefault(s => s.Name.Equals(sensor.Name, StringComparison.OrdinalIgnoreCase)) is { } other)
            {
                throw new MonitorException($"AI{other.Input} has this name already.");
            }

            var now = _saved.Sensors.FirstOrDefault(s => s.Input == sensor.Input);
            if (mayReplace?.Invoke(now) == false)
            {
                throw new SensorChangedException(sensor.Input, now);
            }

            SaveChoice(s => s with { Sensors = [.. others.Append(sensor).OrderBy(o => o.Input)] });
        }

        Note($"AI{sensor.Input} is {sensor.Name} now: {sensor.Text}.{FromNextFile}");
    }

    public void RemoveSensor(int input)
    {
        lock (_limits)
        {
            lock (_lock)
            {
                if (_saved.Sensors.All(s => s.Input != input))
                {
                    return;
                }

                SaveChoice(s => s with { Sensors = [.. s.Sensors.Where(o => o.Input != input)], Limits = [.. s.Limits.Where(l => l.Input != input)] });
            }

            Alarms.Close(input, "the sensor was removed");
        }

        Note($"AI{input} has no sensor any more.{FromNextFile}");
    }

    /// <summary>Sets when the value of a sensor is an alarm. Unlike a sensor, a limit counts at once.</summary>
    public void SetLimit(ValueLimit limit)
    {
        Sensor sensor;
        lock (_limits)
        {
            lock (_lock)
            {
                sensor = _saved.Sensors.FirstOrDefault(s => s.Input == limit.Input) ?? throw new MonitorException("Give the input a name and a unit first.");
                if (limit.FindFault() is { } fault)
                {
                    throw new MonitorException(fault);
                }

                limit = limit with { Since = _time.GetUtcNow() };
                SaveChoice(s => s with { Limits = [.. s.Limits.Where(l => l.Input != limit.Input).Append(limit).OrderBy(l => l.Input)] });
            }

            Alarms.Close(limit.Input, "the limits changed");
        }

        Note($"{sensor.Name} gives an alarm now if it is {limit.TextIn(sensor.Unit)}.");
    }

    public void RemoveLimit(int input)
    {
        string name;
        lock (_limits)
        {
            lock (_lock)
            {
                if (_saved.Limits.All(l => l.Input != input))
                {
                    return;
                }

                name = _saved.Sensors.First(s => s.Input == input).Name;
                SaveChoice(s => s with { Limits = [.. s.Limits.Where(l => l.Input != input)] });
            }

            Alarms.Close(input, "the alarm was turned off");
        }

        Note($"{name} gives no alarm any more.");
    }

    /// <summary>What to do with each sample that comes straight here. It uses the newest setup, also if the file began with another one.</summary>
    private Action<DateTimeOffset, IReadOnlyList<int>> WatchLive(RecordingPlan plan, BoardStatus status)
    {
        var inputs = plan.Channels.Order().ToList();
        var scaling = BoardScaling.From(status.Configuration);
        var watched = new WatchedLimits(status.InputLoad);
        return (at, analog) =>
        {
            lock (_limits)
            {
                foreach (var (sensor, limit) in watched.Now(_saved))
                {
                    // When an input is missing in a sample, nobody can tell which.
                    if (inputs.IndexOf(sensor.Input) is >= 0 and var place && analog.Count == inputs.Count && scaling.ToVolts(sensor.Input, analog[place]) is { } volts)
                    {
                        _liveWatch.Take(at, volts, sensor, limit);
                    }
                }
            }
        };
    }

    /// <summary>The sensors that have a limit. The owner can change both at any time, also while a file is read.</summary>
    private sealed class WatchedLimits(double? inputLoad)
    {
        private SavedState? _from;
        private List<(Sensor Sensor, ValueLimit Limit)> _pairs = [];

        public List<(Sensor Sensor, ValueLimit Limit)> Now(SavedState saved)
        {
            // Each change makes a new state, and most of them change no limit.
            if (!ReferenceEquals(saved.Limits, _from?.Limits) || !ReferenceEquals(saved.Sensors, _from?.Sensors))
            {
                _pairs = [.. from l in saved.Limits join s in saved.Sensors on l.Input equals s.Input select (s with { InputLoad = inputLoad }, l)];
            }

            _from = saved;
            return _pairs;
        }
    }

    /// <summary>
    /// The board gives no voltage while it records to its card. So the monitor looks for alarms in each file that comes, in
    /// the order of their times. It reads each file once. One that the disk does not give now, perhaps because another program
    /// holds it, comes again at the next look, and those after it wait.
    /// </summary>
    private async Task ReadForAlarmsAsync(CancellationToken ct)
    {
        Alarms.TrySaveAgain();
        var saved = _saved;
        if (saved.Limits.Count > 0)
        {
            var since = saved.Limits.Min(l => l.Since);
            var files = _library.List()
                .Where(r => r is { Recording: not null, IsLive: false, SamplesFrom: not null } && r.DownloadedAt >= since && Alarms.IsNew(r))
                .OrderBy(r => r.SamplesFrom).ToList();
            var hasAll = files.Count > 0;
            foreach (var file in files)
            {
                if (_status is null && file.Sensors.Count == 0)
                {
                    // Without the load of its inputs, a thermistor has a wrong value. The board tells it when it is back.
                    hasAll = false;
                    break;
                }

                var watched = new WatchedLimits(_status is { } status ? status.InputLoad : file.Sensors[0].InputLoad);
                var taken = _halfRead?.Name == file.Name ? _halfRead.Samples : 0;
                var place = 0L;
                try
                {
                    await foreach (var sample in _library.ReadAsync(file, ct))
                    {
                        if (place++ < taken)
                        {
                            continue;
                        }

                        lock (_limits)
                        {
                            foreach (var (sensor, limit) in watched.Now(_saved))
                            {
                                foreach (var (input, volts) in sample.Volts)
                                {
                                    if (input == sensor.Input)
                                    {
                                        _fileWatch.Take(sample.At, volts, sensor, limit);
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or (IOException and not EndOfStreamException) && !HasWaitedLong(file))
                {
                    if (_halfRead?.Name != file.Name)
                    {
                        _log.LogWarning("{File} can't be read for alarms now, so it comes again. {Message}", file.Name, OneLine(e.Message));
                    }

                    _halfRead = new HalfRead(file.Name, Math.Max(taken, place), _halfRead?.Name == file.Name ? _halfRead.Since : _time.GetUtcNow());
                    hasAll = false;
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Note($"{file.Name} can't be read for alarms. {e.Message}", isProblem: true);
                }

                _halfRead = null;
                Alarms.HasRead(file);
            }

            if (hasAll)
            {
                Alarms.HasReadAll(files);
            }
        }

        if (_saved is { Plan: null, Current: null, ToCollect.Count: 0 })
        {
            Alarms.CloseAtStop();
        }
    }

    /// <summary>A file that never gives its samples must not keep the alarms of all later ones away.</summary>
    private bool HasWaitedLong(RecordingInfo file) => _halfRead?.Name == file.Name && _time.GetUtcNow() - _halfRead.Since >= TimeSpan.FromHours(1);

    /// <param name="Samples">So many were compared already. They must not count twice.</param>
    private sealed record HalfRead(string Name, long Samples, DateTimeOffset Since);

    private string FromNextFile => _saved.Current is null ? "" : " That counts from the next file.";

    private static List<Sensor> SensorsOf(SavedState saved, RecordingPlan plan, BoardStatus status) =>
        [.. saved.Sensors.Where(s => plan.Channels.Contains(s.Input)).Select(s => s with { InputLoad = status.InputLoad })];

    public Task StartAsync(RecordingPlan plan, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("The board records already. Stop that recording first.");
        }

        await FinishStoppedLiveAsync();

        // The trouble of the last recording says nothing about this one: the owner can have changed the card.
        Change(s => s with { CardTrouble = null });
        _endsWithCardOff = 0;
        BoardRefusedException? refusal = null;
        await UseBoardAsync(async board =>
        {
            var status = Seen(await board.GetStatusAsync(ct));
            if (plan.FindFault(status.AnalogChannels) is { } fault)
            {
                throw new MonitorException(fault);
            }

            ThrowIfInUse(status);
            if (status.Recording)
            {
                throw new MonitorException("The board records already. Another program started it.");
            }

            if (_saved.Current is { } left)
            {
                // Its stop never reached the board, and it has ended by itself.
                Change(s => s with { Current = null, ToCollect = left.IsLive ? s.ToCollect : [.. s.ToCollect, left] });
            }

            if (!plan.WithoutCard)
            {
                refusal = await StartOnCardAsync(board, plan, ct);
                Seen(status with { Recording = refusal is null });
            }
        }, ct);
        if (plan.WithoutCard)
        {
            await StartLiveAsync(plan, ct);
        }
        else if (refusal is not null)
        {
            try
            {
                await StartLiveAsync(plan, ct);
            }
            catch (Exception e) when (IsExpected(e))
            {
                // Then it was not the card. What the board said first tells more.
                Change(s => s with { CardTrouble = null });
                throw refusal;
            }
        }

        // Saved only now: a plan that the board refuses would be tried again and again.
        SaveFirst(s => s with { Plan = plan });
        Note(string.Create(CultureInfo.InvariantCulture, $"Recording started: {Describe(plan)}."));
    }, ct);

    /// <summary>
    /// A card can refuse a start and take the next one. Returns the first refusal if it takes none: then the samples
    /// have to come straight here.
    /// </summary>
    private async Task<BoardRefusedException?> StartOnCardAsync(Board board, RecordingPlan plan, CancellationToken ct)
    {
        BoardRefusedException? first = null;
        while (true)
        {
            try
            {
                await StartFileAsync(board, plan, ct);
                return null;
            }
            catch (BoardRefusedException e)
            {
                first ??= e;
                CardFailed($"The board can't start the recording on its SD card. {e.Message}.");
                if (_saved.CardTrouble!.DetourUntil is not null)
                {
                    return first;
                }
            }
        }
    }

    /// <summary>Ends the recording. The files come after it, with a look that does not wait for the next minute.</summary>
    /// <param name="isCertain">
    /// The owner says that the stream of the board has to end, although nothing proves that it is the recording. That
    /// needs a recording whose stop is still open, on the same board.
    /// </param>
    public async Task StopAsync(CancellationToken ct, bool isCertain = false)
    {
        // Before the wait for the board: a collection that runs now then does not start the next file. And
        // if the board can't be reached, the monitor does not start the recording again later.
        var isRunning = DropPlan();
        bool isCopying;
        lock (_lock)
        {
            isCopying = _isCopying;
        }

        if (isCopying)
        {
            // The board has stopped already. The copy ends by itself, and no file starts after it.
            if (isRunning)
            {
                Note(Stopped);
                ThrowIfStopIsUnsaved();
            }

            return;
        }

        await WithBoardAsync(async () =>
        {
            isRunning |= DropPlan();
            _isStopCertain = isCertain;
            try
            {
                await FinishStoppedLiveAsync();
            }
            catch (MonitorException)
            {
                _isStopCertain = false;
                if (_live is { IsBoardStopped: false })
                {
                    _owesStop |= isRunning;
                    if (isRunning && _saved.Current is not { IsInDoubt: true })
                    {
                        Note(StopNotReached, isProblem: true);
                    }

                    throw;
                }

                if (isRunning)
                {
                    Note(Stopped);
                }

                ThrowIfStopIsUnsaved();
                throw;
            }

            try
            {
                await UseBoardAsync(async board =>
                {
                    await LookOrThrowIfInUseAsync(board, ct);
                    await EndFileAsync(board, ct);
                    if (isRunning)
                    {
                        Note(Stopped);
                        isRunning = false;
                    }

                    if (!_saved.ToCollect.Any(_copier.IsHere))
                    {
                        await RestoreWifiAsync(board, ct);
                    }
                }, ct);
            }
            catch (Exception e) when (isRunning && IsExpected(e))
            {
                // A recording that came straight here has ended without the board.
                _owesStop = _saved.Current is not null;
                Note(_saved.Current is null ? Stopped : StopNotReached,
                    isProblem: _saved.Current is not null);
                throw;
            }
            finally
            {
                _isStopCertain = false;
            }

            // The owner is here, so files that did not come before get new tries.
            Change(s => s with { ToCollect = s.ToCollect.Select(f => f with { BrokenDownloads = 0 }).ToList() });
            if (_saved.ToCollect.Any(_copier.IsHere))
            {
                Wake();
            }

            ThrowIfStopIsUnsaved();
        }, ct);
    }

    /// <summary>Collects the files now. A recording goes on in a new file.</summary>
    public Task CollectNowAsync(CancellationToken ct) => WithBoardAsync(async () =>
    {
        LookAtRoom();
        if (_hasNoRoom)
        {
            throw new MonitorException(NoRoom);
        }

        if (_saved.Current is { IsLive: false } && !CanSave())
        {
            throw new MonitorException(TakesNoFile);
        }

        await EndLiveAsync();
        await UseBoardAsync(async board =>
        {
            await LookOrThrowIfInUseAsync(board, ct);
            await CollectAndGoOnAsync(board, retryBroken: true, ct);
        }, ct);
        await StartLiveAsync(ct);
    }, ct);

    /// <summary>Copies one file of the card, also one that another program recorded.</summary>
    public Task FetchAsync(string cardPath, CancellationToken ct) => WithIdleBoardAsync(
        "The board can't send files while it records. Use \"Collect now\".",
        async (board, status) =>
        {
            var file = _cardFiles?.FirstOrDefault(f => f.Path == cardPath)
                       ?? throw new MonitorException("Read the list of the card first.");
            await _copier.CopyAsync(board, file.Path, file.Size, null, status, ct);
        },
        ct);

    /// <summary>Reads which files are on the card. The monitor does not need it: it knows the names of its own files.</summary>
    public Task ListCardAsync(CancellationToken ct) => WithIdleBoardAsync(
        "The board can't read its card while it records.",
        async (board, _) =>
        {
            Show("Reading the card");
            var files = await board.ListFilesAsync(ct);
            lock (_lock)
            {
                _cardFiles = files;
            }
        },
        ct);

    /// <summary>What a question to the owner has to name before <see cref="DeleteMonth"/>.</summary>
    public MonthToDelete GetMonthToDelete(string month) => FindMonth(month) is var found && found.Files.Count > 0
        ? found.Month
        : throw new MonitorException(found.Month.Kept == 0 ? "No recording of this month is here."
            : "The monitor still needs all files of this month. Try it again when they are copied and checked for gaps.");

    /// <summary>
    /// Reads every file that <see cref="DeleteMonth"/> would delete, because another program can replace one and put its old
    /// times back. For many gigabytes this takes minutes. It changes nothing, so the owner can end it.
    /// </summary>
    /// <param name="mark">Of the question that the owner has answered.</param>
    /// <param name="show">Gets how much is read, in percent.</param>
    /// <exception cref="MonitorException">A file is not what came, or can't be read.</exception>
    public async Task CheckMonthAsync(string month, string? mark, Func<int, Task> show, CancellationToken ct)
    {
        // From now on, no earlier check counts. This one can find a file that has changed since then.
        var check = new MonthCheck(mark);
        lock (_lock)
        {
            _monthCheck = check;
        }

        var (found, files) = FindMonth(month);
        ThrowIfChanged(found, files.Count, mark);
        var (done, shown) = (0L, 0);
        await show(0);
        foreach (var (file, _) in files)
        {
            bool isIntact;
            try
            {
                isIntact = await _library.IsIntactAsync(file, ShowMoreAsync, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("{File} can't be read: {Message}", file.Name, OneLine(e.Message));
                throw new MonitorException($"{file.Name} can't be read now, so nothing was deleted. Perhaps another program uses or changes it.");
            }

            if (!isIntact)
            {
                throw new MonitorException(
                    $"{file.Name} has changed since it came, so nothing was deleted. Look at the file in the folder of the recordings.");
            }
        }

        lock (_lock)
        {
            if (_monthCheck != check)
            {
                throw new MonitorException("Another page has checked or deleted a month since then, so this page deleted nothing. Choose \"Delete\" again.");
            }

            check.DoneAt = Now();
        }

        async Task ShowMoreAsync(int count)
        {
            done += count;
            if ((int)(100 * done / Math.Max(1, found.Size)) is var percent && percent != shown)
            {
                shown = percent;
                await show(percent);
            }
        }
    }

    private sealed class MonthCheck(string? mark)
    {
        public string? Mark => mark;

        /// <summary>Null: it still runs, or it found a fault.</summary>
        public Moment? DoneAt { get; set; }
    }

    private static void ThrowIfChanged(MonthToDelete found, int count, string? mark)
    {
        if (count == 0 || found.Mark != mark)
        {
            throw new MonitorException("The recordings of this month have changed since the question, so nothing was deleted. Look at them again.");
        }
    }

    /// <summary>Deletes the recordings of a month on this computer. What is on the card stays there.</summary>
    /// <param name="mark">Of the question that the owner has answered, after <see cref="CheckMonthAsync"/>.</param>
    /// <returns>What happened, for the owner.</returns>
    public string DeleteMonth(string month, string? mark)
    {
        var (found, files) = FindMonth(month);
        ThrowIfChanged(found, files.Count, mark);
        lock (_lock)
        {
            // By the time since the computer started: somebody can set its clock back.
            var isChecked = _monthCheck is { DoneAt: { } at } check && check.Mark == mark && Now().Since(at)?.Most < CheckedMonthCounts;
            _monthCheck = null;
            if (!isChecked)
            {
                throw new MonitorException("The files were not checked just now, so nothing was deleted. Choose \"Delete\" again.");
            }
        }

        var (deleted, size, failed) = (0, 0L, 0);
        foreach (var (file, stamp) in files)
        {
            try
            {
                if (_library.Delete(file, stamp))
                {
                    deleted++;
                    size += file.Size;
                }
                else
                {
                    failed++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
                _log.LogWarning("{File} can't be deleted: {Message}", file.Name, OneLine(e.Message));
            }
        }

        var name = DateOnly.ParseExact(found.Month, "yyyy-MM", CultureInfo.InvariantCulture).ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        var text = $"{Files(deleted)} of {name} deleted on this computer ({Bytes(size)}).";
        if (failed > 0)
        {
            text += $" {Files(failed)} could not be deleted. Perhaps another program uses or changes them.";
        }

        Note(text, isProblem: failed > 0);
        return text;

        static string Files(int count) => string.Create(CultureInfo.InvariantCulture, $"{count:N0} {(count == 1 ? "file" : "files")}");
    }

    private (MonthToDelete Month, IReadOnlyList<(RecordingInfo File, string Stamp)> Files) FindMonth(string month)
    {
        SavedState saved;
        bool isRunning;
        lock (_lock)
        {
            // A stop that did not reach the board leaves no plan, and the board goes on.
            saved = _saved;
            isRunning = saved.Plan is not null || saved.Current is not null || _live is not null || _owesStop;
        }

        // A recording can go on for a year. What it wrote in the months before can go, the month in which it is now can't.
        if (isRunning && (month == MonthOf(_time.GetLocalNow()) || (saved.Current is { } current && month == MonthOf(current.StartedAt))))
        {
            throw new MonitorException("A recording is running in this month, so the month can't be deleted now.");
        }

        // The monitor looks for the files of these to know what it has to copy. Without them, it would copy them again.
        var pending = saved.ToCollect.Append(saved.Current).OfType<StartedFile>().Select(f => f.Name).ToList();
        var files = new List<(RecordingInfo File, string Stamp)>();
        var all = _library.InMonth(month);
        var seen = new StringBuilder();
        foreach (var file in all)
        {
            var canGo = (file.Recording is null || file.Health is not null) && !pending.Exists(p => RecordingLibrary.IsFileOf(file, p));
            var stamp = _library.StampOf(file);
            if (canGo)
            {
                files.Add((file, stamp ?? throw new MonitorException(
                    $"{file.Name} has changed since it came, so this month can't be deleted here. Look at the file in the folder of the recordings.")));
            }

            seen.Append(CultureInfo.InvariantCulture, $"{file.Name}|{file.Size}|{file.Crc32}|{file.StartedAt ?? file.DownloadedAt:O}|{stamp}|{canGo}\n");
        }

        var days = files.Select(f => DateOnly.FromDateTime((f.File.StartedAt ?? f.File.DownloadedAt).DateTime)).Order().ToList();
        return (new MonthToDelete(month, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seen.ToString()))), files.Count, files.Sum(f => f.File.Size),
            days.Count > 0 ? days[0] : null, days.Count > 0 ? days[^1] : null, all.Count - files.Count), files);

        static string MonthOf(DateTimeOffset at) => at.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Shows what the inputs of an idle board measure, until something else needs the board. It keeps the connection all the
    /// time, so that the board can be put back as it was.
    /// </summary>
    /// <param name="ct">The owner has closed the page.</param>
    /// <returns>Why it ended, for the owner.</returns>
    public async Task<string> CheckInputsAsync(Func<IReadOnlyList<InputReading>, Task> show, CancellationToken ct)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        EndCheck(next: end);
        var reason = $"The check ended by itself after {(CheckEvery * CheckMost).TotalMinutes:0} minutes.";
        try
        {
            await HoldBoardAsync(async () =>
            {
                if (_saved.Plan is not null || _saved.Current is not null || _live is not null)
                {
                    throw new MonitorException(NotWhileRecording);
                }

                await UseBoardAsync(async board =>
                {
                    var status = Seen(await board.GetStatusAsync(end.Token));
                    ThrowIfInUse(status);
                    if (status.Recording)
                    {
                        throw new MonitorException(NotWhileRecording);
                    }

                    try
                    {
                        await board.WatchInputsAsync(status.AnalogChannels, CheckEvery, CheckMost, volts => show(Readings(volts, status)), end.Token);
                    }
                    catch (BoardRefusedException e)
                    {
                        // The board is there. Most likely another program has started a stream over its other connection.
                        _log.LogWarning("The check of the inputs ended: {Message}", OneLine(e.Message));
                        reason = "The board gives its inputs no more. Perhaps another program uses it now.";
                    }
                }, end.Token);
            }, end.Token);
        }
        catch (OperationCanceledException) when (end.IsCancellationRequested)
        {
            // Before the first answer.
        }
        finally
        {
            lock (_lock)
            {
                _check = _check == end ? null : _check;
            }
        }

        return end.IsCancellationRequested ? "The check ended, because the board was needed for something else." : reason;
    }

    private List<InputReading> Readings(IReadOnlyList<double?> volts, BoardStatus status)
    {
        // Asked each time, so that the owner sees what a change of a sensor does.
        var sensors = View().Sensors;
        return volts.Select((v, input) =>
        {
            var sensor = sensors.FirstOrDefault(s => s.Input == input);
            return new InputReading(input, v, sensor?.Name, sensor?.Unit, v is { } value ? (sensor is null ? null : sensor with { InputLoad = status.InputLoad })?.ToValue(value) : null);
        }).ToList();
    }

    /// <summary>A check of the inputs gives way to everything else that the owner wants from the board.</summary>
    private void EndCheck(CancellationTokenSource? next = null)
    {
        lock (_lock)
        {
            // Not Cancel(): that would go on with the check here, under the lock.
            _ = _check?.CancelAsync();
            _check = next;
        }
    }

    /// <summary>Also ends a recording that comes straight here, so that the board does not go on sending to nobody.</summary>
    public void Dispose()
    {
        EndCheck();
        Task.Run(EndAsync).Wait(TimeSpan.FromSeconds(10));
        _board.Dispose();

        async Task EndAsync()
        {
            try
            {
                await EndLiveAsync();
            }
            catch (Exception e) when (IsExpected(e))
            {
                // With a full disk, the next start of the monitor finishes the file. The other boards still have to end.
                _log.LogWarning("At the end: {Message}", OneLine(e.Message));
            }
        }
    }

    private async Task LookAsync(CancellationToken ct)
    {
        await UseBoardAsync(async board =>
        {
            var (status, isOurs) = await LookWithoutLiveAsync(board, ct);
            var current = _saved.Current;
            if (!isOurs && (status.StreamsElsewhere || status.Recording))
            {
                return;
            }

            if (_saved.Plan is null)
            {
                await LookWithoutPlanAsync(board, status, current, ct);
            }
            else if (IsAroundCard)
            {
                // The samples come straight here, and the card has its rest. This look is between two files.
                if (current is not null || HasDueCopy)
                {
                    await CollectAsync(board, retryBroken: false, ct);
                }
            }
            else if (!status.Recording && current is null)
            {
                await CollectAndGoOnAsync(board, retryBroken: false, ct);
            }
            else if (!status.Recording)
            {
                await GoOnAfterEndAsync(board, status, current!, ct);
            }
            else if (current is not null && await JudgeCardAsync(board, current, ct) is { } problem && CanSave())
            {
                await RestartAfterCardFailureAsync(board, problem, ct);
            }
            else
            {
                // The counters of the board rise also for writes that failed, so only the file proves what the card has.
                NoteReturn("The board is back and still streams this recording. When its file is here, the check shows if the card took everything.");
                if (NextCollectionAt() is { } next && _time.GetUtcNow() >= next && !_hasNoRoom && CanSave())
                {
                    await CollectAndGoOnAsync(board, retryBroken: false, ct);
                }
            }
        }, ct);
    }

    private bool HasDueCopy => _saved.ToCollect.Any(_copier.IsDue);

    private async Task LookWithoutPlanAsync(Board board, BoardStatus status, StartedFile? current, CancellationToken ct)
    {
        if (!status.Recording)
        {
            NoteLateStop();
        }
        else if (current is not null)
        {
            // A recording of the monitor without a plan: the stop did not reach the board, or the start broke off.
            await EndFileAsync(board, ct);
            Note(Stopped);
            _owesStop = false;
        }

        if (current is not null || (!status.Recording && HasDueCopy))
        {
            await CollectAsync(board, retryBroken: false, ct);
        }
        else if (!status.Recording && _space is null)
        {
            await TryReadSpaceAsync(board, ct);
        }
    }

    /// <summary>The board has ended the recording by itself, and the plan says that it goes on.</summary>
    private async Task GoOnAfterEndAsync(Board board, BoardStatus status, StartedFile current, CancellationToken ct)
    {
        var card = status.StreamsElsewhere ? (IsOff: true, IsOurs: true) : await LookAtCardAsync(board, current, ct);
        if (card.IsOurs)
        {
            var reason = await TryAsync(() => board.GetCardMessageAsync(ct));
            await RestartAfterCardFailureAsync(
                board, "The board switched its SD card off" + (string.IsNullOrEmpty(reason) ? "." : $": {reason}."), ct);
            return;
        }

        Note("The board had stopped the recording by itself. The monitor starts it again.", isProblem: true);
        AddFault("The board stopped by itself, so the end is missing.");
        _endsWithCardOff = card.IsOff ? _endsWithCardOff + 1 : 0;
        if (_endsWithCardOff >= FailuresBeforeDetour)
        {
            // Nobody knows why, but a next file would not get further.
            CardFailed($"The recording ended early {FailuresBeforeDetour} times in a row, and the SD card was off after it.", isLast: true);
        }

        await CollectAndGoOnAsync(board, retryBroken: false, ct);
    }

    /// <summary>
    /// The state of the board, and whether its stream is the recording of the monitor. Every stop, copy and start goes
    /// through here first. A stream that is not known as ours counts as one of another program, also one to the card.
    /// A stream of ours that came here has ended after this: nobody reads it any more.
    /// </summary>
    private async Task<(BoardStatus Status, bool IsOurs)> LookWithoutLiveAsync(Board board, CancellationToken ct)
    {
        var status = await board.GetStatusAsync(_status, _saved.Current is not null, ct);
        if (_saved.Current is not { } current)
        {
            return (Seen(status), false);
        }

        if (status is { Recording: false, StreamsElsewhere: false })
        {
            ForgetMarkInDoubt();
            Doubt(false);
            if (current.IsLive && _live is null)
            {
                Change(s => s with { Current = null });
            }

            return (Seen(status), false);
        }

        var askedAt = Now();
        if (!Owns(await board.GetStreamFactsAsync(status.Interface, ct), askedAt))
        {
            Doubt(true);
            if (status.Interface is null)
            {
                throw new BoardRefusedException("to tell where its stream goes", "it can be the stream of another program");
            }

            return (Seen(status with { Recording = false, StreamsElsewhere = true }), false);
        }

        Doubt(false);
        _endsWithCardOff = 0;
        if (current.IsLive)
        {
            await board.StopRecordingAsync(ct);
            status = status with { Recording = false, StreamsElsewhere = false, Interface = null };

            // Without its name, nobody could finish the file that the disk does not take now.
            if (_live is null)
            {
                Change(s => s with { Current = null });
            }
        }

        return (Seen(status), true);
    }

    /// <summary>
    /// The one place that decides whether a stream is the recording that the monitor started last, and keeps what it saw of it.
    /// The proof is in <see cref="StreamProof"/>.
    /// </summary>
    /// <param name="askedAt">When the question for the samples went out, or before that.</param>
    private bool Owns(StreamFacts facts, Moment askedAt)
    {
        if (_saved.Current is not { } current)
        {
            return false;
        }

        if (facts.Serial != _saved.Serial)
        {
            return IsUnproven("it is another board");
        }

        if (_isStopCertain)
        {
            ForgetMarkInDoubt();
            return true;
        }

        var verdict = StreamProof.Judge(current, facts, Now());
        if (verdict.Doubt is { } doubt)
        {
            IsUnproven(doubt);
            if (verdict.IsReplaced)
            {
                // Later its samples could fit by chance.
                Change(s => s with { Current = s.Current! with { Mark = null } });
            }

            return false;
        }

        Change(s => s with { Current = s.Current! with { SeenSamples = facts.Counters!.Samples, Seen = askedAt, Clock = verdict.Clock } });
        return true;

        // Once for each doubt, so that it does not fill the log.
        bool IsUnproven(string reason)
        {
            if (!current.IsInDoubt)
            {
                _log.LogWarning("No proof that the stream is ours: {Reason}", OneLine(reason));
            }

            return false;
        }
    }

    /// <summary>The counters of a stream in doubt can be those of another program, so they tell nothing about our file.</summary>
    private void ForgetMarkInDoubt() =>
        Change(s => s.Current is { IsInDoubt: true } current ? s with { Current = current with { Mark = null } } : s);

    private Moment Now()
    {
        // First, so that a clock that is corrected right now does not count as right before.
        var isSynced = IsClockSynced();
        return new(_time.GetUtcNow(), Run(), isSynced);
    }

    /// <summary>Keeps for the page that a stream may be the recording, and says it once.</summary>
    private void Doubt(bool isInDoubt)
    {
        if (_saved.Current is not { } current || current.IsInDoubt == isInDoubt)
        {
            return;
        }

        Change(s => s with { Current = current with { IsInDoubt = isInDoubt } });
        if (isInDoubt)
        {
            Note(InDoubt, isProblem: true);
        }
    }

    /// <summary>
    /// Whether the card is off after a recording that ended by itself, and whether that is certainly a failure during our
    /// recording. Without a program on the USB cable, the board stops a while after it lost the card. But another program
    /// can use the board between two looks, with errors of its own, and switch the card off. So only the proof counts.
    /// </summary>
    private async Task<(bool IsOff, bool IsOurs)> LookAtCardAsync(Board board, StartedFile file, CancellationToken ct)
    {
        // After a stream of another program, the card tells nothing about our recording. After a loss of power there are no counters.
        if (file.Mark is null || await board.IsCardOnAsync(ct)
            || await TryAsync(() => board.GetCountersAsync(ct)) is not { Samples: > 0 })
        {
            return (false, false);
        }

        return (true, await OwnCountersAsync(board, file, ct) is not null);
    }

    /// <summary>
    /// The counters that the board has after a stream, if they are those of our file. A stream of another program can begin
    /// and end between two looks and leave our mark there. So there have to be more samples than it could have.
    /// </summary>
    private async Task<StreamCounters?> OwnCountersAsync(Board board, StartedFile file, CancellationToken ct)
    {
        if (file is not { Mark: not null, SeenSamples: not null, Seen: not null })
        {
            return null;
        }

        var facts = await board.GetStreamFactsAsync(null, ct);
        return StreamProof.CountsAreOf(file, facts, Now()) ? facts.Counters : null;
    }

    /// <summary>
    /// Compares the counters with those of the last look. The board goes on sampling when its card takes nothing, so
    /// that it records is no proof. Returns what is wrong, if the recording has to start anew.
    /// </summary>
    private async Task<string?> JudgeCardAsync(Board board, StartedFile current, CancellationToken ct)
    {
        if (await TryAsync(() => board.GetCountersAsync(ct)) is not { } now)
        {
            return null;
        }

        var at = _time.GetUtcNow();
        if (_watch is not { } watch || watch.File != current.Name || now.Samples < watch.Last.Samples)
        {
            var goodSince = _watch is { BadLooks: 0 } before ? before.GoodSince : at;
            watch = new CardWatch(current.Name, new StreamCounters(0, 0, 0, 0, 0, 0), goodSince);
        }

        var lost = now.LostBytes > watch.Last.LostBytes || now.WriteErrors > watch.Last.WriteErrors;
        var wrote = now.WrittenBytes > watch.Last.WrittenBytes && !lost;
        var streamedAtLastWrite = wrote ? now.Bytes : watch.StreamedAtLastWrite;
        var stands = now.Bytes - streamedAtLastWrite >= EnoughToWrite;
        var isBad = lost || (stands && !wrote);
        if (lost && !watch.HasLost)
        {
            Note("The SD card did not take all data. This recording has gaps.", isProblem: true);
        }

        _watch = watch = watch with
        {
            Last = now,
            BadLooks = isBad ? watch.BadLooks + 1 : wrote ? 0 : watch.BadLooks,
            StreamedAtLastWrite = streamedAtLastWrite,
            HasLost = watch.HasLost || lost,
            GoodSince = isBad || at < watch.GoodSince ? at : watch.GoodSince,
        };
        if (_saved.CardTrouble is not null && !isBad && at - watch.GoodSince >= _proof)
        {
            Change(s => s with { CardTrouble = null });
            Note("The SD card takes all data again.");
        }

        // Over WiFi the module has to stay on, and it is what disturbs the card. A new file would lose data too.
        return watch.BadLooks < BadLooksBeforeRestart && (IsUsb || !lost) ? null
            : lost ? "The SD card loses data." : "No data reaches the SD card.";
    }

    /// <summary>
    /// Keeps what the card has, opens it anew and records on. After some failures, or after one over WiFi, the samples
    /// come straight to this computer, and the card gets its next try later.
    /// </summary>
    private async Task RestartAfterCardFailureAsync(Board board, string problem, CancellationToken ct)
    {
        AddFault("The SD card failed during this recording.");
        CardFailed(problem, isLast: !IsUsb);
        if (IsAroundCard)
        {
            // Nothing is recorded during a copy, so the files wait for the next collection.
            await EndFileAsync(board, ct);
            return;
        }

        await CollectAsync(board, retryBroken: false, ct);
        if (_saved.Plan is { } plan)
        {
            await StartFileAsync(board, plan, ct);
            Seen(_status! with { Recording = true });
        }
    }

    private void CardFailed(string problem, bool isLast = false)
    {
        var now = _time.GetUtcNow();
        var trouble = _saved.CardTrouble ?? new CardTrouble(now, problem);
        trouble = trouble with { Text = problem, Failures = trouble.Failures + 1, DetourUntil = null };
        if (isLast || trouble.Failures >= FailuresBeforeDetour)
        {
            var hours = Math.Min(Math.Pow(2, trouble.Detours), CardCopier.LongestWait.TotalHours);
            trouble = trouble with { Detours = trouble.Detours + 1, DetourUntil = now.AddHours(hours) };
        }

        (_watch, _endsWithCardOff) = (null, 0);
        Change(s => s with { CardTrouble = trouble });
        Note(problem + (trouble.DetourUntil is null
            ? " The monitor starts a new file."
            : $" The samples come straight to this computer now, over {(IsUsb ? "USB" : "WiFi")}."), isProblem: true);
    }

    private bool IsUsb => _saved.Host is { } host && BoardSession.IsUsb(host);

    /// <summary>Whether the recording that should run now does not use the card.</summary>
    private bool IsAroundCard =>
        _saved.Plan is { WithoutCard: true }
        || (_saved.CardTrouble?.DetourUntil - _time.GetUtcNow() is { } left
            && left > TimeSpan.Zero && left <= CardCopier.LongestWait + SmallCorrection); // longer: the clock went back

    /// <summary>
    /// Whether a recording comes straight here, and goes on. One that has to end is over after this: it broke off, it
    /// is time for the next file, or the card gets its next try.
    /// </summary>
    private async Task<bool> IsLiveGoodAsync()
    {
        if (_live is not { } live)
        {
            return false;
        }

        if (!live.HasEnded && _saved.Plan is not null && IsAroundCard && !(NextCollectionAt() <= _time.GetUtcNow()))
        {
            SeeLive(live);
            lock (_lock)
            {
                (_lastSeenAt, _problem) = (_time.GetUtcNow(), null);
            }

            return true;
        }

        await EndLiveAsync();
        return false;
    }

    private Task StartLiveAsync(CancellationToken ct) =>
        _saved is { Plan: { } plan, Current: null } && _live is null && IsAroundCard && _status is { StreamsElsewhere: false }
            ? StartLiveAsync(plan, ct)
            : Task.CompletedTask;

    private async Task StartLiveAsync(RecordingPlan plan, CancellationToken ct)
    {
        Show("Starting the recording");
        try
        {
            var now = _time.GetLocalNow();
            var name = NewName("live", now);
            var session = await OpenAsync(_saved.Host!, _saved.Port, ct);
            var status = _status!;

            // Before the start, so that a stream without its reader is known as ours.
            var file = new StartedFile(name, now, plan.Label)
            {
                RateHz = plan.RateHz, IsLive = true, Mark = Board.NewMark(), Interface = IsUsb ? StreamTarget.Usb : StreamTarget.Wifi,
                Sensors = SensorsOf(_saved, plan, status),
            };
            string path;
            try
            {
                SaveFirst(s => s with { Current = file });
                path = _library.BeginLive(new RecordingOrigin(name, plan.RateHz, plan.Label, now, null, []) { Sensors = file.Sensors, Board = status.RecordedBy }, status.Configuration, now);
            }
            catch
            {
                // The board takes one connection only, so one that is left open keeps everybody out.
                await session.DisposeAsync();
                throw;
            }

            var live = await LiveRecording.StartAsync(
                session, IsUsb, new RecordingRequest(plan.Channels, plan.Digital, plan.RateHz, name) { Mark = file.Mark.Value }, status, path, LastWait, RetryDelay, Now, CreateLive, ToDisk, WatchLive(plan, status), ct);
            lock (_lock)
            {
                _live = live;
            }

            _ = WakeAfterBreakAsync(live);
            await Wait(_headStart, ct);
            for (var i = 0; i < 50 && live.Rows < _headStart.TotalSeconds * plan.RateHz && !live.HasEnded; i++)
            {
                await Task.Delay(20, ct);
            }

            SeeLive(live);
            Seen(status with { Recording = true });
            Succeeded();
            NoteNextFile(plan, name);
        }
        catch (Exception e) when (IsExpected(e))
        {
            if (_saved.Current is { IsLive: true } failed)
            {
                _library.FinishLive(failed.Name, null);
                if (e is BoardRefusedException)
                {
                    // Nothing streams. After a lost connection, the next look has to end the stream.
                    Change(s => s with { Current = null });
                }
            }

            Failed(e.Message);
            throw;
        }
        finally
        {
            ShowNothing();
        }
    }

    private async Task WakeAfterBreakAsync(LiveRecording live)
    {
        await live.Ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (BrokeOffAfterRunningWell(live))
        {
            Wake();
        }
    }

    private async Task EndLiveAsync()
    {
        if (_live is not { } live)
        {
            return;
        }

        Show("Stopping the recording");
        await live.StopAsync();
        SeeLive(live);
        var fault = live.Fault is not { } reason ? null
            : reason == LiveRecording.NotSaved ? $"Data is missing after this file. {reason}"
            : $"The connection ended, so data is missing after this file: {reason}";
        RecordingInfo? info;
        try
        {
            info = _saved.Current is { } current ? _library.FinishLive(current.Name, fault, live.FirstRow) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No other step asks the board before the disk has room, and until then it would stream to nobody.
            await StopBoardAsync(live);
            ShowNothing();
            _log.LogWarning("The file of the recording can't be finished: {Message}", OneLine(e.Message));
            throw new IOException("The monitor can't finish the file of the recording on this computer. Is the disk full?", e);
        }

        lock (_lock)
        {
            _live = null;
        }

        if (_status is { } status)
        {
            Seen(status with { Recording = false });
        }

        if (info is not null)
        {
            Note($"{info.Name} is here ({Bytes(info.Size)}).");
            Change(s => s with { LastCollectedAt = _time.GetUtcNow() });
        }

        if (live.DiskError is { } error)
        {
            _log.LogWarning("The samples could not be saved: {Message}", OneLine(error));
        }

        if (fault is not null)
        {
            Note(live.Fault == LiveRecording.NotSaved ? LiveRecording.NotSaved : $"The samples stopped coming. {live.Fault}", isProblem: true);
            _interrupted = _saved.Plan;
            if (BrokeOffAfterRunningWell(live))
            {
                lock (_lock)
                {
                    _waitsTaken = 0;
                }
            }
        }

        ShowNothing();
    }

    /// <summary>
    /// Ends the stream of a recording that came straight here, when its file can't be finished now. Tries again at each look
    /// until the board says that it streams no more.
    /// </summary>
    private async Task StopBoardAsync(LiveRecording live)
    {
        if (live.IsBoardStopped)
        {
            return;
        }

        try
        {
            await UseBoardAsync(async board =>
            {
                var (status, _) = await LookWithoutLiveAsync(board, CancellationToken.None);
                live.IsBoardStopped = status is { Recording: false, StreamsElsewhere: false };
            }, CancellationToken.None);
        }
        catch (Exception e) when (IsExpected(e))
        {
            _log.LogWarning("The stop did not reach the board: {Message}", OneLine(e.Message));
        }

        if (live.IsBoardStopped)
        {
            NoteLateStop();
        }
    }

    private void NoteLateStop()
    {
        if (_owesStop)
        {
            _owesStop = false;
            Note(Stopped);
        }
    }

    /// <summary>
    /// Ends a recording that comes straight here, after its stop. When the disk takes no file, the samples stay, and the next look
    /// makes a recording of them. Until then no other recording can start, and no other board can come: both forget the name of this one.
    /// </summary>
    private async Task FinishStoppedLiveAsync()
    {
        try
        {
            await EndLiveAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (_live is { IsBoardStopped: false })
            {
                throw new MonitorException(_saved.Current is { IsInDoubt: true } ? InDoubt
                    : $"{StopNotReached} It also can't finish the file on this computer. Is the disk full?");
            }

            throw new MonitorException("The recording has stopped, but the monitor can't finish its file on this computer. Is the disk full? It tries again every minute.");
        }
    }

    /// <summary>The list of events has the end of the samples. Without this, the owner can't see there that the recording goes on.</summary>
    private void NoteNextFile(RecordingPlan plan, string name)
    {
        if (ReferenceEquals(plan, _interrupted))
        {
            Note($"The recording goes on in the new file {name}.");
        }

        _interrupted = null;
    }

    /// <summary>
    /// Looks for gaps in the recordings that came. It needs no board, and a long file takes its time. A recording with
    /// files that are still on the card gets its mark too, and a new one when they are here.
    /// </summary>
    private async Task CheckRecordingsAsync(CancellationToken ct)
    {
        var waiting = _library.List()
            .Where(r => r is { Recording: not null, Health: null })
            .Select(r => r.Recording!)
            .Distinct();
        foreach (var recording in waiting.ToList())
        {
            RecordingHealth health;
            try
            {
                health = await _library.CheckAsync(recording, isWhole: _saved.ToCollect.All(f => f.Name != recording), ct);
                _waitingChecks.Remove(recording);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The page shows that the recording is not checked yet. The next look tries again. It can be this file only.
                if (_waitingChecks.Add(recording))
                {
                    _log.LogWarning("The check of {Recording} has to wait, because its result can't be saved: {Message}", recording, OneLine(e.Message));
                }

                continue;
            }

            var note = $"{recording} has gaps. {health.Text}";
            if (health.State == HealthState.Gaps && _saved.Events.All(e => e.Text != note))
            {
                Note(note, isProblem: true);
            }
        }
    }

    /// <summary>Over USB, the module has no power while the monitor records or reads the card. After it, the board is in the network again.</summary>
    private Task RestoreWifiAsync(Board board, CancellationToken ct) => SetWifiPowerAsync(board, true, ct);

    private async Task SetWifiPowerAsync(Board board, bool isOn, CancellationToken ct)
    {
        if (!IsUsb)
        {
            return;
        }

        try
        {
            await board.SetWifiPowerAsync(isOn, ct);
        }
        catch (BoardRefusedException e)
        {
            // For a copy or after a recording. A copy is checked, so it can be tried with the module on.
            Note(e.Message, isProblem: true);
        }
    }

    private void AddFault(string fault) => Change(s => s.Current is { } current && !current.Faults.Contains(fault)
        ? s with { Current = current with { Faults = [.. current.Faults, fault] } }
        : s);

    /// <summary>Asks for something that a recording does not need. A refusal is no reason to give up.</summary>
    private static async Task<T?> TryAsync<T>(Func<Task<T>> ask)
        where T : class
    {
        try
        {
            return await ask();
        }
        catch (BoardRefusedException)
        {
            return null;
        }
    }

    private async Task CollectAndGoOnAsync(Board board, bool retryBroken, CancellationToken ct)
    {
        await CollectAsync(board, retryBroken, ct);
        if (_saved.Plan is { } plan && !IsAroundCard)
        {
            try
            {
                await StartFileAsync(board, plan, ct);
                Seen(_status! with { Recording = true });
            }
            catch (BoardRefusedException e)
            {
                // These inputs and this rate worked before, so it is the card.
                CardFailed($"The board can't start the recording on its SD card. {e.Message}.");
            }
        }
    }

    /// <summary>Stops the recording, if it still runs. Its file waits for the copy. Only for a stream that is ours, after a look.</summary>
    private async Task EndFileAsync(Board board, CancellationToken ct)
    {
        Show("Stopping the recording");
        if (_status is { Recording: true } or { StreamsElsewhere: true })
        {
            await board.StopRecordingAsync(ct);
            Seen(_status with { Recording = false, StreamsElsewhere = false, Interface = null });
        }

        if (_saved.Current is { } ended)
        {
            ended = await WithCountersAsync(board, ended, ct);
            Change(s => s with { Current = null, ToCollect = [.. s.ToCollect, ended] });
        }

        if (_status!.IsOld)
        {
            // Now it tells the rest. The recording has ended without that too.
            try
            {
                Seen(await board.GetStatusAsync(ct));
            }
            catch (BoardRefusedException e)
            {
                _log.LogWarning("After the stop: {Message}", OneLine(e.Message));
            }
        }
    }

    /// <summary>
    /// Stops the recording and copies what the monitor does not have yet. A file that does not come through
    /// stays on the list for the next time. After some broken downloads it waits longer and longer, so that it can't
    /// keep the board from recording. It never leaves the list: a real board gave files that it had refused before.
    /// </summary>
    private async Task CollectAsync(Board board, bool retryBroken, CancellationToken ct)
    {
        await EndFileAsync(board, ct);
        if (_status!.IsOld)
        {
            // The files need the scaling of the board.
            Seen(await board.GetStatusAsync(ct));
        }

        SetCopying(true);
        try
        {
            await CopyWaitingAsync(board, _status!, retryBroken, ct);
        }
        finally
        {
            // Before the look at the plan. So a stop during the copy ends here, and a later one waits for the board.
            SetCopying(false);
        }

        if (_saved.Plan is null)
        {
            await RestoreWifiAsync(board, ct);
        }
    }

    private void SetCopying(bool isCopying)
    {
        lock (_lock)
        {
            _isCopying = isCopying;
        }
    }

    private async Task CopyWaitingAsync(Board board, BoardStatus status, bool retryBroken, CancellationToken ct)
    {
        // After a loss of power the module is on, and it disturbs the reading of the card too.
        await SetWifiPowerAsync(board, false, ct);
        await _copier.CopyWaitingAsync(board, status, retryBroken, ct);
        await TryReadSpaceAsync(board, ct);
        Change(s => s with { LastCollectedAt = _time.GetUtcNow() });
    }

    /// <summary>The counters stay until the next start, but not without power. They count only with the proof that they are of this file.</summary>
    private async Task<StartedFile> WithCountersAsync(Board board, StartedFile file, CancellationToken ct)
    {
        var expected = (_time.GetUtcNow() - file.StartedAt).TotalSeconds * file.RateHz;
        if (await OwnCountersAsync(board, file, ct) is not { } counters
            || counters.Samples + counters.LostSamples > (expected * 1.02) + (5 * file.RateHz))
        {
            return file;
        }

        List<string> faults = [.. file.Faults];
        if (counters.WriteErrors > 0)
        {
            faults.Add(counters.WriteErrors == 1
                ? "The SD card had a write error."
                : string.Create(CultureInfo.InvariantCulture, $"The SD card had {counters.WriteErrors} write errors."));
        }

        if (counters.LostBytes > 0)
        {
            faults.Add($"The SD card did not take up to {Bytes(counters.LostBytes)}.");
        }

        if (counters.LostSamples > 0)
        {
            faults.Add(string.Create(CultureInfo.InvariantCulture, $"The board lost {counters.LostSamples} samples."));
        }

        return file with { Counted = counters.Samples, Faults = faults };
    }

    /// <summary>From now on, no recording should run. Returns whether one should have run until now.</summary>
    private bool DropPlan()
    {
        if (_saved.Plan is null)
        {
            return false;
        }

        Change(s => s with { Plan = null });
        _owesStop = false;
        return true;
    }

    /// <summary>
    /// A file is called by the time of its start. That time comes twice when the clock goes back, so a name that is
    /// in use here or waits on the card gets the next free second.
    /// </summary>
    private string NewName(string kind, DateTimeOffset now)
    {
        for (var at = now; ; at = at.AddSeconds(1))
        {
            var name = $"{kind}_{at.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.bin";
            if (_saved.Current?.Name != name && _saved.ToCollect.All(f => f.Name != name) && !_library.Has(name))
            {
                return name;
            }
        }
    }

    private async Task StartFileAsync(Board board, RecordingPlan plan, CancellationToken ct)
    {
        Show("Starting the recording");
        var now = _time.GetLocalNow();
        var name = NewName("log", now);

        // Before the start: if the connection ends right after it, the file is still known.
        var file = new StartedFile(name, now, plan.Label)
        {
            RateHz = plan.RateHz, Mark = Board.NewMark(), Interface = StreamTarget.Card, GoesOnAfterRestart = plan.GoesOnAfterRestart,
            Sensors = SensorsOf(_saved, plan, _status!),
        };
        SaveFirst(s => s with
        {
            Current = file,
            // The way around the card ends here. Its old time must not come back with the clock of the computer.
            CardTrouble = s.CardTrouble is { } trouble ? trouble with { DetourUntil = null } : null,
        });
        try
        {
            // The module disturbs the card, and nobody needs it with a cable. If it stays on, the card gets no recording.
            if (IsUsb)
            {
                await board.SetWifiPowerAsync(false, ct);
            }

            if (_saved.CardTrouble is not null)
            {
                await board.RestartCardAsync(ct);
            }

            await board.StartRecordingAsync(new RecordingRequest(plan.Channels, plan.Digital, plan.RateHz, name) { Mark = file.Mark.Value }, ct);
            await SeeStartAsync(board, file, ct);
            NoteNextFile(plan, name);
        }
        catch (BoardRefusedException)
        {
            Change(s => s with { Current = null });
            throw;
        }
    }

    /// <summary>
    /// Another program can't start a stream while this connection is open. So the samples of these seconds and the starting
    /// stamp tell the recording from each later one. Without them it runs too, but a stop needs the owner.
    /// </summary>
    private async Task SeeStartAsync(Board board, StartedFile file, CancellationToken ct)
    {
        try
        {
            await Wait(_headStart, ct);
            var askedAt = Now();
            var asked = _time.GetLocalNow();
            var counters = await board.GetCountersAsync(ct);

            // The board counted at some moment between the question and the answer.
            var counted = asked + ((_time.GetLocalNow() - asked) / 2);
            file = file with
            {
                SeenSamples = counters.Samples,
                Seen = askedAt,
                // The last sample is half a step old on average.
                FirstSampleAt = counters.Samples > 0 ? counted.AddSeconds(-((counters.Ticks ?? counters.Samples) - 0.5) / file.RateHz) : null,
            };
            Change(s => s with { Current = file });
            if (await board.GetStreamClockAsync(counters, ct) is { } clock)
            {
                Change(s => s with { Current = file with { Clock = clock } });
            }
        }
        catch (Exception e) when (e is BoardRefusedException or BoardUnreachableException)
        {
            _log.LogWarning("After the start: {Message}", OneLine(e.Message));
        }
    }

    /// <summary>The samples that came here are the proof for a stream that goes on without its reader.</summary>
    private void SeeLive(LiveRecording live)
    {
        Change(s => s.Current is { IsLive: true } current ? s with { Current = current with { Seen = live.LastRow, SeenSamples = live.Rows } } : s);
    }

    /// <summary>The free space is good to know. A card that does not tell it must not keep the board from recording.</summary>
    private async Task TryReadSpaceAsync(Board board, CancellationToken ct)
    {
        var space = await TryAsync(() => board.GetSpaceAsync(ct));
        lock (_lock)
        {
            _space = space;
        }
    }

    /// <summary>
    /// A port that is gone is no passing trouble like a bad network: the cable is out, or in another socket. While the
    /// port is there, only the board is silent. A search opens every port, also those of other programs, so it waits then.
    /// </summary>
    private bool IsTimeToSearch => IsUsb
        && !PortIsThere(_saved.Host!)
            ? _failures % FailuresBetweenUsbSearches == 1
            : _failures % FailuresBetweenSearches == FailuresBeforeSearch;

    /// <summary>
    /// The board has another address after a restart of the router, or another port in another USB socket. Its serial
    /// number finds it again.
    /// </summary>
    private async Task SearchAgainAsync(CancellationToken ct)
    {
        Show(IsUsb ? "Looking for the board on the USB cables and in the network" : "Looking for the board in the network");
        try
        {
            var found = (await _finder.FindAsync(ct)).FirstOrDefault(b => b.Serial == _saved.Serial);
            if (found is not null && found.Host != _saved.Host)
            {
                Change(s => s with { Host = found.Host, Port = found.Port });
                Note($"The board has the new address {found.Host}.");
                await LookAsync(ct);
            }
        }
        finally
        {
            ShowNothing();
        }
    }

    private Task WithBoardAsync(Func<Task> action, CancellationToken ct)
    {
        EndCheck();
        return HoldBoardAsync(action, ct);
    }

    private async Task HoldBoardAsync(Func<Task> action, CancellationToken ct)
    {
        await _board.WaitAsync(ct);
        try
        {
            if (_isRetired)
            {
                throw new MonitorException("This board was removed.");
            }

            await action();
        }
        catch (Exception e) when (IsExpected(e))
        {
            throw new MonitorException(e.Message);
        }
        finally
        {
            _board.Release();
        }
    }

    /// <summary>For what the board does only while it does not record.</summary>
    private Task WithIdleBoardAsync(string refusal, Func<Board, BoardStatus, Task> use, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_live is not null)
        {
            throw new MonitorException(refusal);
        }

        await UseBoardAsync(async board =>
        {
            var status = Seen(await board.GetStatusAsync(ct));
            ThrowIfInUse(status);
            if (status.Recording)
            {
                throw new MonitorException(refusal);
            }

            await SetWifiPowerAsync(board, false, ct);
            try
            {
                await use(board, status);
            }
            catch (BoardRefusedException)
            {
                await RestoreWifiAsync(board, ct);
                throw;
            }

            await RestoreWifiAsync(board, ct);
        }, ct);
    }, ct);

    private Task UseBoardAsync(Func<Board, Task> use, CancellationToken ct) =>
        _saved.Host is { } host
            ? UseBoardAsync(host, _saved.Port, async board =>
            {
                await use(board);
                return true;
            }, ct)
            : throw new MonitorException("Choose a board first.");

    /// <summary>Opens a short connection for one operation, and remembers if the board could be reached.</summary>
    private async Task<T> UseBoardAsync<T>(string host, int port, Func<Board, Task<T>> use, CancellationToken ct, bool isAnyBoard = false)
    {
        try
        {
            await using var session = await OpenAsync(host, port, ct, isAnyBoard);
            var result = await use(new Board(session) { BusyRetryDelay = RetryDelay });
            Succeeded();
            return result;
        }
        catch (Exception e) when (IsExpected(e))
        {
            Failed(e.Message);
            throw;
        }
        finally
        {
            ShowNothing();
        }
    }

    /// <param name="isAnyBoard">
    /// Whether the owner chooses this board now. After a change in the network another one can have the address of ours, and
    /// then a search has to find ours.
    /// </param>
    private async Task<BoardSession> OpenAsync(string host, int port, CancellationToken ct, bool isAnyBoard = false)
    {
        var session = await TryToOpenAsync(host, port, ct);
        if (!isAnyBoard && string.IsNullOrEmpty(_saved.Serial))
        {
            // The page saves both. In a file written by hand it can be missing, and without it no stream is ever ours.
            // The board is good without the disk too, so a full one must not cost the connection.
            Change(s => s with { Serial = session.Serial });
        }

        if (isAnyBoard || string.IsNullOrEmpty(_saved.Serial) || session.Serial == _saved.Serial)
        {
            return session;
        }

        await session.DisposeAsync();
        throw new BoardUnreachableException($"Another board answers at {host}.");
    }

    private async Task<BoardSession> TryToOpenAsync(string host, int port, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var askedAt = Now();
                return await Open(host, port, facts => Owns(facts, askedAt), _saved.Current is { IsLive: true }, ct);
            }
            catch (BoardInUseException) when (_saved.Current is not null && host == _saved.Host)
            {
                Doubt(true);
                throw new BoardInUseException(InDoubt);
            }
            catch (BoardUnreachableException) when (attempt < 3)
            {
                // Right after a client is gone, the board can still refuse the next one.
                await Task.Delay(RetryDelay * attempt, ct);
            }
        }
    }

    /// <summary>The board, the network or a full disk. All of them can pass.</summary>
    private static bool IsExpected(Exception e) =>
        e is BoardUnreachableException or BoardRefusedException or BoardInUseException or IOException or UnauthorizedAccessException;

    private async Task LookOrThrowIfInUseAsync(Board board, CancellationToken ct)
    {
        var (status, isOurs) = await LookWithoutLiveAsync(board, ct);
        if (!isOurs)
        {
            ThrowIfInUse(status with { StreamsElsewhere = status.StreamsElsewhere || status.Recording });
        }
    }

    private void ThrowIfInUse(BoardStatus status)
    {
        if (status.StreamsElsewhere)
        {
            throw new MonitorException(_saved.Current is { IsInDoubt: true } ? InDoubt : "Another program streams from the board. Stop it there first.");
        }
    }

    private void Succeeded()
    {
        NoteReturn("The board is back.");
        lock (_lock)
        {
            (_failures, _problem) = (0, null);
            _lastSeenAt = _time.GetUtcNow();
        }
    }

    /// <summary>Says once that a board is here again whose loss is in the list of events.</summary>
    private void NoteReturn(string text)
    {
        lock (_lock)
        {
            if (_failures < FailuresBeforeSearch)
            {
                return;
            }

            _failures = 0;
        }

        Note(text);
    }

    private void Failed(string problem)
    {
        int failures;
        lock (_lock)
        {
            _problem = problem;
            if (_waitsTaken < _waitsAfterBreak.Length)
            {
                // The usual looks count. A router that starts again is no reason to search yet.
                return;
            }

            failures = ++_failures;
        }

        // Not each time: a board that is off for a night would fill the list.
        if (failures == FailuresBeforeSearch)
        {
            Note(problem, isProblem: true);
        }
    }

    /// <summary>A look can also fail without the board, for example on a full disk. Without this, the last good state would stay.</summary>
    private void ShowProblem(string problem)
    {
        lock (_lock)
        {
            _problem = problem;
        }
    }

    private BoardStatus Seen(BoardStatus status)
    {
        lock (_lock)
        {
            _status = status;
            _lastSeenAt = _time.GetUtcNow();
        }

        return status;
    }

    /// <summary>
    /// A file that finds no room here would only cost the samples of the pause. So the board goes on then, and the owner
    /// hears of a full disk a day before.
    /// </summary>
    private void LookAtRoom()
    {
        long free;
        try
        {
            free = FreeSpace();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("The free space is not known: {Message}", OneLine(e.Message));
            return;
        }

        var (waits, perDay) = (0d, 0d);
        if (_saved.Plan is { } plan)
        {
            // A row has about 10 bytes, and each input up to 2 more.
            perDay = TimeSpan.FromDays(1).TotalSeconds * plan.RateHz * (10 + (2 * plan.Channels.Count));
            waits = _saved.Current is { IsLive: false } current ? perDay * Math.Max(0, (_time.GetUtcNow() - current.StartedAt).TotalDays) : 0;
        }

        var hadNoRoom = _hasNoRoom;
        _hasNoRoom = _saved.Plan is not null && free < RoomToWork + waits;
        _takesNoFile &= _saved is { Plan: not null, Current: not null };
        var trouble = _hasNoRoom ? NoRoom
            : _takesNoFile ? TakesNoFile
            : _saved.Plan is not null && free < RoomToWork + waits + perDay
                ? $"The disk of the computer has only {Bytes(free)} free. This recording needs up to {Bytes((long)perDay)} a day." : null;
        lock (_lock)
        {
            _roomTrouble = trouble;
        }

        if (_hasNoRoom != hadNoRoom && _saved.Plan is not null)
        {
            Note(_hasNoRoom ? NoRoom : "The disk of the computer has room again.", isProblem: _hasNoRoom);
        }
    }

    /// <summary>
    /// Whether this computer can save a start now. Without that, no next file could begin after the stop, as with a disk that
    /// became read-only. Free space doesn't tell it, so this saves the state once more.
    /// </summary>
    private bool CanSave()
    {
        var couldNot = _takesNoFile;
        try
        {
            SaveFirst(s => s);
            _takesNoFile = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("The next file has to wait: {Message}", OneLine(e.Message));
            _takesNoFile = true;
        }

        if (_takesNoFile != couldNot)
        {
            lock (_lock)
            {
                _roomTrouble = _takesNoFile ? TakesNoFile : null;
            }

            Note(_takesNoFile ? TakesNoFile : "The disk of the computer takes files again.", isProblem: _takesNoFile);
        }

        return !_takesNoFile;
    }

    /// <summary>
    /// When the next file is due. A start that is still to come is from before the clock went back. Nobody knows how long ago that
    /// was, so the file is due now, and the next one starts by the new clock.
    /// </summary>
    private DateTimeOffset? NextCollectionAt()
    {
        if (_saved is not { Plan.CollectEveryMinutes: { } minutes, Current: { } current })
        {
            return null;
        }

        var now = _time.GetUtcNow();
        return current.StartedAt - now > SmallCorrection ? now : current.StartedAt.AddMinutes(minutes);
    }

    /// <summary>
    /// Keeps what has happened, or what the owner wants now. It counts at once. A disk that takes no file must keep neither a
    /// stop from the board nor the samples from their file, so the next look saves it then.
    /// </summary>
    private void Change(Func<SavedState, SavedState> change)
    {
        lock (_lock)
        {
            (_saved, _isUnsaved) = (change(_saved), true);
            TrySaveAgain();
        }
    }

    /// <summary>For a step that must not go on before the disk has it. Nothing changes when it fails. A start is one: after a restart, its stream must be known.</summary>
    private void SaveFirst(Func<SavedState, SavedState> change)
    {
        lock (_lock)
        {
            var next = change(_saved);
            _store.Save(next);
            (_saved, _isUnsaved) = (next, false);
        }
    }

    /// <summary>For what the owner sets up. It counts only when the disk has it, and else the owner hears that.</summary>
    private void SaveChoice(Func<SavedState, SavedState> change)
    {
        try
        {
            SaveFirst(change);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MonitorException($"The monitor can't save this on the computer. Is the disk full? {e.Message}");
        }
    }

    /// <summary>The recording has ended, but the file on the disk still asks for it.</summary>
    private void ThrowIfStopIsUnsaved()
    {
        lock (_lock)
        {
            if (_isUnsaved)
            {
                throw new MonitorException("The recording has stopped, but the monitor can't save that on this computer. Is the disk full? "
                    + "If the monitor restarts before it can save, it starts the recording again.");
            }
        }
    }

    /// <summary>A disk that was full or locked for a moment must not leave an old state behind until the next change.</summary>
    private void TrySaveAgain()
    {
        lock (_lock)
        {
            if (!_isUnsaved)
            {
                return;
            }

            try
            {
                SaveFirst(s => s);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("The settings can't be saved now: {Message}", OneLine(e.Message));
            }
        }
    }

    private void Note(string text, bool isProblem = false)
    {
        _log.LogInformation("{Event}", OneLine(text));
        Change(s => s with { Events = [new MonitorEvent(_time.GetUtcNow(), isProblem, text), .. s.Events.Take(KeptEvents - 1)] });
    }

    /// <summary>Text of the page or of the board must not add a line of its own to the log.</summary>
    private static string OneLine(string text) => text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private void Show(string text, long done = 0, long total = 0)
    {
        lock (_lock)
        {
            _activity = new Activity(text, done, total);
        }
    }

    private void ShowNothing()
    {
        lock (_lock)
        {
            _activity = null;
        }
    }

    private static string Describe(RecordingPlan plan) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{plan.Channels.Count} {(plan.Channels.Count == 1 ? "input" : "inputs")} at {plan.RateHz} Hz")
        + (plan.CollectEveryMinutes is { } minutes
            ? string.Create(CultureInfo.InvariantCulture, $", collected every {minutes} minutes")
            : "");

    internal static string Bytes(long count) => count switch
    {
        >= 1_000_000 => (count / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1_000 => (count / 1e3).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => count.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    SavedState ICopyHost.Saved => _saved;

    bool ICopyHost.IsUsb => IsUsb;

    void ICopyHost.Change(Func<SavedState, SavedState> change) => Change(change);

    void ICopyHost.Note(string text, bool isProblem) => Note(text, isProblem);

    void ICopyHost.Log(string text) => _log.LogWarning("{Message}", OneLine(text));

    void ICopyHost.Show(string text, long done, long total) => Show(text, done, total);

    private sealed class Hold(SemaphoreSlim board) : IDisposable
    {
        public void Dispose() => board.Release();
    }
}
