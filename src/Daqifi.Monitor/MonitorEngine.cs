using System.Globalization;
using System.IO.Ports;
using System.Text.Json.Serialization;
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
}

/// <param name="Volts">For each analog input of the recording, by its number.</param>
/// <param name="Digital">For DIO0 and up. Empty if the recording has no digital inputs.</param>
public sealed record InputValues(IReadOnlyDictionary<int, double> Volts, IReadOnlyList<bool> Digital);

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

/// <summary>
/// Keeps the board recording and brings its files here. The board can't send a file while it records, so
/// a collection stops the recording, copies the file and starts the next one. When the card of the board fails,
/// the samples come straight to this computer for a while.
/// One operation at a time talks to the board.
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    private const int KeptEvents = 60;
    private const int FailuresBeforeSearch = 3;
    private const int FailuresBetweenSearches = 15;
    private const int FailuresBetweenUsbSearches = 5;
    private const int MaxBrokenDownloads = 3;
    private const int BadLooksBeforeRestart = 3;
    private const int FailuresBeforeDetour = 3;

    /// <summary>After this time without a sample, the last one is no value of this moment.</summary>
    private static readonly TimeSpan _valuesLast = TimeSpan.FromSeconds(10);

    private const int UsbInterface = 0;
    private const int WifiInterface = 1;
    private const int CardInterface = 2;

    private const string Stopped = "Recording stopped.";
    private const string CableHelps = "Over a USB cable, a board can give files that it refuses over WiFi.";
    private const string NoRoom = "The disk of the computer is full. A recording on the SD card goes on there, and its files come when there is room.";
    private const string Unreadable = "The settings of this board can't be read, so the monitor does not know its board or its recording. "
        + "Choose the board and start the recording again. The board can still record to its card, and all files stay.";
    private const string InDoubt = "The board streams, and nothing proves that it is the recording of the monitor. It can be another program, so the monitor leaves it alone.";

    /// <summary>
    /// How much the clocks of the board and of the computer may differ. Up to 1,000 Hz, the timer of the board adds less
    /// than 0.0001: it counts at 10.5 MHz.
    /// </summary>
    private const double ClockError = 0.0005;

    /// <summary>The slowest recording writes a sector of 512 bytes after some looks, so less than this tells nothing.</summary>
    private const long EnoughToWrite = 4096;

    /// <summary>For so long the card has to take all data until its trouble is over.</summary>
    private static readonly TimeSpan _proof = TimeSpan.FromMinutes(30);

    /// <summary>How late the answer with the samples of a stream may come. The greeting over USB can take some seconds.</summary>
    private static readonly TimeSpan _slack = TimeSpan.FromSeconds(10);

    /// <summary>A clock that Linux calls synchronized is off by less than this.</summary>
    private static readonly TimeSpan _syncedWithin = TimeSpan.FromSeconds(16);

    /// <summary>For so long a start keeps its connection, until the recording is older than each later stream can be.</summary>
    private static readonly TimeSpan _headStart = TimeSpan.FromSeconds(5);

    /// <summary>What stays free on the disk of this computer, so that the monitor can keep its settings and end a file well.</summary>
    private const long RoomToWork = 20_000_000;

    private static readonly TimeSpan _longestWait = TimeSpan.FromHours(8);

    private readonly StateStore _store;
    private readonly RecordingLibrary _library;
    private readonly IBoardFinder _finder;
    private readonly TimeProvider _time;
    private readonly ILogger<MonitorEngine> _log;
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

    /// <summary>Whether the last change is not on the disk.</summary>
    private bool _isUnsaved;
    private bool _isStopCertain;
    private volatile bool _isRetired;

    public MonitorEngine(StateStore store, RecordingLibrary library, IBoardFinder finder, TimeProvider time, ILogger<MonitorEngine> log)
    {
        (_store, _library, _finder, _time, _log) = (store, library, finder, time, log);
        _saved = store.Load();
        FreeSpace = library.FreeSpace;

        if (store.WasUnreadable)
        {
            _log.LogError("{Event}", Unreadable);
            (_saved, _isUnsaved) = (_saved with { Events = [new MonitorEvent(time.GetUtcNow(), IsProblem: true, Unreadable)] }, true);
        }
    }

    /// <summary>The wait between two tries to connect, and between two tries of a card command.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the last samples of a stream may take to arrive after its stop.</summary>
    public TimeSpan LastWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Opens a connection to a board. The third argument decides whether to end a stream that comes over the cable.</summary>
    internal Func<string, int, Func<StreamFacts, bool>, CancellationToken, Task<BoardSession>> Open { get; init; } =
        (host, port, isOurs, ct) => BoardSession.OpenAsync(host, port, ct, isOurs);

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
        return new InputValues(volts, digital);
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

        await CheckRecordingsAsync(ct);
    }

    /// <summary>Keeps the monitor from this board until the hold is given back. Null: the monitor was busy with it all this time.</summary>
    internal async Task<IDisposable?> TryHoldAsync(TimeSpan patience, CancellationToken ct) => await _board.WaitAsync(patience, ct) ? new Hold(_board) : null;

    /// <summary>The owner has removed the board. A request that came before can't start a recording any more.</summary>
    internal void Retire() => _isRetired = true;

    /// <summary>The wait for the next look. It ends early when a stop left files to copy.</summary>
    public Task WaitForNextLookAsync(TimeSpan every, CancellationToken ct) => _wake.WaitAsync(every, ct);

    public Task ConnectAsync(string host, int port, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("Stop the recording before you choose another board.");
        }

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

        // The files stay on the card of their board, and no other board is asked for them.
        var leftThere = status.Serial == _saved.Serial ? 0 : _saved.ToCollect.Count(IsHere);
        Change(s => s with
        {
            Host = host,
            Port = port,
            Serial = status.Serial,
            CardTrouble = null,
            CardFolder = status.Serial == s.Serial ? s.CardFolder : 0,
            ToCollect = s.ToCollect.Select(f => f.Serial is null && s.Serial != status.Serial ? f with { Serial = s.Serial } : f).ToList(),
        });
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

    public Task StartAsync(RecordingPlan plan, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("The board records already. Stop that recording first.");
        }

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
        Change(s => s with { Plan = plan });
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
            }

            return;
        }

        await WithBoardAsync(async () =>
        {
            isRunning |= DropPlan();
            await EndLiveAsync();
            _isStopCertain = isCertain;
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

                    if (!_saved.ToCollect.Any(IsHere))
                    {
                        await RestoreWifiAsync(board, ct);
                    }
                }, ct);
            }
            catch (Exception e) when (isRunning && IsExpected(e))
            {
                // A recording that came straight here has ended without the board.
                Note(_saved.Current is null ? Stopped : "The stop did not reach the board, so it can still record. The monitor tries again at each look.",
                    isProblem: _saved.Current is not null);
                throw;
            }
            finally
            {
                _isStopCertain = false;
            }

            // The owner is here, so files that did not come before get new tries.
            Change(s => s with { ToCollect = s.ToCollect.Select(f => f with { BrokenDownloads = 0 }).ToList() });
            if (_saved.ToCollect.Any(IsHere) && _wake.CurrentCount == 0)
            {
                _wake.Release();
            }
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
            await CopyAsync(board, file.Path, file.Size, null, status, ct);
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

    /// <summary>Also ends a recording that comes straight here, so that the board does not go on sending to nobody.</summary>
    public void Dispose()
    {
        Task.Run(EndLiveAsync).Wait(TimeSpan.FromSeconds(10));
        _board.Dispose();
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
                // A recording of the monitor without a plan: the stop did not reach the board, or the start broke off.
                if (current is not null
                    || (!status.Recording && _saved.ToCollect.Any(IsDue)))
                {
                    if (current is not null && status.Recording)
                    {
                        await EndFileAsync(board, ct);
                        Note(Stopped);
                    }

                    await CollectAsync(board, retryBroken: false, ct);
                }
                else if (!status.Recording && _space is null)
                {
                    await TryReadSpaceAsync(board, ct);
                }
            }
            else if (IsAroundCard)
            {
                // The samples come straight here, and the card has its rest. This look is between two files.
                if (current is not null || _saved.ToCollect.Any(IsDue))
                {
                    await CollectAsync(board, retryBroken: false, ct);
                }
            }
            else if (!status.Recording)
            {
                if (current is null)
                {
                    await CollectAndGoOnAsync(board, retryBroken: false, ct);
                }
                else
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
            }
            else if (current is not null && await JudgeCardAsync(board, current, ct) is { } problem)
            {
                await RestartAfterCardFailureAsync(board, problem, ct);
            }
            else
            {
                // The counters of the board rise also for writes that failed, so only the file proves what the card has.
                NoteReturn("The board is back and still streams this recording. When its file is here, the check shows if the card took everything.");
                if (NextCollectionAt() is { } next && _time.GetUtcNow() >= next && !_hasNoRoom)
                {
                    await CollectAndGoOnAsync(board, retryBroken: false, ct);
                }
            }
        }, ct);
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
            if (current.IsLive)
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
            Change(s => s with { Current = null });
        }

        return (Seen(status), true);
    }

    /// <summary>
    /// The one decision whether a stream is the recording that the monitor started last. The board does not tell the name
    /// of its file during a stream. So the board has to be the same one, the stream has to go where ours went, the mark and
    /// the rate of our start have to be on the board. Then either the stream began at the same place on the counter of the board,
    /// or it has more samples than a stream could have that began after the monitor last saw ours. In all other cases the owner decides.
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

        if (current.Mark is null || facts is not { Mark: { } mark, RateHz: { } rate, Interface: { } target, Counters: { } counters })
        {
            return IsUnproven(
                current.Mark is null ? "a later stream has replaced it"
                : $"the board did not tell {(facts.Interface is null ? "where it streams" : facts.Mark is null ? "the largest file" : facts.RateHz is null ? "the rate" : "the counters")}. {facts.Refusal}");
        }

        // When the board loses its card, it goes on over USB, to nobody. Then this same stream has written to the card.
        var isAround = target == UsbInterface && current.Interface == CardInterface && counters is not { WrittenBytes: <= 0, WriteErrors: <= 0 };
        // The samples that came here can be one more than the board counts.
        if (mark != current.Mark || rate != current.RateHz || (target != current.Interface && !isAround) || counters.Samples + 1 < current.SeenSamples)
        {
            return IsReplaced(string.Create(
                CultureInfo.InvariantCulture,
                $"mark {mark} for {current.Mark}, rate {rate} for {current.RateHz}, target {target} for {current.Interface}, {counters.Samples} samples after {current.SeenSamples}"));
        }

        if (current is not { SeenSamples: { } seen, Seen: { } seenAt })
        {
            return IsUnproven("its samples were not seen after the start");
        }

        // A program that sets no largest file leaves our mark there. So the stream has to have begun where ours did, or it must
        // have more samples than one that began after the last look. Lost samples don't count here: the board can count one in two places.
        var clock = SameStart(current, facts.Clock, seenAt);
        if (Now().Since(seenAt) is var (least, most))
        {
            var numbers = string.Create(
                CultureInfo.InvariantCulture,
                $"{counters.Samples} samples and {counters.LostSamples} lost, after {seen} samples {least.TotalSeconds:0.0} to {most.TotalSeconds:0.0} seconds before");
            double Samples(TimeSpan time) => time.TotalSeconds * current.RateHz;
            var error = Samples(most) * ClockError;
            var slack = Samples(_slack) + error;
            var isAhead = counters.Samples - seen - Samples(most) > slack;
            var isBehind = counters.Samples + counters.LostSamples - seen - Samples(least) < -slack;
            if (isAhead || isBehind)
            {
                return IsReplaced(numbers);
            }

            if (clock is null && counters.Samples <= MostSamples(most, current.RateHz))
            {
                return IsUnproven(numbers);
            }
        }
        else if (clock is null)
        {
            // After a restart of the computer, only its clock tells how long that took. A wrong one can be right at a later look.
            return IsUnproven(!current.GoesOnAfterRestart
                ? "the computer restarted, and the owner has not allowed to go on alone then"
                : "the computer restarted, and the starting stamp does not prove it together with a clock that follows a time server");
        }

        Change(s => s with { Current = s.Current! with { SeenSamples = counters.Samples, Seen = askedAt, Clock = clock ?? facts.Clock } });
        return true;

        // Another stream, so ours has ended. Later its samples could fit by chance.
        bool IsReplaced(string reason)
        {
            IsUnproven(reason);
            Change(s => s with { Current = s.Current! with { Mark = null } });
            return false;
        }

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

    /// <summary>
    /// The place of a stream on the counter of the board, if it began where ours did. The counter begins again after about 102 s,
    /// so a stream that began exactly so much later looks the same. It lasts that much less, and the time since the last look shows this.
    /// After a restart that time is from the clock of the computer, which could be wrong by just a turn. So it counts only when the owner allowed it, and when it
    /// followed a time server at both looks. Then that time is off by 32 s at most.
    /// </summary>
    private StreamClock? SameStart(StartedFile file, StreamClock? now, Moment seenAt)
    {
        if (file.Clock is not { } earlier || now?.After(earlier) is not { } clock)
        {
            return null;
        }

        var moment = Now();
        var clocks = TimeSpan.Zero;
        if (moment.Since(seenAt)?.Most is not { } passed)
        {
            clocks = 2 * _syncedWithin;
            if (!file.GoesOnAfterRestart || !moment.IsSynced || !seenAt.IsSynced)
            {
                return null;
            }

            passed = moment.At - seenAt.At;
        }

        // All errors can come together and make the other stream look right. So they count twice: in what we accept, and in what it shows.
        var error = _slack + (passed * ClockError);
        var canBeOff = (2 * error) + clocks + TimeSpan.FromSeconds(StreamClock.MostSeconds);
        return passed >= TimeSpan.Zero && canBeOff < clock.Turn && (clock.Since(earlier) - passed).Duration() <= error ? clock : null;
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
        if (file is not { Mark: { } mark, SeenSamples: { } seen, Seen: { } seenAt })
        {
            return null;
        }

        var facts = await board.GetStreamFactsAsync(null, ct);
        return facts.Mark == mark && facts.RateHz == file.RateHz && facts.Counters is { } counters && counters.Samples + 1 >= seen
            && Now().Since(seenAt) is var (_, most) && counters.Samples > MostSamples(most, file.RateHz)
            ? counters
            : null;
    }

    /// <summary>What a stream can have at most that began after the last look at ours.</summary>
    private static double MostSamples(TimeSpan time, int rate) => (time.TotalSeconds * rate * (1 + ClockError)) + 1;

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
            GoodSince = isBad ? at : watch.GoodSince,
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
            var hours = Math.Min(Math.Pow(2, trouble.Detours), _longestWait.TotalHours);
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
        _saved.Plan is { WithoutCard: true } || _saved.CardTrouble?.DetourUntil > _time.GetUtcNow();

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
                RateHz = plan.RateHz, IsLive = true, Mark = Board.NewMark(), Interface = IsUsb ? UsbInterface : WifiInterface,
            };
            string path;
            try
            {
                Change(s => s with { Current = file });
                path = _library.BeginLive(new RecordingOrigin(name, plan.RateHz, plan.Label, now, null, []), status.Configuration, now);
            }
            catch
            {
                // The board takes one connection only, so one that is left open keeps everybody out.
                await session.DisposeAsync();
                throw;
            }

            var live = await LiveRecording.StartAsync(
                session, IsUsb, new RecordingRequest(plan.Channels, plan.Digital, plan.RateHz, name) { Mark = file.Mark.Value }, status, path, LastWait, RetryDelay, Now, ToDisk, ct);
            lock (_lock)
            {
                _live = live;
            }

            await Wait(_headStart, ct);
            for (var i = 0; i < 50 && live.Rows < _headStart.TotalSeconds * plan.RateHz && !live.HasEnded; i++)
            {
                await Task.Delay(20, ct);
            }

            SeeLive(live);
            Seen(status with { Recording = true });
            Succeeded();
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

    private async Task EndLiveAsync()
    {
        if (_live is not { } live)
        {
            return;
        }

        Show("Stopping the recording");
        await live.StopAsync();
        SeeLive(live);
        var fault = live.Fault is { } reason ? $"The connection ended, so data is missing after this file: {reason}" : null;
        var info = _saved.Current is { } current ? _library.FinishLive(current.Name, fault, live.FirstRow) : null;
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

        if (fault is not null)
        {
            Note($"The samples stopped coming. {live.Fault}", isProblem: true);
        }

        ShowNothing();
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
            var health = await _library.CheckAsync(recording, isWhole: _saved.ToCollect.All(f => f.Name != recording), ct);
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
        foreach (var started in _saved.ToCollect.Where(f => IsHere(f) && (retryBroken || IsDue(f))).ToList())
        {
            // Counted before the try, so that it also holds when the connection ends or the computer stops.
            CountBroken(started.Name);
            try
            {
                await CopyRecordingAsync(board, started, status, ct);
            }
            catch (BoardRefusedException e)
            {
                // The card can't give this file. The connection is good, so the next one can still come.
                Note(IsUsb ? e.Message : $"{e.Message}. {CableHelps}", isProblem: true);
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The disk of this computer. The board must not wait for it without a recording.
                Note($"{started.Name} can't be saved here. {e.Message}", isProblem: true);
                break;
            }
            catch (BoardUnreachableException) when (!IsUsb && started.BrokenDownloads + 1 == MaxBrokenDownloads)
            {
                Note($"{started.Name} did not come in full after {MaxBrokenDownloads} tries. The monitor tries it again later. {CableHelps}", isProblem: true);
                throw;
            }

            Change(s => s with
            {
                ToCollect = s.ToCollect.Where(f => f.Name != started.Name).Select(f => f with { BrokenDownloads = 0 }).ToList(),
            });
            _library.ForgetHealth(started.Name);
        }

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

    /// <summary>
    /// Copies a recording of the monitor by its name, without the list of the card. The board goes on in log_…-1.bin,
    /// log_…-2.bin and so on at the largest file size, and after each write error. It notes each file when it closes it.
    /// So after a loss of power, the last file is not in the note, and the monitor tries the next names. A file that
    /// can't be read does not keep the others there. One that ended the connection comes last at the next try.
    /// </summary>
    private async Task CopyRecordingAsync(Board board, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        var noted = await board.GetPartsAsync(started.Name, ct) ?? [];
        var isWholeNote = noted.Count > 0 && started.Counted is not null;
        var stem = Path.GetFileNameWithoutExtension(started.Name);
        var missing = 0;
        var hasFolder = false;
        BoardRefusedException? refusal = null;
        Func<Task>? last = null;
        for (var part = 0; part < noted.Count || (!isWholeNote && missing < 2); part++)
        {
            var path = part < noted.Count ? noted[part].Path : null;
            var name = path is not null ? path[(path.LastIndexOf('/') + 1)..]
                : part == 0 ? started.Name : string.Create(CultureInfo.InvariantCulture, $"{stem}-{part}.bin");
            var first = part == 0 ? started : started with { StartedAt = default, FirstSampleAt = null };
            if (name == started.BrokenPart && _library.FindCardName(name) is null)
            {
                missing = 0;
                last = async () =>
                {
                    if (!await CopyPartAsync(path, name, first, isNext: false))
                    {
                        Note($"{name} is not on the card.", isProblem: true);
                    }
                };
                continue;
            }

            bool isThere;
            try
            {
                if (_library.FindCardName(name) is { } here)
                {
                    // It can have come from another folder than the last file: of another recording, or before a change of boards.
                    isThere = true;
                    Change(s => s with { CardFolder = FolderOf(here.CardPath) });
                }
                else
                {
                    isThere = await CopyPartAsync(path, name, first, isNext: part > 0 && hasFolder);
                }
            }
            catch (BoardRefusedException e)
            {
                refusal ??= e;
                missing += path is null ? 1 : 0;
                continue;
            }

            if (isThere)
            {
                missing = 0;
                hasFolder |= path is null;
                continue;
            }

            missing += path is null ? 1 : 0;
            if (part == 0 || path is not null)
            {
                Note($"{name} is not on the card.", isProblem: true);
            }
        }

        if (last is not null)
        {
            await last();
        }

        if (refusal is not null)
        {
            throw refusal;
        }

        if (hasFolder && _library.List().All(r => r.Recording != started.Name))
        {
            Note($"{started.Name} is empty on the card.", isProblem: true);
        }

        async Task<bool> CopyPartAsync(string? path, string name, StartedFile first, bool isNext)
        {
            try
            {
                return path is null
                    ? await CopyFromAnyFolderAsync(board, name, first, status, isNext, ct)
                    : await TryCopyAsync(board, path, first, status, ct);
            }
            catch (BoardUnreachableException)
            {
                Change(s => s with { ToCollect = s.ToCollect.Select(f => f.Name == started.Name ? f with { BrokenPart = name } : f).ToList() });
                throw;
            }
        }
    }

    private async Task<bool> TryCopyAsync(Board board, string path, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        try
        {
            await CopyAsync(board, path, null, started, status, ct);
            return true;
        }
        catch (BoardRefusedException e) when (e.IsMissingFile)
        {
            return false;
        }
    }

    /// <summary>A full folder makes the board use the next one: none, P001, P002 and so on. The search begins at the last one.</summary>
    private async Task<bool> CopyFromAnyFolderAsync(Board board, string name, StartedFile started, BoardStatus status, bool isNext, CancellationToken ct)
    {
        // The next file of a recording is in the same folder, or in the one after it.
        for (var i = 0; i <= (isNext ? 1 : Board.MaxFolder); i++)
        {
            var folder = (_saved.CardFolder + i) % (Board.MaxFolder + 1);
            var path = folder == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"P{folder:000}/{name}");
            if (await TryCopyAsync(board, path, started, status, ct))
            {
                Change(s => s with { CardFolder = folder });
                return true;
            }
        }

        return false;
    }

    /// <summary>The number of the folder in a path on the card, as P003/log_1.bin.</summary>
    private static int FolderOf(string path) =>
        path.Split('/') is [.., ['P', _, _, _] folder, _] && int.TryParse(folder.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>After some broken downloads, the tries are 1, 2, 4 and then 8 hours apart.</summary>
    private bool IsDue(StartedFile file) => IsHere(file) &&
        (file.BrokenDownloads < MaxBrokenDownloads
        || file.LastTriedAt is not { } last
        || _time.GetUtcNow() - last >= TimeSpan.FromHours(Math.Min(Math.Pow(2, file.BrokenDownloads - MaxBrokenDownloads), _longestWait.TotalHours)));

    /// <summary>Whether the board that is chosen now has this file on its card.</summary>
    private bool IsHere(StartedFile file) => file.Serial is null || file.Serial == _saved.Serial;

    private void CountBroken(string name) => Change(s => s with
    {
        ToCollect = s.ToCollect.Select(f => f.Name == name ? f with { BrokenDownloads = f.BrokenDownloads + 1, LastTriedAt = _time.GetUtcNow() } : f).ToList(),
    });

    /// <summary>From now on, no recording should run. Returns whether one should have run until now.</summary>
    private bool DropPlan()
    {
        if (_saved.Plan is null)
        {
            return false;
        }

        Change(s => s with { Plan = null });
        return true;
    }

    private async Task CopyAsync(
        Board board, string cardPath, long? size, StartedFile? started, BoardStatus status, CancellationToken ct)
    {
        var name = cardPath[(cardPath.LastIndexOf('/') + 1)..];
        Show($"Downloading {name}");
        var info = await _library.AddAsync(
            board,
            cardPath,
            size,
            started is null ? null : new RecordingOrigin(
                started.Name, started.RateHz, started.Label, started.StartedAt == default ? null : started.StartedAt, started.Counted, started.Faults)
            {
                FirstSampleAt = started.FirstSampleAt,
            },
            status.Configuration,
            _time.GetUtcNow(),
            new ActivityProgress(this, $"Downloading {name}"),
            ct);
        if (info is not null)
        {
            Note($"{name} is here ({Bytes(info.Size)}).");
        }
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
            RateHz = plan.RateHz, Mark = Board.NewMark(), Interface = CardInterface, GoesOnAfterRestart = plan.GoesOnAfterRestart,
        };
        Change(s => s with { Current = file });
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

    private async Task WithBoardAsync(Func<Task> action, CancellationToken ct)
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
            lock (_lock)
            {
                (_saved, _isUnsaved) = (_saved with { Serial = session.Serial }, true);
            }

            TrySaveAgain();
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
                return await Open(host, port, facts => Owns(facts, askedAt), ct);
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
            (_problem, failures) = (problem, ++_failures);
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
        var trouble = _hasNoRoom ? NoRoom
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

    private DateTimeOffset? NextCollectionAt() =>
        _saved is { Plan.CollectEveryMinutes: { } minutes, Current: { } current } ? current.StartedAt.AddMinutes(minutes) : null;

    private void Change(Func<SavedState, SavedState> change)
    {
        lock (_lock)
        {
            (_saved, _isUnsaved) = (change(_saved), true);
            _store.Save(_saved);
            _isUnsaved = false;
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
                Change(s => s);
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

    private static string Bytes(long count) => count switch
    {
        >= 1_000_000 => (count / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1_000 => (count / 1e3).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => count.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    /// <summary>Reports at once. <see cref="Progress{T}"/> reports later, from another thread, also after the end.</summary>
    private sealed class ActivityProgress(MonitorEngine engine, string text) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => engine.Show(text, value.Done, value.Total);
    }

    private sealed class Hold(SemaphoreSlim board) : IDisposable
    {
        public void Dispose() => board.Release();
    }
}
