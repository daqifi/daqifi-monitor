using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Recordings;
using Microsoft.AspNetCore.Http.Features;

namespace Daqifi.Monitor.Web;

public sealed record LoginForm(string? Password);

public sealed record ShareForm(int Days);

public sealed record EndForm(string? Id);

/// <summary>
/// The web version: the page of the monitor on a server, for one owner with a password. The monitor sends its
/// data here. It only shows: nothing here reaches the board.
/// </summary>
public static class WebApp
{
    private const long MaxReport = 4 << 20;
    private const long MaxRecording = 1L << 30;

    /// <summary>Asks the questions of the setup, and says the key.</summary>
    public static void SetUp(MonitorOptions options, TextReader input, TextWriter output)
    {
        output.Write($"Password for the page (at least {WebSettings.MinPasswordLength} characters): ");
        var password = input.ReadLine() ?? "";
        output.Write("Address for alerts, for example a Slack webhook (empty for none): ");
        var alerts = input.ReadLine()?.Trim();
        var (settings, key) = WebSettings.Create(password, string.IsNullOrEmpty(alerts) ? null : alerts);
        PrivateFile.Write(SettingsPath(options), settings);
        output.WriteLine($"""

            Done. This is the key for the monitor. It is not shown again:

              {key}

            On the computer of the monitor, run it once with --link and the address of this server, and give it the key.
            """);
    }

    /// <summary>Asks for the key, and keeps it for the monitor.</summary>
    public static void Link(MonitorOptions options, TextReader input, TextWriter output)
    {
        output.Write("Key of the web version: ");
        var key = input.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            throw new MonitorException("Without the key, the web version accepts nothing.");
        }

        PrivateFile.Write(MonitorApp.LinkPath(options), new WebLink(options.LinkTo!, key));
        output.WriteLine($"\nFrom its next start, the monitor sends its recordings to {options.LinkTo}.");
    }

    public static WebApplication Create(
        MonitorOptions options, IAlertSender? alerts = null, TimeProvider? time = null, TimeSpan? watchEvery = null)
    {
        var settings = PrivateFile.Read<WebSettings>(SettingsPath(options))
                       ?? throw new MonitorException("The web version is not set up yet. Run it once with --web-setup.");
        var builder = MonitorApp.CreateBuilder(
            options.PublicName is null ? IPAddress.Loopback : IPAddress.Any, options.Port ?? MonitorOptions.WebPort);
        builder.Services.AddSingleton(time ?? TimeProvider.System);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<WebDoor>();
        builder.Services.AddSingleton(s => alerts ?? new WebhookAlertSender(
            settings.AlertAddress, AlertHttp.Create(), s.GetRequiredService<ILogger<WebhookAlertSender>>()));
        builder.Services.AddSingleton(s => new WebFleet(options.Folder, s.GetRequiredService<IAlertSender>(), s.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService(s => new Watchman(
            s.GetRequiredService<WebFleet>(), watchEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<Watchman>>()));

        var app = builder.Build();
        app.Use((context, next) => MonitorApp.GuardAsync(context, next, options.PublicName));
        MonitorApp.MapPage(app);
        MapLogin(app, isPublic: options.PublicName is not null);
        MapLink(app, settings);
        MapShared(app);

        var inside = app.MapGroup("").AddEndpointFilter(async (context, next) =>
            IsIn(context.HttpContext) ? await next(context) : Results.Unauthorized());
        inside.MapGet("/api/fleet", (HttpContext context, WebFleet fleet) =>
        {
            context.Response.Headers[MonitorApp.VersionHeader] = MonitorOptions.Version;
            return Results.Ok(fleet.Stations.Select(s => BoardLine.Of(s.Board.Id, s.Board.Name, null, s.Station.Desk.State.Monitor, s.Station.Desk.IsSilent)));
        });
        // The addresses without a board are those of a server for one board.
        foreach (var board in new[] { inside.MapGroup(""), inside.MapGroup("/at/{board}") })
        {
            board.AddEndpointFilter(async (context, next) =>
                Station(context.HttpContext) is not null ? await next(context) : Results.NotFound(new { Message = "This board is not here any more." }));
            MonitorApp.MapRecordings(board, c => Station(c)?.Library, (c, recording) => Station(c)?.Desk is { } desk ? desk.ValueAlarms.Of(recording, desk.State) : null);
            MapBoard(board);
        }

        app.Lifetime.ApplicationStarted.Register(() =>
            Console.WriteLine($"The web version of DAQiFi Monitor is at {app.Urls.First().Replace("127.0.0.1", "localhost")}"));
        return app;
    }

    private static WebStation? Station(HttpContext context) => context.RequestServices.GetRequiredService<WebFleet>().Of(context);

    private static void MapBoard(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/state", (HttpContext context) => Station(context) is { } station && station.Library.Look() is var list
            ? Results.Ok(new
            {
                station.Desk.State.Monitor,
                Web = new { station.Desk.State.ReportedAt, station.Desk.IsSilent, AlarmsAt = station.Desk.AlarmsAge?.At },
                FreeSpace = station.Library.KnownFreeSpace(),
                RecordingsMark = list.Mark,
                Recordings = MonitorApp.HasList(context, list) ? null : list.Recordings.Select(r => new { r.Name, r.Size, r.Label, r.StartedAt, r.DownloadedAt, r.CardPath, r.IsLive, r.Health }),
                Shares = station.Shares.List().Select(s => new { s.Id, s.Name, s.Until }),
            })
            : Results.NotFound());

        // A table has no place for a remark, so its name says from when the list is.
        app.MapGet("/api/alarms.csv", (HttpContext context) => Station(context) is { Desk: { ValueAlarms.Kept: { } kept } desk } station
            ? Results.File(Encoding.UTF8.GetBytes(AlarmBook.ToCsv(kept.Alarms)), "text/csv; charset=utf-8",
                string.Create(CultureInfo.InvariantCulture, $"alarms-board-{station.Id}-as-of-{WebAlarms.AgeOf(kept, desk.State).At:yyyyMMdd'T'HHmmss'Z'}.csv"))
            : Results.NotFound());
        app.MapPost("/api/recordings/{name}/share", (string name, ShareForm form, HttpContext context) =>
            Station(context) is not { } station || station.Library.Find(name) is not { } info ? Results.NotFound()
            : form.Days is < 1 or > ShareDesk.MaxDays ? Results.BadRequest()
            : Results.Ok(new { Path = $"shared/{station.Shares.Open(info, form.Days)}/" }));
        app.MapPost("/api/unshare", (EndForm form, HttpContext context) =>
        {
            Station(context)?.Shares.End(form.Id ?? "");
            return Results.Ok(new { });
        });
    }

    private static string SettingsPath(MonitorOptions options) => Path.Combine(options.Folder, "web-settings.json");

    private static bool IsIn(HttpContext context) =>
        context.RequestServices.GetRequiredService<WebDoor>().IsIn(context.Request.Cookies[WebDoor.Cookie]);

    private static void MapLogin(WebApplication app, bool isPublic)
    {
        app.MapPost("/api/login", (LoginForm form, WebDoor door, HttpContext context) =>
        {
            switch (door.LogIn(form.Password ?? "", out var token))
            {
                case LoginAnswer.Welcome:
                    context.Response.Cookies.Append(WebDoor.Cookie, token!, new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = isPublic,
                        SameSite = SameSiteMode.Strict,
                        MaxAge = WebDoor.StaysOpen,
                        Path = "/",
                    });
                    return Results.Ok(new { });
                case LoginAnswer.TooMany:
                    return Results.Json(new { Message = "Too many tries. Wait a minute." }, statusCode: StatusCodes.Status429TooManyRequests);
                default:
                    return Results.Json(new { Message = "This is not the password." }, statusCode: StatusCodes.Status401Unauthorized);
            }
        });
        app.MapPost("/api/logout", (WebDoor door, HttpContext context) =>
        {
            door.LogOut(context.Request.Cookies[WebDoor.Cookie]);
            context.Response.Cookies.Delete(WebDoor.Cookie);
            return Results.Ok(new { });
        });
    }

    /// <summary>What a link opens, without a password. The original file stays inside, because it has the serial number of the board.</summary>
    private static void MapShared(WebApplication app)
    {
        static (RecordingInfo Info, RecordingLibrary Library)? Find(string secret, WebFleet fleet) =>
            fleet.FindShare(secret) is var (share, library) && library.Find(share.Name) is { } info && share.IsFor(info) ? (info, library) : null;

        // The same page for a wrong link, which says that it has ended.
        app.MapGet("/shared/{secret}/", () => Results.Content(SharedPage.ForLink(), "text/html; charset=utf-8"));
        app.MapGet("/shared/{secret}/data", async (string secret, WebFleet fleet, CancellationToken ct) =>
        {
            try
            {
                return Find(secret, fleet) is var (info, library) ? Results.Ok(await SharedRecording.FromAsync(library, info, ct)) : Results.NotFound();
            }
            catch (FileNotFoundException)
            {
                // Another recording took the name at this moment.
                return Results.NotFound();
            }
        });
        app.MapGet("/shared/{secret}/csv", (string secret, WebFleet fleet, HttpContext context) =>
            Find(secret, fleet) is var (info, library) ? MonitorApp.SendCsvAsync(info, library, context) : MonitorApp.SendCsvAsync(null, fleet.First.Library, context));
    }

    private static void MapLink(WebApplication app, WebSettings settings)
    {
        // Not an endpoint filter: that one runs after the body was read.
        app.UseWhen(c => c.Request.Path.StartsWithSegments("/link"), link => link.Use(async (context, next) =>
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || !settings.IsKey(header["Bearer ".Length..]))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize =
                HttpMethods.IsPut(context.Request.Method) ? MaxRecording : MaxReport;
            await next(context);
        }));
        app.MapPost("/link/report", (WebReport report, WebFleet fleet) => Results.Ok(fleet.Take(1, report)));
        app.MapPost("/link/at/{id:int:range(2,9999)}/report", (int id, WebReport report, WebFleet fleet) => Results.Ok(fleet.Take(id, report)));
        app.MapPut("/link/recordings/{name}", (string name, HttpContext context, WebFleet fleet) => ReceiveAsync(name, context, fleet.First));
        app.MapPut("/link/at/{id:int:range(2,9999)}/recordings/{name}", (int id, string name, HttpContext context, WebFleet fleet) =>
            ReceiveAsync(name, context, fleet.Of(id)));
    }

    private static async Task<IResult> ReceiveAsync(string name, HttpContext context, WebStation station)
    {
        try
        {
            var info = JsonSerializer.Deserialize<RecordingInfo>(
                Convert.FromBase64String(context.Request.Headers[WebSender.InfoHeader].ToString()), JsonSerializerOptions.Web);
            if (info is null || info.Name != name)
            {
                return Results.BadRequest();
            }

            info = info with { Watched = WebSender.Unpack(context.Request.Headers[WebSender.LimitsHeader].ToString()) };
            await station.Library.ReceiveAsync(info, context.Request.Body, context.RequestAborted);
            // Not this info: yet another recording can have come in between, and its links stay.
            if (station.Library.Find(name) is { } now)
            {
                station.Shares.EndOthers(now);
            }

            return Results.Ok(new { });
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
        {
            return Results.BadRequest(new { e.Message });
        }
    }

    private sealed class Watchman(WebFleet fleet, TimeSpan every, ILogger<Watchman> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            using var timer = new PeriodicTimer(every);
            do
            {
                foreach (var (board, station) in fleet.Stations)
                {
                    try
                    {
                        await station.Desk.WatchAsync(stoppingToken);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Nobody sees the end of this loop, so it must not end.
                        log.LogError(e, "This look at the reports about {Board} failed.", board.Name);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
