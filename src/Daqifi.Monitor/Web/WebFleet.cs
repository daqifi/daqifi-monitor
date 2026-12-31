using System.Globalization;
using System.Text.Json;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>A board as the monitor names it to the server.</summary>
public sealed record NamedBoard(int Id, string Name);

/// <summary>All boards of a monitor. See <see cref="SavedFleet"/>.</summary>
public sealed record NamedFleet(string? Origin, long Revision, IReadOnlyList<NamedBoard> Boards);

/// <summary>What the server has of one board.</summary>
public sealed record WebStation(int Id, WebDesk Desk, RecordingLibrary Library, ShareDesk Shares);

/// <summary>
/// All boards of the monitor that sends here. The first one is where a server for one board has it, and each other one
/// has a folder of its own, because two boards can give a file the same name.
/// </summary>
public sealed class WebFleet
{
    /// <summary>Far more than one computer looks after. A folder is made for each.</summary>
    public const int MaxId = 9999;

    private readonly string _data;
    private readonly IAlertSender _alerts;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, WebStation> _stations = [];
    private NamedFleet _named;

    public WebFleet(string data, IAlertSender alerts, TimeProvider time)
    {
        (_data, _alerts, _time) = (data, alerts, time);
        try
        {
            _named = PrivateFile.Read<NamedFleet>(ListPath) is { Boards.Count: > 0 } saved ? saved : OnlyOne;
        }
        catch (JsonException)
        {
            // The next report brings it again.
            _named = OnlyOne;
        }

        First = Of(1);
    }

    private static NamedFleet OnlyOne => new(null, 0, [new(1, "Board 1")]);

    public WebStation First { get; }

    /// <summary>The boards that the monitor looks after now, in its order.</summary>
    public IReadOnlyList<(NamedBoard Board, WebStation Station)> Stations
    {
        get
        {
            lock (_lock)
            {
                return _named.Boards.Select(b => (b, Of(b.Id))).ToList();
            }
        }
    }

    private string ListPath => Path.Combine(_data, "boards.json");

    /// <summary>The board in the address of a request, or board 1 for an address without one. Null: it is not here.</summary>
    public WebStation? Of(HttpContext context)
    {
        var id = context.GetRouteValue("board") as string ?? "1";
        return Stations.FirstOrDefault(s => s.Board.Id.ToString(CultureInfo.InvariantCulture) == id).Station;
    }

    /// <summary>For the monitor, which can send a file of a board before the first report about it.</summary>
    public WebStation Of(int id)
    {
        lock (_lock)
        {
            if (!_stations.TryGetValue(id, out var station))
            {
                var folder = id == 1 ? _data : Path.Combine(_data, "boards", id.ToString(CultureInfo.InvariantCulture));
                var library = new RecordingLibrary(Path.Combine(folder, "recordings"));
                var desk = new WebDesk(Path.Combine(folder, "web.json"), library, _alerts, _time, () => NameOf(id));
                _stations[id] = station = new WebStation(id, desk, library, new ShareDesk(Path.Combine(folder, "shares.json"), _time));
            }

            return station;
        }
    }

    public WebWishes Take(int id, WebReport report)
    {
        // A monitor for one board says nothing of others.
        var named = report.Fleet is { Boards.Count: > 0 } fleet && fleet.Boards.All(b => b.Id is >= 1 and <= MaxId) ? fleet : OnlyOne;
        lock (_lock)
        {
            // Each board has a sender of its own, so an old report can come after a newer one of another board.
            if (named.Origin != _named.Origin || named.Revision > _named.Revision)
            {
                PrivateFile.Write(ListPath, named);
                _named = named;
            }

            if (_named.Boards.All(b => b.Id != id))
            {
                return new WebWishes([]);
            }
        }

        return Of(id).Desk.Take(report);
    }

    /// <summary>What a link opens, whichever board it is of.</summary>
    public (Share Share, RecordingLibrary Library)? FindShare(string secret)
    {
        foreach (var (_, station) in Stations)
        {
            if (station.Shares.Find(secret) is { } share)
            {
                return (share, station.Library);
            }
        }

        return null;
    }

    private string? NameOf(int id)
    {
        lock (_lock)
        {
            return _named.Boards.Count > 1 ? _named.Boards.FirstOrDefault(b => b.Id == id)?.Name : null;
        }
    }
}

/// <summary>Has one sender for each board, also for one that is added later.</summary>
public sealed class FleetSender(Fleet fleet, Func<Station, WebSender> create, TimeSpan every) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var senders = new Dictionary<Station, WebSender>();
        try
        {
            while (true)
            {
                var stations = fleet.Stations;
                foreach (var gone in senders.Keys.Except(stations).ToList())
                {
                    await EndAsync(senders[gone]);
                    senders.Remove(gone);
                }

                foreach (var station in stations.Where(s => !senders.ContainsKey(s)))
                {
                    await (senders[station] = create(station)).StartAsync(stoppingToken);
                }

                await Task.Delay(every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await Task.WhenAll(senders.Values.Select(EndAsync));
        }
    }

    private static async Task EndAsync(WebSender sender)
    {
        await sender.StopAsync(CancellationToken.None);
        sender.Dispose();
    }
}
