using System.Globalization;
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
    IReadOnlyList<MonitorEvent> Events);

/// <summary>A request that can't be done as asked. The message is for the user.</summary>
public sealed class MonitorException(string message) : Exception(message);

/// <summary>
/// Keeps the board recording and brings its files here. The board can't send a file while it records, so
/// a collection stops the recording, copies the file and starts the next one.
/// One operation at a time talks to the board.
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    private const int KeptEvents = 60;
    private const int FailuresBeforeSearch = 3;
    private const int FailuresBetweenSearches = 15;
    private const int MaxBrokenDownloads = 3;

    private readonly StateStore _store;
    private readonly RecordingLibrary _library;
    private readonly IBoardFinder _finder;
    private readonly TimeProvider _time;
    private readonly ILogger<MonitorEngine> _log;
    private readonly BoardDoor? _door;
    private readonly SemaphoreSlim _board = new(1, 1);
    private readonly Lock _lock = new();

    private SavedState _saved;
    private BoardStatus? _status;
    private DateTimeOffset? _lastSeenAt;
    private string? _problem;
    private int _failures;
    private CardSpace? _space;
    private IReadOnlyList<CardFile>? _cardFiles;
    private Activity? _activity;

    public MonitorEngine(StateStore store, RecordingLibrary library, IBoardFinder finder, TimeProvider time, ILogger<MonitorEngine> log, BoardDoor? door = null)
    {
        (_store, _library, _finder, _time, _log, _door) = (store, library, finder, time, log, door);
        _saved = store.Load();
    }

    /// <summary>The wait between two tries to connect, and between two tries of a card command.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The size at which the board goes on in the next file.</summary>
    public long SplitsAt { get; init; } = Board.MaxFileSize;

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
                _saved.Events);
        }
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
            if (_saved.Host is null)
            {
                return;
            }

            try
            {
                await LookAsync(ct);
            }
            catch (BoardUnreachableException) when (_failures % FailuresBetweenSearches == FailuresBeforeSearch)
            {
                await SearchAgainAsync(ct);
            }
        }
        catch (Exception e) when (IsExpected(e))
        {
            // It is on the page, and the next look tries again.
            _log.LogInformation("{Problem}", e.Message);
        }
        finally
        {
            _board.Release();
        }
    }

    public Task ConnectAsync(string host, int port, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("Stop the recording before you choose another board.");
        }

        var status = await UseBoardAsync(host, port, board => board.GetStatusAsync(ct), ct);
        lock (_lock)
        {
            (_status, _space, _cardFiles) = (status, null, null);
        }

        Change(s => s with { Host = host, Port = port, Serial = status.Serial });
        Note($"Connected to the board at {host}.");
        if (!status.Recording && !status.StreamsElsewhere)
        {
            await UseBoardAsync(board => ReadSpaceAsync(board, ct), ct);
        }
    }, ct);

    public Task StartAsync(RecordingPlan plan, CancellationToken ct) => WithBoardAsync(async () =>
    {
        if (_saved.Plan is not null)
        {
            throw new MonitorException("The board records already. Stop that recording first.");
        }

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

            await StartFileAsync(board, plan, ct);
            // Saved only now: a plan that the board refuses would be tried again and again.
            Change(s => s with { Plan = plan });
            Seen(status with { Recording = true });
            Note(string.Create(CultureInfo.InvariantCulture, $"Recording started: {Describe(plan)}."));
        }, ct);
    }, ct);

    public async Task StopAsync(CancellationToken ct)
    {
        // Before the wait for the board: a collection that runs now then does not start the next file. And
        // if the board can't be reached, the monitor does not start the recording again later.
        DropPlan();
        await WithBoardAsync(async () =>
        {
            DropPlan();
            await UseBoardAsync(async board =>
            {
                ThrowIfInUse(Seen(await board.GetStatusAsync(ct)));
                await CollectAsync(board, retryBroken: true, ct);
            }, ct);
        }, ct);
    }

    /// <summary>Collects the files now. A recording goes on in a new file.</summary>
    public Task CollectNowAsync(CancellationToken ct) => WithBoardAsync(
        () => UseBoardAsync(async board =>
        {
            ThrowIfInUse(Seen(await board.GetStatusAsync(ct)));
            await CollectAndGoOnAsync(board, retryBroken: true, ct);
        }, ct),
        ct);

    /// <summary>Copies one file of the card, also one that another program recorded.</summary>
    public Task FetchAsync(string cardPath, CancellationToken ct) => WithBoardAsync(
        () => UseBoardAsync(async board =>
        {
            var status = Seen(await board.GetStatusAsync(ct));
            ThrowIfInUse(status);
            if (status.Recording)
            {
                throw new MonitorException("The board can't send files while it records. Use \"Collect now\".");
            }

            var file = _cardFiles?.FirstOrDefault(f => f.Path == cardPath)
                       ?? throw new MonitorException("Read the list of the card first.");
            await CopyAsync(board, file.Path, file.Size, null, status, ct);
        }, ct),
        ct);

    /// <summary>Reads which files are on the card. The monitor does not need it: it knows the names of its own files.</summary>
    public Task ListCardAsync(CancellationToken ct) => WithBoardAsync(
        () => UseBoardAsync(async board =>
        {
            var status = Seen(await board.GetStatusAsync(ct));
            ThrowIfInUse(status);
            if (status.Recording)
            {
                throw new MonitorException("The board can't read its card while it records.");
            }

            Show("Reading the card");
            var files = await board.ListFilesAsync(ct);
            lock (_lock)
            {
                _cardFiles = files;
            }
        }, ct),
        ct);

    /// <summary>The boards in this network, and the one that connected by itself.</summary>
    public async Task<IReadOnlyList<FoundBoard>> FindBoardsAsync(CancellationToken ct)
    {
        var found = await _finder.FindAsync(ct);
        return _door?.Serial is { } serial ? [new FoundBoard("The board that calls in", serial, BoardDoor.Host, 0), .. found] : found;
    }

    public void Dispose() => _board.Dispose();

    private async Task LookAsync(CancellationToken ct)
    {
        await UseBoardAsync(async board =>
        {
            var status = Seen(await board.GetStatusAsync(ct));
            if (status.StreamsElsewhere)
            {
                return;
            }

            if (_saved.Plan is null)
            {
                // A recording of the monitor without a plan: the stop did not reach the board, or the start broke off.
                if (_saved.Current is not null
                    || (!status.Recording && _saved.ToCollect.Any(f => f.BrokenDownloads < MaxBrokenDownloads)))
                {
                    await CollectAsync(board, retryBroken: false, ct);
                }
                else if (!status.Recording && _space is null)
                {
                    await ReadSpaceAsync(board, ct);
                }

                return;
            }

            if (!status.Recording)
            {
                if (_saved.Current is not null)
                {
                    Note("The board had stopped the recording by itself. The monitor starts it again.", isProblem: true);
                }

                await CollectAndGoOnAsync(board, retryBroken: false, ct);
            }
            else if (NextCollectionAt() is { } next && _time.GetUtcNow() >= next)
            {
                await CollectAndGoOnAsync(board, retryBroken: false, ct);
            }
        }, ct);
    }

    private async Task CollectAndGoOnAsync(Board board, bool retryBroken, CancellationToken ct)
    {
        await CollectAsync(board, retryBroken, ct);
        if (_saved.Plan is { } plan)
        {
            await StartFileAsync(board, plan, ct);
            Seen(_status! with { Recording = true });
        }
    }

    /// <summary>
    /// Stops the recording and copies what the monitor does not have yet. A file that does not come through
    /// stays on the list for the next time. After some broken downloads it waits for the user or for a better
    /// connection, so that it can't keep the board from recording.
    /// </summary>
    private async Task CollectAsync(Board board, bool retryBroken, CancellationToken ct)
    {
        Show("Stopping the recording");
        await board.StopRecordingAsync(ct);
        var status = Seen(_status! with { Recording = false });
        Change(s => s.Current is { } current
            ? s with { Current = null, ToCollect = [.. s.ToCollect, current] }
            : s);

        foreach (var started in _saved.ToCollect.Where(f => retryBroken || f.BrokenDownloads < MaxBrokenDownloads))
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
                Note(e.Message, isProblem: true);
                continue;
            }

            Change(s => s with
            {
                ToCollect = s.ToCollect.Where(f => f.Name != started.Name).Select(f => f with { BrokenDownloads = 0 }).ToList(),
            });
        }

        await ReadSpaceAsync(board, ct);
        Change(s => s with { LastCollectedAt = _time.GetUtcNow() });
    }

    /// <summary>
    /// Copies a recording of the monitor by its name, without the list of the card. One that reached the largest
    /// file size goes on in log_…-1.bin, log_…-2.bin and so on.
    /// </summary>
    private async Task CopyRecordingAsync(Board board, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(started.Name);
        for (var part = 0; ; part++)
        {
            var name = part == 0 ? started.Name : string.Create(CultureInfo.InvariantCulture, $"{stem}-{part}.bin");
            var size = _library.FindCardName(name)?.Size
                       ?? await CopyFromAnyFolderAsync(board, name, part == 0 ? started : started with { StartedAt = default }, status, ct);
            if (size is null && part == 0)
            {
                Note($"{name} is not on the card.", isProblem: true);
            }

            // The board begins the next file a little before or after the limit.
            if (size is null || size < SplitsAt * 9 / 10)
            {
                return;
            }
        }
    }

    /// <summary>A full folder makes the board use the next one: none, P001, P002 and so on. The search begins at the last one.</summary>
    private async Task<long?> CopyFromAnyFolderAsync(Board board, string name, StartedFile started, BoardStatus status, CancellationToken ct)
    {
        for (var i = 0; i <= Board.MaxFolder; i++)
        {
            var folder = (_saved.CardFolder + i) % (Board.MaxFolder + 1);
            var path = folder == 0 ? name : string.Create(CultureInfo.InvariantCulture, $"P{folder:000}/{name}");
            try
            {
                var info = await CopyAsync(board, path, null, started, status, ct);
                Change(s => s with { CardFolder = folder });
                return info.Size;
            }
            catch (BoardRefusedException e) when (e.IsMissingFile)
            {
                // Then it is in the next one.
            }
        }

        return null;
    }

    private void CountBroken(string name) => Change(s => s with
    {
        ToCollect = s.ToCollect.Select(f => f.Name == name ? f with { BrokenDownloads = f.BrokenDownloads + 1 } : f).ToList(),
    });

    private void DropPlan()
    {
        if (_saved.Plan is not null)
        {
            Change(s => s with { Plan = null });
            Note("Recording stopped.");
        }
    }

    private async Task<RecordingInfo> CopyAsync(
        Board board, string cardPath, long? size, StartedFile? started, BoardStatus status, CancellationToken ct)
    {
        var name = cardPath[(cardPath.LastIndexOf('/') + 1)..];
        Show($"Downloading {name}");
        var info = await _library.AddAsync(
            board,
            cardPath,
            size,
            started?.Label,
            started is null || started.StartedAt == default ? null : started.StartedAt,
            status.Configuration,
            _time.GetUtcNow(),
            new ActivityProgress(this, $"Downloading {name}"),
            ct);
        Note($"{name} is here ({Bytes(info.Size)}).");
        return info;
    }

    private async Task StartFileAsync(Board board, RecordingPlan plan, CancellationToken ct)
    {
        Show("Starting the recording");
        var now = _time.GetLocalNow();
        var name = now.ToString("'log_'yyyyMMdd_HHmmss'.bin'", CultureInfo.InvariantCulture);

        // Before the start: if the connection ends right after it, the file is still known.
        var file = new StartedFile(name, now, plan.Label);
        Change(s => s with { Current = file });
        try
        {
            await board.StartRecordingAsync(new RecordingRequest(plan.Channels, plan.Digital, plan.RateHz, name), ct);
        }
        catch (BoardRefusedException)
        {
            Change(s => s with { Current = null });
            throw;
        }
    }

    private async Task ReadSpaceAsync(Board board, CancellationToken ct)
    {
        var space = await board.GetSpaceAsync(ct);
        lock (_lock)
        {
            _space = space;
        }
    }

    /// <summary>The board has another address after a restart of the router. Its serial number finds it again.</summary>
    private async Task SearchAgainAsync(CancellationToken ct)
    {
        Show("Looking for the board in the network");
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

    private Task UseBoardAsync(Func<Board, Task> use, CancellationToken ct) =>
        _saved.Host is { } host
            ? UseBoardAsync(host, _saved.Port, async board =>
            {
                await use(board);
                return true;
            }, ct)
            : throw new MonitorException("Choose a board first.");

    /// <summary>Opens a short connection for one operation, and remembers if the board could be reached.</summary>
    private async Task<T> UseBoardAsync<T>(string host, int port, Func<Board, Task<T>> use, CancellationToken ct)
    {
        try
        {
            await using var session = await OpenAsync(host, port, ct);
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

    private async Task<BoardSession> OpenAsync(string host, int port, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return _door is not null && host == BoardDoor.Host
                    ? await BoardSession.OpenAsync(_door, ct)
                    : await BoardSession.OpenAsync(host, port, ct);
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
        e is BoardUnreachableException or BoardRefusedException or IOException or UnauthorizedAccessException;

    private static void ThrowIfInUse(BoardStatus status)
    {
        if (status.StreamsElsewhere)
        {
            throw new MonitorException("Another program streams from the board. Stop it there first.");
        }
    }

    private void Succeeded()
    {
        bool wasGone;
        lock (_lock)
        {
            wasGone = _failures >= FailuresBeforeSearch;
            (_failures, _problem) = (0, null);
            _lastSeenAt = _time.GetUtcNow();
        }

        if (wasGone)
        {
            Note("The board is back.");
        }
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

    private BoardStatus Seen(BoardStatus status)
    {
        lock (_lock)
        {
            _status = status;
            _lastSeenAt = _time.GetUtcNow();
        }

        return status;
    }

    private DateTimeOffset? NextCollectionAt() =>
        _saved is { Plan.CollectEveryMinutes: { } minutes, Current: { } current } ? current.StartedAt.AddMinutes(minutes) : null;

    private void Change(Func<SavedState, SavedState> change)
    {
        lock (_lock)
        {
            _saved = change(_saved);
            _store.Save(_saved);
        }
    }

    private void Note(string text, bool isProblem = false)
    {
        _log.LogInformation("{Event}", text);
        Change(s => s with { Events = [new MonitorEvent(_time.GetUtcNow(), isProblem, text), .. s.Events.Take(KeptEvents - 1)] });
    }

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
}
