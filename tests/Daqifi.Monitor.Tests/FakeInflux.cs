using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Daqifi.Monitor.Tests;

/// <summary>Takes samples like InfluxDB 2.9: the same names and time again replace a point. Its answers are copies of real ones.</summary>
internal sealed class FakeInflux : IAsyncDisposable
{
    public const string Token = "right-token";

    private readonly WebApplication _app;

    private FakeInflux(WebApplication app) => _app = app;

    /// <summary>The fields of each point, by its names and its time.</summary>
    public ConcurrentDictionary<(string Tags, long At), string> Points { get; } = new();

    /// <summary>The next writes get these answers, and keep nothing.</summary>
    public ConcurrentQueue<HttpStatusCode> Refuses { get; } = new();

    /// <summary>Points before this time are refused, like those outside of the retention.</summary>
    public DateTimeOffset KeepsFrom { get; set; } = DateTimeOffset.MinValue;

    /// <summary>A request with more characters gets the answer 413, like from a proxy.</summary>
    public int MaxRequest { get; set; } = int.MaxValue;

    public bool IsOff { get; set; }

    /// <summary>After so many requests it is off.</summary>
    public int EndsAfter { get; set; } = int.MaxValue;

    private int _writes;

    /// <summary>All requests, also those that it refused.</summary>
    public int Writes => _writes;

    /// <summary>The time of points that are too large in any request.</summary>
    public IReadOnlyList<DateTimeOffset> TooLarge { get; set; } = [];

    public string Address => _app.Urls.First();

    public IReadOnlyList<DateTimeOffset> Times => Points.Keys.Select(k => DateTimeOffset.UnixEpoch.AddTicks(k.At / 100)).Order().ToList();

    public static async Task<FakeInflux> StartAsync()
    {
        var builder = MonitorApp.CreateBuilder(IPAddress.Loopback, 0);
        // A database takes more than the monitor does.
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
        var app = builder.Build();
        var influx = new FakeInflux(app);
        app.MapPost("/api/v2/write", (Delegate)influx.WriteAsync);
        await app.StartAsync();
        return influx;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<IResult> WriteAsync(HttpContext context)
    {
        var writes = Interlocked.Increment(ref _writes);
        static IResult Refuse(HttpStatusCode code, string message) => Results.Json(new { code = "x", message }, statusCode: (int)code);
        if (IsOff || writes > EndsAfter)
        {
            context.Abort();
            return Results.Empty;
        }

        if (Refuses.TryDequeue(out var code))
        {
            context.Response.Headers.RetryAfter = "0";
            return Refuse(code, "as the test wants it");
        }

        if (context.Request.Headers.Authorization != $"Token {Token}")
        {
            return Refuse(HttpStatusCode.Unauthorized, "unauthorized access");
        }

        if (context.Request.Query["bucket"] != "boards" || context.Request.Query["precision"] != "ns")
        {
            return Refuse(HttpStatusCode.NotFound, "bucket not found");
        }

        var body = context.Request.Headers.ContentEncoding == "gzip" ? new GZipStream(context.Request.Body, CompressionMode.Decompress) : context.Request.Body;
        var lines = await new StreamReader(body).ReadToEndAsync();
        if (lines.Length > MaxRequest || TooLarge.Any(t => lines.Contains($" {(t - DateTimeOffset.UnixEpoch).Ticks * 100}\n", StringComparison.Ordinal)))
        {
            return Refuse(HttpStatusCode.RequestEntityTooLarge, "request too large");
        }

        var dropped = 0;
        foreach (var line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l[0] != '#'))
        {
            var at = line.LastIndexOf(' ');
            // A space in a name has a backslash before it.
            var fields = Regex.Match(line, @"(?<!\\) ").Index;
            var time = long.Parse(line[(at + 1)..], CultureInfo.InvariantCulture);
            if (DateTimeOffset.UnixEpoch.AddTicks(time / 100) < KeepsFrom)
            {
                dropped++;
                continue;
            }

            Points[(line[..fields], time)] = line[(fields + 1)..at];
        }

        return dropped == 0 ? Results.NoContent() : Refuse(HttpStatusCode.UnprocessableEntity, $"partial write: dropped {dropped} points outside retention policy");
    }
}
