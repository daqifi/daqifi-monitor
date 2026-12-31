using System.Globalization;
using System.Net;
using System.Text;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Http.Features;

namespace Daqifi.Monitor;

public sealed record BoardAddress(string? Host, int? Port);

public sealed record CardPath(string? Path);

/// <summary>
/// The web server. It listens on this computer only, and Tailscale brings the page to the phone. So there is no
/// password, but a page of another site must not get at the board through the browser of the user.
/// </summary>
public static class MonitorApp
{
    /// <summary>A page of another site can't send this header without a permission that the monitor never gives.</summary>
    public const string RequestHeader = "X-DAQiFi-Monitor";

    public static async Task<WebApplication> CreateAsync(
        MonitorOptions options,
        IBoardFinder? finder = null,
        TimeProvider? time = null,
        TimeSpan? lookEvery = null,
        TimeSpan? reportEvery = null,
        IAlertSender? alerts = null,
        KeepAwake? awake = null)
    {
        var data = options.Folder;
        var builder = CreateBuilder(IPAddress.Loopback, options.Port ?? MonitorOptions.MonitorPort);
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        builder.Services.AddSingleton(finder ?? new BoardFinder());
        builder.Services.AddSingleton(new StateStore(Path.Combine(data, "monitor.json")));
        builder.Services.AddSingleton(new RecordingLibrary(Path.Combine(data, "recordings")));
        builder.Services.AddSingleton<MonitorEngine>();
        builder.Services.AddSingleton(_ => awake ?? new KeepAwake());
        builder.Services.AddSingleton(s => alerts ?? new WebhookAlertSender(
            PrivateFile.Read<AlertSettings>(MonitorAlerts.SettingsPath(options))?.Address,
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
            s.GetRequiredService<ILogger<WebhookAlertSender>>()));
        builder.Services.AddSingleton(s => new MonitorAlerts(
            Path.Combine(data, "alarms.json"),
            s.GetRequiredService<MonitorEngine>(),
            s.GetRequiredService<IAlertSender>(),
            s.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService(s => new MonitorLoop(
            s.GetRequiredService<MonitorEngine>(), s.GetRequiredService<MonitorAlerts>(), s.GetRequiredService<KeepAwake>(), lookEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<MonitorEngine>>()));

        if (PrivateFile.Read<WebLink>(LinkPath(options)) is { } link)
        {
            // A long file takes its time. The reports have a limit of their own.
            var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            builder.Services.AddHostedService(s => new WebSender(
                link, s.GetRequiredService<MonitorEngine>(), s.GetRequiredService<RecordingLibrary>(), http,
                reportEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<WebSender>>()));
        }

        var app = builder.Build();
        app.Use((context, next) => GuardAsync(context, next, null));
        MapPage(app);
        MapApi(app);
        MapRecordings(app);

        if (options.Demo)
        {
            var board = new SimulatedBoard();
            var now = DateTimeOffset.Now;
            board.AddRecording(now.AddHours(-3), TimeSpan.FromHours(1), [0, 1, 2], 10);
            board.AddRecording(now.AddHours(-2), TimeSpan.FromHours(1), [0, 1, 2], 10);
            app.Lifetime.ApplicationStopped.Register(() => board.DisposeAsync().AsTask().Wait());
            var engine = app.Services.GetRequiredService<MonitorEngine>();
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
        builder.WebHost.ConfigureKestrel(k => k.Listen(address, port));
        return builder;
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
        if (!known || (changes && !context.Request.Headers.ContainsKey(RequestHeader) && !context.Request.Headers.ContainsKey("Authorization")))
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

    private static void MapApi(WebApplication app)
    {
        // Not the token of the request: a phone that goes to sleep must not break off a stop or a download.
        var running = app.Lifetime.ApplicationStopping;

        app.MapGet("/api/state", (MonitorEngine engine, RecordingLibrary library) => Results.Ok(new
        {
            Monitor = engine.View(),
            Recordings = library.List().Select(r => new { r.Name, r.Size, r.Label, r.StartedAt, r.DownloadedAt, r.CardPath, r.IsLive, r.Health, ToCheck = r.Recording is not null && r.Health is null }),
        }));
        app.MapGet("/api/boards", async (MonitorEngine engine) => Results.Ok(await engine.FindBoardsAsync(running)));
        app.MapPost("/api/board", (BoardAddress address, MonitorEngine engine) => DoAsync(() =>
            !BoardSession.IsUsb(address.Host ?? "") && (Uri.CheckHostName(address.Host ?? "") is UriHostNameType.Unknown || address.Port is < 1 or > 65535)
                ? throw new MonitorException("Give the address of the board, for example 192.168.1.40.")
                : engine.ConnectAsync(address.Host!, address.Port ?? BoardSession.DefaultPort, running)));
        app.MapPost("/api/start", (RecordingPlan plan, MonitorEngine engine) => DoAsync(() => engine.StartAsync(plan, running)));
        app.MapPost("/api/stop", (MonitorEngine engine) => DoAsync(() => engine.StopAsync(running)));
        app.MapPost("/api/stop-anyway", (MonitorEngine engine) => DoAsync(() => engine.StopAsync(running, isCertain: true)));
        app.MapPost("/api/collect", (MonitorEngine engine) => DoAsync(() => engine.CollectNowAsync(running)));
        app.MapPost("/api/card", (MonitorEngine engine) => DoAsync(() => engine.ListCardAsync(running)));
        app.MapPost("/api/fetch", (CardPath file, MonitorEngine engine) => DoAsync(() => engine.FetchAsync(file.Path ?? "", running)));

    }

    internal static void MapRecordings(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/recordings/{name}", (string name, RecordingLibrary library) =>
            library.Find(name) is { } info
                ? Results.File(library.PathOf(info.Name), "application/octet-stream", info.Name, enableRangeProcessing: true)
                : Results.NotFound());
        app.MapGet("/api/recordings/{name}/preview", async (string name, RecordingLibrary library, CancellationToken ct) =>
            library.Find(name) is { } info ? Results.Ok(await library.GetPreviewAsync(info, ct)) : Results.NotFound());
        app.MapGet("/api/recordings/{name}/page", async (string name, RecordingLibrary library, CancellationToken ct) =>
            library.Find(name) is { } info
                ? Results.File(
                    Encoding.UTF8.GetBytes(SharedPage.ForFile(await SharedRecording.FromAsync(library, info, ct))),
                    "text/html; charset=utf-8",
                    Path.GetFileNameWithoutExtension(info.Name) + ".html")
                : Results.NotFound());
        app.MapGet("/api/recordings/{name}/csv", (string name, RecordingLibrary library, HttpContext context) =>
            SendCsvAsync(library.Find(name), library, context));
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

        // The exporter writes some of its lines without waiting, and a long recording does not fit in memory.
        if (context.Features.Get<IHttpBodyControlFeature>() is { } body)
        {
            body.AllowSynchronousIO = true;
        }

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

    /// <summary>Looks at the board once a minute, for as long as the program runs.</summary>
    private sealed class MonitorLoop(MonitorEngine engine, MonitorAlerts alerts, KeepAwake awake, TimeSpan every, ILogger<MonitorEngine> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            while (true)
            {
                try
                {
                    awake.Set(engine.View().HasWork);
                    await engine.TickAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // A fault of the monitor must not end it: nobody is there to start it again.
                    log.LogError(e, "This look at the board failed.");
                }

                try
                {
                    await alerts.WatchAsync(stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning("The alert could not be sent: {Reason}", e.Message);
                }

                await engine.WaitForNextLookAsync(every, stoppingToken);
            }
        }
    }
}
