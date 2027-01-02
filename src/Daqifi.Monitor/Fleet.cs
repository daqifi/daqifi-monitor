using System.Globalization;
using System.Text.Json;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Web;

namespace Daqifi.Monitor;

/// <summary>One board that the monitor looks after, with all that belongs to it.</summary>
public sealed class Station : IDisposable
{
    internal Station(SavedStation saved, string folder, MonitorEngine engine, RecordingLibrary library, MonitorAlerts alerts) =>
        (Id, GivenName, Folder, Engine, Library, Alerts) = (saved.Id, saved.Name, folder, engine, library, alerts);

    /// <summary>Stays the same, and is never used for another board.</summary>
    public int Id { get; }

    /// <summary>The name that the owner chose, or null.</summary>
    public string? GivenName { get; internal set; }

    public string Name => SavedStation.NameOf(Id, GivenName);

    public string Folder { get; }
    public MonitorEngine Engine { get; }
    public RecordingLibrary Library { get; }
    internal MonitorAlerts Alerts { get; }
    internal ValueAlerts ValueAlerts { get; init; } = null!;

    /// <summary>The loop that looks at the board, and what ends it.</summary>
    internal (Task Loop, CancellationTokenSource End)? Running { get; set; }

    /// <summary>For the requests of the page: the board in the address, see <see cref="Fleet.Of"/>.</summary>
    public static ValueTask<Station?> BindAsync(HttpContext context) =>
        ValueTask.FromResult(context.RequestServices.GetRequiredService<Fleet>().Of(context));

    public void Dispose() => Engine.Dispose();
}

/// <summary>What survives a restart of the monitor.</summary>
/// <param name="IsRemoved">The owner removed the board. Its folder stays, for the day when the board comes back.</param>
public sealed record SavedStation(int Id, string? Name = null, bool IsRemoved = false)
{
    public static string NameOf(int id, string? given) => given ?? string.Create(CultureInfo.InvariantCulture, $"Board {id}");
}

/// <summary>All boards, as one list of them follows another.</summary>
/// <param name="Origin">Tells this list from the one of another installation, whose revisions mean nothing here.</param>
/// <param name="Revision">Grows with each change. A server uses it to pass over a report that comes late.</param>
public sealed record SavedFleet(string Origin, long Revision, IReadOnlyList<SavedStation> Boards)
{
    public NamedFleet Named() => new(
        Origin, Revision, Boards.Where(b => !b.IsRemoved).Select(b => new NamedBoard(b.Id, SavedStation.NameOf(b.Id, b.Name))).ToList());
}

/// <summary>
/// All boards of this monitor. Each one has a loop, settings and recordings of its own, so that a board that is silent
/// or sends a long file never holds up another one.
/// </summary>
public sealed class Fleet : BackgroundService
{
    public const int MaxName = 40;

    private readonly string _data;
    private readonly IBoardFinder _finder;
    private readonly TimeProvider _time;
    private readonly IAlertSender _alerts;
    private readonly KeepAwake _awake;
    private readonly TimeSpan _every;
    private readonly ILogger<MonitorEngine> _log;

    /// <summary>Held while a board is added, removed or chosen, so that no board can come in twice.</summary>
    private readonly SemaphoreSlim _change = new(1, 1);
    private readonly SemaphoreSlim _search = new(1, 1);

    private volatile SavedFleet _saved;
    private volatile IReadOnlyList<Station> _stations;
    private CancellationToken? _running;

    public Fleet(string data, IBoardFinder finder, TimeProvider time, IAlertSender alerts, KeepAwake awake, TimeSpan every, ILogger<MonitorEngine> log)
    {
        (_data, _finder, _time, _alerts, _awake, _every, _log) = (data, finder, time, alerts, awake, every, log);
        _saved = Load();
        _stations = _saved.Boards.Where(s => !s.IsRemoved).Select(Open).ToList();
    }

    /// <summary>In the order in which they were added. There is always at least one.</summary>
    public IReadOnlyList<Station> Stations => _stations;

    /// <summary>The numbers of the boards that the owner removed.</summary>
    public IReadOnlyList<int> Removed => _saved.Boards.Where(s => s.IsRemoved).Select(s => s.Id).ToList();

    /// <summary>For the server.</summary>
    public NamedFleet Named => _saved.Named();

    private string ListPath => Path.Combine(_data, "boards.json");

    /// <summary>
    /// The board in the address of a request. Null: that board is not here. An address without a board is that of a monitor
    /// for one board and means the board with the number 1, never the one that is the first now.
    /// </summary>
    public Station? Of(HttpContext context) => (context.GetRouteValue("board") as string ?? "1") is var id
        ? _stations.FirstOrDefault(s => s.Id.ToString(CultureInfo.InvariantCulture) == id)
        : null;

    /// <summary>Looks for boards, for the owner. It says which ones are here already.</summary>
    public async Task<IReadOnlyList<(FoundBoard Board, string? HereAs)>> FindBoardsAsync(CancellationToken ct) =>
        (await new CarefulFinder(this, 0).FindAsync(ct)).Select(b => (b, _stations.FirstOrDefault(s => s.Engine.Serial == b.Serial)?.Name)).ToList();

    public Task ConnectAsync(Station station, string host, int port, CancellationToken ct) => ChangeAsync(async () =>
    {
        if (station.Engine.View().Activity is not null)
        {
            // A long file must not keep the owner from the other boards.
            throw new MonitorException("The monitor is busy with this board. Try again when it is done.");
        }

        ThrowIfHere(host, port, station);
        await station.Engine.ConnectAsync(host, port, ct);
    }, ct);

    public Task<Station> AddAsync(string host, int port, string? name, CancellationToken ct) => ChangeAsync(async () =>
    {
        name = Clean(name);
        ThrowIfHere(host, port, null);
        var id = _saved.Boards.Max(s => s.Id) + 1;
        while (Directory.Exists(FolderOf(id)))
        {
            id++;
        }

        var station = Open(new SavedStation(id, name));
        try
        {
            await station.Engine.ConnectAsync(host, port, ct);
            var serial = station.Engine.Serial;
            if (!string.IsNullOrEmpty(serial) && _saved.Boards.FirstOrDefault(s => s.IsRemoved && SerialIn(FolderOf(s.Id)) == serial) is { } known)
            {
                // The board was here before. Its recordings and the files that it still has belong to that folder.
                Drop(station);
                station = Open(known with { IsRemoved = false, Name = name ?? known.Name });
                await station.Engine.ConnectAsync(host, port, ct);
            }

            var saved = new SavedStation(station.Id, station.GivenName);
            Save([.. _saved.Boards.Where(s => s.Id != saved.Id), saved]);
        }
        catch
        {
            if (_saved.Boards.Any(s => s.Id == station.Id))
            {
                station.Dispose();
            }
            else
            {
                Drop(station);
            }

            throw;
        }

        _stations = [.. _stations, station];
        Run(station);
        return station;
    }, ct);

    public Task RenameAsync(Station station, string? name, CancellationToken ct) => ChangeAsync(() =>
    {
        name = Clean(name);
        Save(_saved.Boards.Select(s => s.Id == station.Id ? s with { Name = name } : s).ToList());
        station.GivenName = name;
        return Task.CompletedTask;
    }, ct);

    public Task RemoveAsync(Station station, CancellationToken ct) => ChangeAsync(async () =>
    {
        if (_stations.Count == 1)
        {
            throw new MonitorException("This is the only board. Choose another board in its place.");
        }

        // The board is held, so no recording can start and no file can come in between. A look takes a moment.
        ThrowIfRecording(station);
        using (await station.Engine.TryHoldAsync(TimeSpan.FromSeconds(5), ct) ?? throw new MonitorException("The monitor is busy with this board. Try again when it is done."))
        {
            ThrowIfRecording(station);
            Save(_saved.Boards.Select(s => s.Id == station.Id ? s with { IsRemoved = true } : s).ToList());
            _stations = _stations.Where(s => s != station).ToList();
            station.Engine.Retire();
        }

        await EndAsync(station);
        station.Dispose();
    }, ct);

    private static void ThrowIfRecording(Station station)
    {
        if (station.Engine.View().Plan is not null)
        {
            throw new MonitorException("Stop the recording before you remove the board.");
        }
    }

    public override void Dispose()
    {
        foreach (var station in _stations)
        {
            station.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await _change.WaitAsync(stoppingToken);
        _running = stoppingToken;
        foreach (var station in _stations)
        {
            Run(station);
        }

        _change.Release();
        try
        {
            while (true)
            {
                _awake.Set(_stations.Any(s => s.Engine.View().HasWork));
                await Task.Delay(_every, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            await Task.WhenAll(_stations.Select(EndAsync));
        }
    }

    private void Run(Station station)
    {
        if (_running is { } token)
        {
            var end = CancellationTokenSource.CreateLinkedTokenSource(token);
            station.Running = (Task.WhenAll(
                Task.Run(() => LookAfterAsync(station, end.Token), CancellationToken.None),
                Task.Run(() => SendValueAlertsAsync(station, end.Token), CancellationToken.None)), end);
        }
    }

    private static async Task EndAsync(Station station)
    {
        if (station.Running is not { } running)
        {
            return;
        }

        await running.End.CancelAsync();
        try
        {
            await running.Loop;
        }
        catch (OperationCanceledException)
        {
            // As asked.
        }

        running.End.Dispose();
        station.Running = null;
    }

    /// <summary>Looks at the board once a minute, for as long as the program runs.</summary>
    private async Task LookAfterAsync(Station station, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await station.Engine.TickAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // A fault of the monitor must not end it: nobody is there to start it again. A wait that was broken off is one too.
                _log.LogError(e, "This look at board {Id} failed.", station.Id);
            }

            try
            {
                await station.Alerts.WatchAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("The alert could not be sent: {Reason}", e.Message);
            }

            await station.Engine.WaitForNextLookAsync(_every, ct);
        }
    }

    /// <summary>Beside the looks, because a look can wait for a long file, and an alarm can't.</summary>
    private async Task SendValueAlertsAsync(Station station, CancellationToken ct)
    {
        while (true)
        {
            var failed = false;
            try
            {
                await station.ValueAlerts.SendAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                failed = true;
                _log.LogWarning("The alert about a value could not be sent: {Reason}", e.Message);
            }

            // News must not turn a server that refuses into one that is asked without an end.
            await (failed ? Task.Delay(TimeSpan.FromSeconds(30), ct) : station.Engine.Alarms.WaitForNewsAsync(TimeSpan.FromSeconds(30), ct));
        }
    }

    private Station Open(SavedStation saved)
    {
        var folder = FolderOf(saved.Id);
        var library = new RecordingLibrary(Path.Combine(folder, "recordings"));
        Station? station = null;
        var engine = new MonitorEngine(new StateStore(Path.Combine(folder, "monitor.json")), library, new CarefulFinder(this, saved.Id), _time, _log)
        {
            WhoHas = serial => _stations.FirstOrDefault(s => s.Id != saved.Id && s.Engine.Serial == serial)?.Name,
        };
        string? NameIfSeveral() => _stations.Count > 1 ? station!.Name : null;
        var alerts = new MonitorAlerts(Path.Combine(folder, "alarms.json"), engine, _alerts, _time, NameIfSeveral);
        return station = new Station(saved, folder, engine, library, alerts)
        {
            ValueAlerts = new ValueAlerts(engine.Alarms, _alerts, _time, () => engine.View().Plan is null, NameIfSeveral),
        };
    }

    /// <summary>The first board stays where a monitor for one board has it.</summary>
    private string FolderOf(int id) => id == 1 ? _data : Path.Combine(_data, "boards", id.ToString(CultureInfo.InvariantCulture));

    private static string? SerialIn(string folder) => new StateStore(Path.Combine(folder, "monitor.json")).Load().Serial;

    /// <summary>For a board that did not come in. Its folder was made a moment ago and has no recording.</summary>
    private static void Drop(Station station)
    {
        station.Dispose();
        Directory.Delete(station.Folder, recursive: true);
    }

    /// <summary>The board serves one connection, so the monitor asks no address that it uses already.</summary>
    private void ThrowIfHere(string host, int port, Station? itself)
    {
        if (_stations.FirstOrDefault(s => s != itself && s.Engine.View() is var v && v.Host == host && v.Port == port) is { } other)
        {
            throw new MonitorException($"This board is here already, as {other.Name}.");
        }
    }

    private static string? Clean(string? name)
    {
        name = name?.Trim();
        return name is { Length: > MaxName }
            ? throw new MonitorException(string.Create(CultureInfo.InvariantCulture, $"Choose a name of {MaxName} characters at most."))
            : string.IsNullOrEmpty(name) ? null : name;
    }

    private SavedFleet Load()
    {
        try
        {
            if (PrivateFile.Read<SavedFleet>(ListPath) is { Boards: not null } saved && saved.Boards.Any(s => !s.IsRemoved))
            {
                return saved;
            }
        }
        catch (JsonException)
        {
            File.Move(ListPath, ListPath + ".unreadable", overwrite: true);
        }

        // The folders say which boards were here. A board too many is better than a recording that nobody collects.
        var others = Path.Combine(_data, "boards") is var folder && Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder).Select(d => int.TryParse(Path.GetFileName(d), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            : [];
        return new SavedFleet(Guid.NewGuid().ToString(), 0, [new SavedStation(1), .. others.Where(id => id > 1).Order().Select(id => new SavedStation(id))]);
    }

    private void Save(IReadOnlyList<SavedStation> boards)
    {
        var saved = _saved with { Revision = _saved.Revision + 1, Boards = boards };
        PrivateFile.Write(ListPath, saved);
        _saved = saved;
    }

    private Task ChangeAsync(Func<Task> change, CancellationToken ct) => ChangeAsync(async () =>
    {
        await change();
        return true;
    }, ct);

    private async Task<T> ChangeAsync<T>(Func<Task<T>> change, CancellationToken ct)
    {
        await _change.WaitAsync(ct);
        try
        {
            return await change();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MonitorException(e.Message);
        }
        finally
        {
            _change.Release();
        }
    }

    /// <summary>
    /// A search opens each USB port. Meanwhile the looks at the boards there wait. A board that is busy now has its port
    /// open, and the search passes over a port that is open.
    /// </summary>
    private sealed class CarefulFinder(Fleet fleet, int id) : IBoardFinder
    {
        public async Task<IReadOnlyList<FoundBoard>> FindAsync(CancellationToken ct)
        {
            await fleet._search.WaitAsync(ct);
            var held = new List<IDisposable>();
            try
            {
                foreach (var other in fleet._stations.Where(s => s.Id != id && s.Engine.View().IsUsb))
                {
                    if (await other.Engine.TryHoldAsync(TimeSpan.Zero, ct) is { } hold)
                    {
                        held.Add(hold);
                    }
                }

                return await fleet._finder.FindAsync(ct);
            }
            finally
            {
                held.ForEach(h => h.Dispose());
                fleet._search.Release();
            }
        }
    }
}
