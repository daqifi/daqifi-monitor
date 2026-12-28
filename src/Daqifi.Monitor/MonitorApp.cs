using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using Daqifi.Monitor.Boards;
using Daqifi.Monitor.Recordings;
using Daqifi.Monitor.Simulation;
using Daqifi.Monitor.Web;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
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

    private const string DoorItem = "board door";

    public static async Task<WebApplication> CreateAsync(
        MonitorOptions options, IBoardFinder? finder = null, TimeProvider? time = null, TimeSpan? lookEvery = null, TimeSpan? reportEvery = null)
    {
        var data = options.Folder;
        var builder = CreateBuilder(IPAddress.Loopback, options.Port ?? MonitorOptions.MonitorPort);
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        builder.Services.AddSingleton(finder ?? new NetworkBoardFinder());
        builder.Services.AddSingleton(new StateStore(Path.Combine(data, "monitor.json")));
        builder.Services.AddSingleton(new RecordingLibrary(Path.Combine(data, "recordings")));
        builder.Services.AddSingleton<MonitorEngine>();
        if (options.Door is { } doorPort)
        {
            var key = PrivateFile.Read<BoardKey>(DoorPath(options))
                      ?? throw new MonitorException("There is no key for the board yet. Run the monitor once with --door-setup.");
            builder.Services.AddSingleton(new BoardDoor(key));
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, doorPort, l => l.Use(next => connection =>
            {
                connection.Items[DoorItem] = true;
                return next(connection);
            })));
        }

        builder.Services.AddHostedService(s => new MonitorLoop(
            s.GetRequiredService<MonitorEngine>(), lookEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<MonitorEngine>>()));

        if (PrivateFile.Read<WebLink>(LinkPath(options)) is { } link)
        {
            // A long file takes its time. The reports have a limit of their own.
            var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            builder.Services.AddHostedService(s => new WebSender(
                link, s.GetRequiredService<MonitorEngine>(), s.GetRequiredService<RecordingLibrary>(), http,
                reportEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<WebSender>>()));
        }

        var app = builder.Build();
        app.UseWhen(IsAtDoor, atDoor => atDoor.Run(ReceiveBoardAsync));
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

    /// <summary>Makes a new key for the board. The old one stops working.</summary>
    public static void SetUpDoor(MonitorOptions options, TextWriter output)
    {
        var key = BoardKey.Create();
        PrivateFile.Write(DoorPath(options), key);
        output.WriteLine($"""
            Done. Send this to the board over USB, with the public name of this server in place of the example:

              SYSTem:COMMunicate:LAN:LINK "monitor.example.com",443,"{key.Key}"

            Then start the monitor with --door and a port number.
            """);
    }

    private static string DoorPath(MonitorOptions options) => Path.Combine(options.Folder, "board-key.json");

    private static bool IsAtDoor(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(DoorItem) == true;

    /// <summary>The port for the board has nothing else: no page, and no word about what is here.</summary>
    private static async Task ReceiveBoardAsync(HttpContext context)
    {
        var upgrade = context.Features.Get<IHttpUpgradeFeature>();
        if (context.Request.Path != "/link/board" || upgrade is not { IsUpgradableRequest: true }
            || context.Request.Headers.Upgrade != BoardDoor.Protocol)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        context.Response.Headers.Upgrade = BoardDoor.Protocol;
        await using var stream = await upgrade.UpgradeAsync();
        await context.RequestServices.GetRequiredService<BoardDoor>().ReceiveAsync(stream, ends.Token);
    }

    internal static WebApplicationBuilder CreateBuilder(IPAddress address, int port)
    {
        // No arguments and no appsettings: nothing but MonitorOptions sets this program up.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Daqifi", LogLevel.Information);
        builder.Logging.AddSimpleConsole(c =>
        {
            c.SingleLine = true;
            c.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        });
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
                     ("/app.js", "app.js", "text/javascript; charset=utf-8"),
                     ("/style.css", "style.css", "text/css; charset=utf-8"),
                 })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Page/" + file)
                               ?? throw new InvalidOperationException($"{file} is missing in the program.");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            var content = bytes.ToArray();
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
            Recordings = library.List().Select(r => new { r.Name, r.Size, r.Label, r.StartedAt, r.DownloadedAt, r.CardPath }),
        }));
        app.MapGet("/api/boards", async (MonitorEngine engine) => Results.Ok(await engine.FindBoardsAsync(running)));
        app.MapPost("/api/board", (BoardAddress address, MonitorEngine engine) => DoAsync(() =>
            Uri.CheckHostName(address.Host ?? "") is UriHostNameType.Unknown || address.Port is < 1 or > 65535
                ? throw new MonitorException("Give the address of the board, for example 192.168.1.40.")
                : engine.ConnectAsync(address.Host!, address.Port ?? BoardSession.DefaultPort, running)));
        app.MapPost("/api/start", (RecordingPlan plan, MonitorEngine engine) => DoAsync(() => engine.StartAsync(plan, running)));
        app.MapPost("/api/stop", (MonitorEngine engine) => DoAsync(() => engine.StopAsync(running)));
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
        app.MapGet("/api/recordings/{name}/csv", async (string name, RecordingLibrary library, HttpContext context) =>
        {
            if (library.Find(name) is not { } info)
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

            await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), 1 << 16);
            await library.WriteCsvAsync(info, writer, context.RequestAborted);
        });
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
    private sealed class MonitorLoop(MonitorEngine engine, TimeSpan every, ILogger<MonitorEngine> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            using var timer = new PeriodicTimer(every);
            do
            {
                try
                {
                    await engine.TickAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // A fault of the monitor must not end it: nobody is there to start it again.
                    log.LogError(e, "This look at the board failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
