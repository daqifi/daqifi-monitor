using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Daqifi.Monitor.Alarms;
using System.Text.Json;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Daqifi.Monitor;

public sealed record BoardAddress(string? Host, int? Port);

public sealed record CardPath(string? Path);

public sealed record NewBoard(string? Host, int? Port, string? Name);

public sealed record BoardName(string? Name);

/// <param name="Name">Who confirms, as this person wrote it.</param>
public sealed record Confirmation(long Id, string? Name);

public sealed record InputNumber(int Input);

/// <param name="Mark">Of the recordings that the question named.</param>
public sealed record Answer(string? Mark);

/// <summary>A sensor to save, and the one that the page knows on this input, or null.</summary>
public sealed record SensorSetup(Sensor? Sensor, Sensor? Before);

/// <param name="Address">Empty: send no alerts.</param>
public sealed record AlertAddress(string? Address);

/// <param name="IsOn">False: offer no values any more.</param>
public sealed record ValuesOffer(bool IsOn, int? Port, bool ForOthers);

/// <summary>A board in the list of all boards.</summary>
/// <param name="IsSilent">Whether its monitor sends no reports. Only a server sees that.</param>
public sealed record BoardLine(
    int Id, string Name, string? GivenName, string? Host, string? Problem, DateTimeOffset? LastSeenAt, RecordingPlan? Plan,
    Activity? Activity, CardTrouble? CardTrouble, bool IsRecording, bool StreamsElsewhere, bool IsInDoubt, bool IsSilent, string? RoomTrouble, bool HasAlarm)
{
    public static BoardLine Of(int id, string name, string? givenName, MonitorView? view, bool isSilent = false) => new(
        id, name, givenName, view?.Host, view?.Problem, view?.LastSeenAt, view?.Plan, view?.Activity, view?.CardTrouble,
        view?.Board?.Recording ?? false, view?.Board?.StreamsElsewhere ?? false, view?.Current?.IsInDoubt ?? false, isSilent, view?.RoomTrouble,
        view?.ValueAlarms.Any(a => a.NeedsSomebody) ?? false);
}

/// <summary>
/// The web server. It listens on this computer only, and Tailscale brings the page to the phone. So there is no
/// password, but a page of another site must not get at the board through the browser of the user.
/// </summary>
public static class MonitorApp
{
    /// <summary>Marks what is about one board.</summary>
    private static readonly object NeedsBoard = new();

    private static readonly SemaphoreSlim _report = new(1, 1);

    /// <summary>What a proxy adds. Tailscale always adds the first one.</summary>
    private static readonly string[] _forwarded = ["X-Forwarded-For", "X-Forwarded-Host", "X-Real-IP", "Forwarded", "Via", "Tailscale-User-Login"];

    /// <summary>A page of another site can't send this header without a permission that the monitor never gives.</summary>
    public const string RequestHeader = "X-DAQiFi-Monitor";

    /// <summary>An open page sees from it that the monitor was updated.</summary>
    internal const string VersionHeader = "X-DAQiFi-Version";

    /// <summary>More than the longest request of the page. Each one that takes more says so, as the files for a server do.</summary>
    private const long MaxRequest = 64 << 10;

    public static async Task<WebApplication> CreateAsync(
        MonitorOptions options,
        IBoardFinder? finder = null,
        TimeProvider? time = null,
        TimeSpan? lookEvery = null,
        TimeSpan? reportEvery = null,
        IAlertSender? alerts = null,
        KeepAwake? awake = null,
        Func<IPAddress, bool>? mayGetAlerts = null,
        TimeSpan? valuesEvery = null)
    {
        var data = options.Folder;
        var builder = CreateBuilder(IPAddress.Loopback, options.Port ?? (options.Demo ? MonitorOptions.DemoPort : MonitorOptions.MonitorPort));
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        builder.Services.AddSingleton(services => options.NoSearch
            ? new NoFinder()
            : finder ?? new BoardFinder(services.GetRequiredService<ILogger<BoardFinder>>()));
        builder.Services.AddSingleton(_ => awake ?? new KeepAwake());
        builder.Services.AddSingleton(s => new AlertDesk(
            MonitorAlerts.SettingsPath(options), s.GetRequiredService<ILogger<WebhookAlertSender>>(), mayGetAlerts));
        builder.Services.AddSingleton(s => alerts ?? s.GetRequiredService<AlertDesk>());
        builder.Services.AddSingleton(s => new Fleet(
            data,
            s.GetRequiredService<IBoardFinder>(),
            s.GetRequiredService<TimeProvider>(),
            s.GetRequiredService<IAlertSender>(),
            s.GetRequiredService<KeepAwake>(),
            lookEvery ?? TimeSpan.FromMinutes(1),
            s.GetRequiredService<ILogger<MonitorEngine>>()));
        builder.Services.AddHostedService(s => s.GetRequiredService<Fleet>());
        builder.Services.AddSingleton(s => new ValuesDesk(
            ValuesDesk.SettingsPath(options), s.GetRequiredService<Fleet>(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ILogger<ValuesDesk>>()));
        builder.Services.AddHostedService(s => s.GetRequiredService<ValuesDesk>());

        builder.Services.AddSingleton(s => new OpcDesk(
            OpcDesk.SettingsPath(options), s.GetRequiredService<Fleet>(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ILogger<OpcDesk>>()));
        builder.Services.AddHostedService(s => s.GetRequiredService<OpcDesk>());

        builder.Services.AddSingleton(s => new InfluxSender(
            InfluxSetup.SettingsPath(options), s.GetRequiredService<Fleet>(), s.GetRequiredService<ILogger<InfluxSender>>())
        {
            Every = reportEvery ?? TimeSpan.FromMinutes(1),
        });
        builder.Services.AddHostedService(s => s.GetRequiredService<InfluxSender>());

        builder.Services.AddSingleton(s => new MqttSender(
            MqttSetup.SettingsPath(options), s.GetRequiredService<Fleet>(), s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ILogger<MqttSender>>())
        {
            Every = valuesEvery ?? TimeSpan.FromSeconds(10),
        });
        builder.Services.AddHostedService(s => s.GetRequiredService<MqttSender>());

        if (PrivateFile.Read<WebLink>(LinkPath(options)) is { } link)
        {
            // A long file takes its time. The reports have a limit of their own.
            var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var reports = reportEvery ?? TimeSpan.FromMinutes(1);
            builder.Services.AddHostedService(s =>
            {
                var fleet = s.GetRequiredService<Fleet>();
                return new FleetSender(fleet, station => new WebSender(
                    link, station.Engine, station.Library, http, reports, s.GetRequiredService<ILogger<WebSender>>(),
                    station.Id, () => fleet.Named), reports);
            });
        }

        var app = builder.Build();
        app.Use((context, next) => GuardAsync(context, next, null));
        MapPage(app);
        app.Use(RefuseUnknownBoardAsync);
        MapFleet(app);
        // The addresses without a board are those of a monitor for one board. They mean board 1.
        foreach (var board in new[] { app.MapGroup(""), app.MapGroup("/at/{board}") })
        {
            board.WithMetadata(NeedsBoard);
            MapApi(board, app.Lifetime.ApplicationStopping);
            MapRecordings(board, c => c.RequestServices.GetRequiredService<Fleet>().Of(c)?.Library);
        }


        if (options.Demo)
        {
            var board = new SimulatedBoard();
            var now = DateTimeOffset.Now;
            board.AddRecording(now.AddHours(-3), TimeSpan.FromHours(1), [0, 1, 2], 10);
            board.AddRecording(now.AddHours(-2), TimeSpan.FromHours(1), [0, 1, 2], 10);
            app.Lifetime.ApplicationStopped.Register(() => board.DisposeAsync().AsTask().Wait());
            var engine = app.Services.GetRequiredService<Fleet>().Stations[0].Engine;
            if (engine.View().Plan is not null)
            {
                await DropDemoPlanAsync(engine);
            }

            await engine.ConnectAsync("127.0.0.1", board.Port, CancellationToken.None);
        }

        app.Lifetime.ApplicationStarted.Register(() =>
            Console.WriteLine($"DAQiFi Monitor is at {app.Urls.First().Replace("127.0.0.1", "localhost")}\nRecordings are in {Path.Combine(data, "recordings")}"));
        return app;
    }

    /// <summary>Where the monitor keeps the address and the key of the web version.</summary>
    public static string LinkPath(MonitorOptions options) => Path.Combine(options.Folder, "web-link.json");

    internal static WebApplicationBuilder CreateBuilder(IPAddress address, int port)
    {
        RefuseUsedPort(address, port);

        // No arguments and no appsettings: nothing but MonitorOptions sets this program up.
        // .NET watches the whole content folder. Without a choice that is the folder of the start, and "/" for a service.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Daqifi", LogLevel.Information);
        builder.Logging.AddSimpleConsole(c =>
        {
            c.SingleLine = true;
            c.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });
        // Does nothing unless Windows started this program as a service. The log is then in the Event Viewer.
        builder.Services.AddWindowsService(o => o.ServiceName = "DAQiFi Monitor");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxRequest;
            k.Listen(address, port);
        });
        return builder;
    }

    /// <summary>Says in one sentence that the port is taken. The web server would show its own error, over many lines.</summary>
    private static void RefuseUsedPort(IPAddress address, int port)
    {
        // A service of Windows has no terminal. The error of the web server goes to the Event Viewer there.
        if (port == 0 || WindowsServiceHelpers.IsWindowsService())
        {
            return;
        }

        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(address, port));
            socket.Listen();
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse)
        {
            throw new MonitorException(
                $"Another program uses port {port}. It can be a DAQiFi Monitor that runs already: open http://localhost:{port} to see. To use another port, add --port and its number.");
        }
    }

    /// <summary>The simulated board of the last demo is gone, and its recording with it.</summary>
    private static async Task DropDemoPlanAsync(MonitorEngine engine)
    {
        try
        {
            await engine.StopAsync(CancellationToken.None);
        }
        catch (MonitorException)
        {
            // As expected: nothing answers there.
        }
    }

    /// <param name="publicName">The name of the web version. A program with the key needs no header of the page.</param>
    internal static async Task GuardAsync(HttpContext context, RequestDelegate next, string? publicName)
    {
        // The name check stops a site that points its own name to this computer.
        var host = context.Request.Host.Host;
        var known = host is "localhost" or "127.0.0.1" or "[::1]" || host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(host, publicName, StringComparison.OrdinalIgnoreCase);
        var changes = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
        var hasKey = context.Request.Path.StartsWithSegments("/link") && context.Request.Headers.ContainsKey("Authorization");
        if (!known || (changes && !hasKey && !context.Request.Headers.ContainsKey(RequestHeader)) || IsOfAnotherSite(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        await next(context);
    }

    /// <summary>
    /// Whether the browser says that a page of another site asks for more than the page itself. A program says nothing of
    /// a site, and a typed address is of none.
    /// </summary>
    private static bool IsOfAnotherSite(HttpRequest request) =>
        (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/at"))
        && request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none");

    /// <summary>
    /// Whether the page is open on this computer. The monitor listens nowhere else, so a request from another device comes
    /// through a program like Tailscale, which adds a header with the address of that device.
    /// </summary>
    private static bool IsFromHere(HttpContext context) =>
        context.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]"
        && !_forwarded.Any(context.Request.Headers.ContainsKey);

    internal static void MapPage(WebApplication app)
    {
        foreach (var (path, file, type) in new[]
                 {
                     ("/", "index.html", "text/html; charset=utf-8"),
                     ("/chart.js", "chart.js", "text/javascript; charset=utf-8"),
                     ("/shared.js", "shared.js", "text/javascript; charset=utf-8"),
                     ("/app.js", "app.js", "text/javascript; charset=utf-8"),
                     ("/style.css", "style.css", "text/css; charset=utf-8"),
                 })
        {
            var content = Encoding.UTF8.GetBytes(SharedPage.Read(file));
            app.MapGet(path, () => Results.Bytes(content, type));
        }
    }

    /// <summary>A page can stay open after its board was removed. What it asks for must never happen at another one.</summary>
    private static Task RefuseUnknownBoardAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.Contains(NeedsBoard) != true || context.RequestServices.GetRequiredService<Fleet>().Of(context) is not null)
        {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return context.Response.WriteAsJsonAsync(new { Message = "This board is not here any more." });
    }

    private static void MapFleet(WebApplication app)
    {
        var running = app.Lifetime.ApplicationStopping;
        app.MapGet("/api/fleet", (HttpContext context, Fleet fleet) =>
        {
            context.Response.Headers[VersionHeader] = MonitorOptions.Version;
            return Results.Ok(fleet.Stations.Select(s => BoardLine.Of(s.Id, s.Name, s.GivenName, s.Engine.View())));
        });
        app.MapGet("/api/boards", async (Fleet fleet) => Results.Ok(
            (await fleet.FindBoardsAsync(running)).Select(f => new { f.Board.Name, f.Board.Serial, f.Board.Host, f.Board.Port, f.HereAs })));
        app.MapGet("/api/alerts", (HttpContext context, AlertDesk alerts) => Results.Ok(new { alerts.Host, CanChange = IsFromHere(context) }));
        app.MapPost("/api/alerts", (AlertAddress address, HttpContext context, AlertDesk alerts) => IsFromHere(context)
            ? DoAsync(() => alerts.SetAsync(address.Address, running))
            : Task.FromResult(Results.Json(
                new { Message = "The address for messages can be changed only on the computer of the monitor." }, statusCode: StatusCodes.Status403Forbidden)));
        app.MapGet("/api/values", (HttpContext context, ValuesDesk values) => Results.Ok(new
        {
            IsOn = values.Settings is not null,
            Port = values.Settings?.Port ?? ValuesDesk.UsualPort,
            ForOthers = values.Settings?.ForOthers ?? false,
            values.Problem,
            CanChange = IsFromHere(context),
        }));
        app.MapGet("/api/mqtt", (MqttSender mqtt) => Results.Ok(mqtt.View));
        app.MapGet("/api/influx", (InfluxSender influx) => Results.Ok(influx.View));
        app.MapPost("/api/values", (ValuesOffer offer, HttpContext context, ValuesDesk values) => OfferAsync(
            context, offer, ct => values.TurnOnAsync(offer.Port ?? ValuesDesk.UsualPort, offer.ForOthers, ct), values.TurnOffAsync, secret => new { Token = secret }));
        app.MapGet("/api/opcua", (HttpContext context, OpcDesk opc) => Results.Ok(new
        {
            IsOn = opc.Settings is not null,
            Port = opc.Settings?.Port ?? OpcDesk.UsualPort,
            ForOthers = opc.Settings?.ForOthers ?? false,
            opc.Problem,
            opc.Fingerprint,
            CanChange = IsFromHere(context),
        }));
        app.MapPost("/api/opcua", (ValuesOffer offer, HttpContext context, OpcDesk opc) => OfferAsync(
            context, offer, ct => opc.TurnOnAsync(offer.Port ?? OpcDesk.UsualPort, offer.ForOthers, ct), opc.TurnOffAsync, secret => new { OpcDesk.User, Password = secret }));
        app.MapPost("/api/fleet", async (NewBoard board, Fleet fleet) =>
        {
            Station? added = null;
            return await DoAsync(async () => added = await fleet.AddAsync(Checked(board.Host, board.Port), board.Port ?? BoardSession.DefaultPort, board.Name, running))
                is var answer && added is null ? answer : Results.Ok(new { added.Id });
        });

        async Task<IResult> OfferAsync(
            HttpContext context, ValuesOffer offer, Func<CancellationToken, Task<string>> turnOn, Func<CancellationToken, Task> turnOff, Func<string, object> answerWith)
        {
            if (!IsFromHere(context))
            {
                return Results.Json(
                    new { Message = "This can be changed only on the computer of the monitor." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (!offer.IsOn)
            {
                return await DoAsync(() => turnOff(running));
            }

            string? secret = null;
            return await DoAsync(async () => secret = await turnOn(running)) is var answer && secret is null ? answer : Results.Ok(answerWith(secret));
        }
    }

    /// <summary>
    /// Whether the page that asks has this list already. The list of a year is 2 MB, and a page asks every 5 seconds. A
    /// program that sends no mark always gets the list.
    /// </summary>
    internal static bool HasList(HttpContext context, RecordingList list) => context.Request.Headers["X-DAQiFi-Recordings"] == list.Mark;

    /// <param name="running">Not the token of the request: a phone that goes to sleep must not break off a stop or a download.</param>
    private static void MapApi(IEndpointRouteBuilder app, CancellationToken running)
    {
        app.MapGet("/api/state", (Station station, HttpContext context) =>
        {
            var list = station.Library.Look();
            return Results.Ok(new
            {
                Monitor = station.Engine.View(),
                FreeSpace = station.Library.KnownFreeSpace(),
                CanDelete = IsFromHere(context),
                RecordingsMark = list.Mark,
                Recordings = HasList(context, list) ? null : list.Recordings.Select(r => new { r.Name, r.Size, r.Label, r.StartedAt, r.DownloadedAt, r.CardPath, r.IsLive, r.Health, ToCheck = r.Recording is not null && r.Health is null }),
            });
        });
        app.MapPost("/api/board", (BoardAddress address, Station station, Fleet fleet) => DoAsync(() =>
            fleet.ConnectAsync(station, Checked(address.Host, address.Port), address.Port ?? BoardSession.DefaultPort, running)));
        app.MapPost("/api/start", (RecordingPlan plan, Station station) => DoAsync(() => station.Engine.StartAsync(plan, running)));
        app.MapPost("/api/stop", (Station station) => DoAsync(() => station.Engine.StopAsync(running)));
        app.MapPost("/api/stop-anyway", (Station station) => DoAsync(() => station.Engine.StopAsync(running, isCertain: true)));
        app.MapPost("/api/collect", (Station station) => DoAsync(() => station.Engine.CollectNowAsync(running)));
        app.MapGet("/api/months/{month}/to-delete", async (string month, Station station) =>
        {
            MonthToDelete? found = null;
            return await Do(() => found = station.Engine.GetMonthToDelete(month)) is var answer && found is null ? answer : Results.Ok(found);
        });
        app.MapPost("/api/months/{month}/check", (string month, Answer answer, HttpContext context, Station station) =>
            CheckMonthAsync(month, answer.Mark, context, station, running));
        app.MapPost("/api/months/{month}/delete", async (string month, Answer answer, HttpContext context, Station station) =>
        {
            if (!IsFromHere(context))
            {
                return Results.Json(
                    new { Message = "Recordings can be deleted only on the computer of the monitor." }, statusCode: StatusCodes.Status403Forbidden);
            }

            string? message = null;
            return await Do(() => message = station.Engine.DeleteMonth(month, answer.Mark)) is var result && message is null ? result : Results.Ok(new { Message = message });
        });
        app.MapPost("/api/inputs", (HttpContext context, Station station) => SendInputsAsync(context, station, running));
        app.MapPost("/api/card", (Station station) => DoAsync(() => station.Engine.ListCardAsync(running)));
        app.MapPost("/api/fetch", (CardPath file, Station station) => DoAsync(() => station.Engine.FetchAsync(file.Path ?? "", running)));
        app.MapPost("/api/sensors", async (SensorSetup setup, Station station) =>
        {
            if (setup.Sensor is not { } sensor)
            {
                return Results.BadRequest();
            }

            try
            {
                return await Do(() => station.Engine.SetSensor(sensor, now => now == setup.Before));
            }
            catch (SensorChangedException e)
            {
                // The page asks the owner about the sensor of this moment, which its own list may not have yet.
                return Results.Conflict(new { e.Message, IsSensorChanged = true, e.Now });
            }
        });
        app.MapPost("/api/no-sensor", (InputNumber input, Station station) => Do(() => station.Engine.RemoveSensor(input.Input)));
        app.MapPost("/api/limit", (ValueLimit limit, Station station) => Do(() => station.Engine.SetLimit(limit)));
        app.MapPost("/api/no-limit", (InputNumber input, Station station) => Do(() => station.Engine.RemoveLimit(input.Input)));
        app.MapPost("/api/confirm-alarm", (Confirmation by, Station station) => Do(() => station.Engine.Alarms.Confirm(by.Id, by.Name)));
        app.MapGet("/api/alarms.csv", (Station station) => Results.File(
            Encoding.UTF8.GetBytes(station.Engine.Alarms.ToCsv()), "text/csv; charset=utf-8", $"alarms-board-{station.Id}.csv"));
        app.MapPost("/api/name", (BoardName name, Station station, Fleet fleet) => DoAsync(() => fleet.RenameAsync(station, name.Name, running)));
        app.MapPost("/api/remove", async (Station station, Fleet fleet) =>
        {
            var answer = await DoAsync(() => fleet.RemoveAsync(station, running));
            return fleet.Stations.Contains(station) ? answer : Results.Ok(new { station.Library.Folder });
        });
    }

    /// <summary>One line of JSON for each reading, for as long as the page listens, and at last one with the reason for the end.</summary>
    private static async Task SendInputsAsync(HttpContext context, Station station, CancellationToken running)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, running);
        context.Response.ContentType = "application/x-ndjson";
        string reason;
        try
        {
            reason = await station.Engine.CheckInputsAsync(inputs => SendAsync(new { Inputs = inputs }), end.Token);
        }
        catch (MonitorException e)
        {
            reason = e.Message;
        }

        await SendAsync(new { Message = reason });

        async Task SendAsync(object line)
        {
            try
            {
                await SendLineAsync(context, line, end.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                // The page is closed. The board still has to be put back as it was.
            }
        }
    }

    /// <summary>One line of JSON for each percent, and at last one that says whether the month can go. When the page stops listening, it ends.</summary>
    private static async Task CheckMonthAsync(string month, string? mark, HttpContext context, Station station, CancellationToken running)
    {
        if (!IsFromHere(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var end = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, running);
        context.Response.ContentType = "application/x-ndjson";
        try
        {
            try
            {
                await station.Engine.CheckMonthAsync(month, mark, percent => SendLineAsync(context, new { Percent = percent }, end.Token), end.Token);
                await SendLineAsync(context, new { IsChecked = true }, end.Token);
            }
            catch (MonitorException e)
            {
                await SendLineAsync(context, new { e.Message }, end.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // The owner has ended it. Nothing is deleted.
        }
    }

    private static async Task SendLineAsync(HttpContext context, object line, CancellationToken ct)
    {
        await context.Response.WriteAsync(JsonSerializer.Serialize(line, JsonSerializerOptions.Web) + "\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }

    private static string Checked(string? host, int? port) =>
        !BoardSession.IsUsb(host ?? "") && (Uri.CheckHostName(host ?? "") is UriHostNameType.Unknown || port is < 1 or > 65535)
            ? throw new MonitorException("Give the address of the board, for example 192.168.1.40.")
            : host!;

    internal static void MapRecordings(IEndpointRouteBuilder app, Func<HttpContext, RecordingLibrary?> libraryOf)
    {
        app.MapGet("/api/recordings/{name}", (string name, HttpContext context) =>
            libraryOf(context) is { } library && library.Find(name) is { } info
                ? Results.File(library.PathOf(info.Name), "application/octet-stream", info.Name, enableRangeProcessing: true)
                : Results.NotFound());
        app.MapGet("/api/recordings/{name}/preview", async (string name, HttpContext context, CancellationToken ct) =>
            libraryOf(context) is { } library && library.Find(name) is { } info ? Results.Ok(await library.GetPreviewAsync(info, ct)) : Results.NotFound());
        app.MapGet("/api/recordings/{name}/page", async (string name, HttpContext context, CancellationToken ct) =>
            libraryOf(context) is { } library && library.Find(name) is { } info
                ? Results.File(
                    Encoding.UTF8.GetBytes(SharedPage.ForFile(await SharedRecording.FromAsync(library, info, ct))),
                    "text/html; charset=utf-8",
                    Path.GetFileNameWithoutExtension(info.Name) + ".html")
                : Results.NotFound());
        app.MapGet("/api/report", async (string? name, DateTimeOffset? from, DateTimeOffset? to, string? label, HttpContext context, TimeProvider time, CancellationToken ct) =>
        {
            if (libraryOf(context) is not { } library)
            {
                return Results.NotFound();
            }

            try
            {
                return Results.File(await ReportAsync(library, new ReportScope(name, from, to, label), time, ct), "application/pdf", "report.pdf");
            }
            catch (MonitorException e)
            {
                return Results.BadRequest(new { e.Message });
            }
        });
        app.MapGet("/api/recordings/{name}/csv", (string name, HttpContext context) =>
            libraryOf(context) is { } library ? SendCsvAsync(library.Find(name), library, context) : Task.CompletedTask);
        app.MapGet("/api/months/{month}/zip", (string month, HttpContext context) => SendZipAsync(month, libraryOf(context), context));
    }

    /// <summary>A failure after the first bytes breaks the connection off, so that the browser says that the download failed.</summary>
    private static async Task SendZipAsync(string month, RecordingLibrary? library, HttpContext context)
    {
        if (library?.InMonth(month) is not { Count: > 0 } recordings)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "application/zip";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"recordings-{recordings[0].Month}.zip\"";
        LetWriteWithoutWaiting(context);
        try
        {
            await library.WriteZipAsync(recordings, context.Response.Body, context.RequestAborted);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!context.RequestAborted.IsCancellationRequested)
            {
                // The browser says only that the download failed.
                context.RequestServices.GetRequiredService<ILogger<RecordingLibrary>>().LogWarning("The ZIP of {Month} broke off. {Reason}", recordings[0].Month, e.Message);
            }

            context.Abort();
        }
    }

    /// <summary>One at a time: it reads every sample, and a small computer also has to record.</summary>
    private static async Task<byte[]> ReportAsync(RecordingLibrary library, ReportScope scope, TimeProvider time, CancellationToken ct)
    {
        await _report.WaitAsync(ct);
        try
        {
            return RecordingReport.Write(await RecordingSummary.ReadAsync(library, scope, ct), time.LocalTimeZone, time.GetUtcNow());
        }
        finally
        {
            _report.Release();
        }
    }

    internal static async Task SendCsvAsync(RecordingInfo? info, RecordingLibrary library, HttpContext context)
    {
        if (info is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/csv; charset=utf-8";
        context.Response.Headers.ContentDisposition = string.Create(
            CultureInfo.InvariantCulture, $"attachment; filename=\"{Path.GetFileNameWithoutExtension(info.Name)}.csv\"");

        LetWriteWithoutWaiting(context);

        try
        {
            await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), 1 << 16);
            await library.WriteCsvAsync(info, writer, context.RequestAborted);
        }
        catch (FileNotFoundException) when (!context.Response.HasStarted)
        {
            // Another recording took the name at this moment.
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    /// <summary>The exporter and the ZIP write some of their bytes without waiting, and neither fits in memory.</summary>
    private static void LetWriteWithoutWaiting(HttpContext context)
    {
        if (context.Features.Get<IHttpBodyControlFeature>() is { } body)
        {
            body.AllowSynchronousIO = true;
        }
    }

    private static Task<IResult> Do(Action action) => DoAsync(() =>
    {
        action();
        return Task.CompletedTask;
    });

    private static async Task<IResult> DoAsync(Func<Task> action)
    {
        try
        {
            await action();
            return Results.Ok(new { });
        }
        catch (MonitorException e)
        {
            return Results.Conflict(new { e.Message });
        }
    }
}
