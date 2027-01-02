using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Daqifi.Monitor.Alarms;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <summary>
/// Sends the state and the recordings to the web version. It has its own loops, so that a slow or lost
/// server never holds up the board, and a long file never holds up the reports.
/// </summary>
public sealed class WebSender(
    WebLink link, MonitorEngine engine, RecordingLibrary library, HttpClient http, TimeSpan every, ILogger<WebSender> log,
    int board = 1, Func<NamedFleet>? fleet = null) : BackgroundService
{
    /// <summary>The info of a recording, as base64 of its JSON.</summary>
    public const string InfoHeader = "X-DAQiFi-Recording";

    /// <summary>
    /// The limits of a recording have a header of their own, packed: an older server does not know it, and some servers refuse a
    /// header of more than 8 KB. So a file with hundreds of changed limits goes without them, and its report there says that it names none.
    /// </summary>
    public const string LimitsHeader = "X-DAQiFi-Limits";

    private const int MostLimits = 4000;

    // The newest list of what is missing replaces an older one.
    private readonly Channel<(long AskedAt, IReadOnlyList<string> Names)> _missing =
        Channel.CreateBounded<(long, IReadOnlyList<string>)>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

    /// <summary>The mark of the list of which the server has all.</summary>
    private string? _settled;

    private readonly AlarmsToSend _alarms = new();

    private bool _wasRefused;

    /// <summary>
    /// A transfer that does not move for so long is given up. A large file takes hours on a slow line, so there
    /// is no limit for the whole of it. The last bytes can still be on their way after the file was read.
    /// </summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<string>> ReportAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var view = engine.View();
        var list = library.Look();
        var hasList = list.Mark != _settled;
        // After the look at the recordings: the alarms of a file that the server gets must not be missing there.
        var alarms = _alarms.Next(engine.Alarms.All(), engine.Alarms.MissingUntil, engine.UnreadForAlarms(list.Recordings));
        var report = new WebReport(
            view with { Board = view.Board is { } board ? board with { Serial = "" } : null, CardFiles = null },
            // A recording goes there once, with what its check found. The list of a year is 1 MB, so it goes only when it changed.
            !hasList ? [] : list.Recordings.Where(r => r.Recording is null || r.Health is not null).Select(r => new OfferedRecording(r.Name, r.Size, r.Crc32, r.Health)).ToList(),
            fleet?.Invoke(),
            list.Mark,
            hasList,
            alarms,
            _alarms.SameMark);
        using var request = NewRequest(HttpMethod.Post, "link/report");
        request.Content = JsonContent.Create(report);
        using var answer = await http.SendAsync(request, limit.Token);
        answer.EnsureSuccessStatusCode();
        var wishes = await answer.Content.ReadFromJsonAsync<WebWishes>(limit.Token);
        _settled = wishes?.Settled;
        _alarms.Answered(wishes?.AlarmsMark);

        // The server started again, or lost a file. It gets the list at once.
        return !hasList && _settled is null ? await ReportAsync(ct) : wishes?.Missing ?? [];
    }

    public async Task SendAsync(string name, CancellationToken ct)
    {
        if (library.Find(name) is not { } info)
        {
            return;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(GiveUpAfter);
        await using var file = new WatchedFile(library.PathOf(info.Name), () => limit.CancelAfter(GiveUpAfter));
        using var request = NewRequest(HttpMethod.Put, $"link/recordings/{Uri.EscapeDataString(info.Name)}");
        request.Headers.Add(InfoHeader, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(info with { Watched = [] }, JsonSerializerOptions.Web)));
        if (info.Watched.Count > 0 && Pack(info.Watched) is { Length: <= MostLimits } limits)
        {
            request.Headers.Add(LimitsHeader, limits);
        }

        request.Content = new StreamContent(file);
        using var answer = await http.SendAsync(request, limit.Token);
        answer.EnsureSuccessStatusCode();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ReportLoopAsync(stoppingToken), SendLoopAsync(stoppingToken));

    private async Task ReportLoopAsync(CancellationToken ct)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(every);
        do
        {
            await TryAsync(async () =>
            {
                var askedAt = Stopwatch.GetTimestamp();
                _missing.Writer.TryWrite((askedAt, await ReportAsync(ct)));
            }, ct);
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        var sentAt = new Dictionary<string, long>();
        await foreach (var (askedAt, names) in _missing.Reader.ReadAllAsync(ct))
        {
            // A list from before the end of a transfer still names that file.
            foreach (var name in names.Where(n => !sentAt.TryGetValue(n, out var at) || at < askedAt))
            {
                // One file that the server refuses must not keep the others from it.
                await TryAsync(async () =>
                {
                    await SendAsync(name, ct);
                    sentAt[name] = Stopwatch.GetTimestamp();
                }, ct);
            }
        }
    }

    private async Task TryAsync(Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action();
            _wasRefused = false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Every fault, because nobody sees the end of these loops: a virus scanner that holds a file for a moment would
            // end the reports until the next start of the monitor.
            // Once, and not each minute of a night without internet.
            if (!_wasRefused)
            {
                log.LogWarning("The web version did not get everything, and the monitor tries again: {Reason}", e.Message);
            }

            _wasRefused = true;
        }
    }

    private static string Pack(IReadOnlyList<WatchedTime> limits)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal))
        {
            JsonSerializer.Serialize(gzip, limits, JsonSerializerOptions.Web);
        }

        return Convert.ToBase64String(packed.ToArray());
    }

    /// <exception cref="InvalidDataException">It is not what <see cref="Pack"/> makes, or it is much too long.</exception>
    public static IReadOnlyList<WatchedTime> Unpack(string limits)
    {
        if (limits.Length == 0)
        {
            return [];
        }

        // A short text can unpack to a very long one.
        var json = new byte[1 << 20];
        using var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(limits)), CompressionMode.Decompress);
        var count = gzip.ReadAtLeast(json, json.Length, throwOnEndOfStream: false);
        return count < json.Length ? JsonSerializer.Deserialize<List<WatchedTime>>(json.AsSpan(0, count), JsonSerializerOptions.Web) ?? []
            : throw new InvalidDataException("The limits of this recording are too long.");
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path) =>
        // The first board has the addresses that a server for one board knows.
        new(method, $"{link.Address.TrimEnd('/')}/{(board == 1 ? path : string.Create(CultureInfo.InvariantCulture, $"link/at/{board}/{path["link/".Length..]}"))}")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", link.Key) },
        };

    /// <summary>A file that says when a part of it is taken.</summary>
    private sealed class WatchedFile(string path, Action onRead) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
