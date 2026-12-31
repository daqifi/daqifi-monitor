using System.Net;
using System.Text.Json;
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
        builder.Services.AddSingleton(new RecordingLibrary(Path.Combine(options.Folder, "recordings")));
        builder.Services.AddSingleton(s => new ShareDesk(Path.Combine(options.Folder, "shares.json"), s.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(s => alerts ?? new WebhookAlertSender(
            settings.AlertAddress, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, s.GetRequiredService<ILogger<WebhookAlertSender>>()));
        builder.Services.AddSingleton(s => new WebDesk(
            Path.Combine(options.Folder, "web.json"),
            s.GetRequiredService<RecordingLibrary>(),
            s.GetRequiredService<IAlertSender>(),
            s.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService(s => new Watchman(
            s.GetRequiredService<WebDesk>(), watchEvery ?? TimeSpan.FromMinutes(1), s.GetRequiredService<ILogger<Watchman>>()));

        var app = builder.Build();
        app.Use((context, next) => MonitorApp.GuardAsync(context, next, options.PublicName));
        MonitorApp.MapPage(app);
        MapLogin(app, isPublic: options.PublicName is not null);
        MapLink(app, settings);
        MapShared(app);

        var inside = app.MapGroup("").AddEndpointFilter(async (context, next) =>
            IsIn(context.HttpContext) ? await next(context) : Results.Unauthorized());
        MonitorApp.MapRecordings(inside, c => c.RequestServices.GetRequiredService<RecordingLibrary>());
        inside.MapGet("/api/state", (WebDesk desk, RecordingLibrary library, ShareDesk shares) => Results.Ok(new
        {
            desk.State.Monitor,
            Web = new { desk.State.ReportedAt, desk.IsSilent },
            Recordings = library.List().Select(r => new { r.Name, r.Size, r.Label, r.StartedAt, r.DownloadedAt, r.CardPath, r.IsLive, r.Health }),
            Shares = shares.List().Select(s => new { s.Id, s.Name, s.Until }),
        }));
        inside.MapPost("/api/recordings/{name}/share", (string name, ShareForm form, RecordingLibrary library, ShareDesk shares) =>
            library.Find(name) is not { } info ? Results.NotFound()
            : form.Days is < 1 or > ShareDesk.MaxDays ? Results.BadRequest()
            : Results.Ok(new { Path = $"shared/{shares.Open(info, form.Days)}/" }));
        inside.MapPost("/api/unshare", (EndForm form, ShareDesk shares) =>
        {
            shares.End(form.Id ?? "");
            return Results.Ok(new { });
        });

        app.Lifetime.ApplicationStarted.Register(() =>
            Console.WriteLine($"The web version of DAQiFi Monitor is at {app.Urls.First().Replace("127.0.0.1", "localhost")}"));
        return app;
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
        static RecordingInfo? Find(string secret, ShareDesk shares, RecordingLibrary library) =>
            shares.Find(secret) is { } share && library.Find(share.Name) is { } info && share.IsFor(info) ? info : null;

        // The same page for a wrong link, which says that it has ended.
        app.MapGet("/shared/{secret}/", () => Results.Content(SharedPage.ForLink(), "text/html; charset=utf-8"));
        app.MapGet("/shared/{secret}/data", async (string secret, ShareDesk shares, RecordingLibrary library, CancellationToken ct) =>
        {
            try
            {
                return Find(secret, shares, library) is { } info ? Results.Ok(await SharedRecording.FromAsync(library, info, ct)) : Results.NotFound();
            }
            catch (FileNotFoundException)
            {
                // Another recording took the name at this moment.
                return Results.NotFound();
            }
        });
        app.MapGet("/shared/{secret}/csv", (string secret, ShareDesk shares, RecordingLibrary library, HttpContext context) =>
            MonitorApp.SendCsvAsync(Find(secret, shares, library), library, context));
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
        app.MapPost("/link/report", (WebReport report, WebDesk desk) => Results.Ok(desk.Take(report)));
        app.MapPut("/link/recordings/{name}", async (string name, HttpContext context, RecordingLibrary library, ShareDesk shares) =>
        {
            try
            {
                var info = JsonSerializer.Deserialize<RecordingInfo>(
                    Convert.FromBase64String(context.Request.Headers[WebSender.InfoHeader].ToString()), JsonSerializerOptions.Web);
                if (info is null || info.Name != name)
                {
                    return Results.BadRequest();
                }

                await library.ReceiveAsync(info, context.Request.Body, context.RequestAborted);
                // Not this info: yet another recording can have come in between, and its links stay.
                if (library.Find(name) is { } now)
                {
                    shares.EndOthers(now);
                }

                return Results.Ok(new { });
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or FormatException)
            {
                return Results.BadRequest(new { e.Message });
            }
        });
    }

    private sealed class Watchman(WebDesk desk, TimeSpan every, ILogger<Watchman> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            using var timer = new PeriodicTimer(every);
            do
            {
                try
                {
                    await desk.WatchAsync(stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    // Nobody sees the end of this loop, so it must not end.
                    log.LogError(e, "This look at the reports failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
    }
}
