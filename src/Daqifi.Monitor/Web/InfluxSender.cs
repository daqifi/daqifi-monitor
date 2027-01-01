using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Daqifi.Monitor.Recordings;

namespace Daqifi.Monitor.Web;

/// <param name="Problem">Why the database does not have all samples of it, or null.</param>
public sealed record SentFile(string Name, long Size, string Crc32, string? Problem = null)
{
    public bool Is(RecordingInfo info) => (Name, Size, Crc32) == (info.Name, info.Size, info.Crc32);
}

/// <summary>The files of one board that the database has. It is beside them.</summary>
public sealed record SentFiles(string Target, IReadOnlyList<SentFile> Files);

/// <param name="Host">The server, or null if none is set up.</param>
/// <param name="Waiting">Files that are still to send.</param>
/// <param name="Problem">Why nothing can be sent now, or null.</param>
/// <param name="Refused">Files that are not there in full, with the reason.</param>
public sealed record InfluxView(string? Host, int Waiting, string? Problem, IReadOnlyList<string> Refused);

/// <summary>
/// Sends the samples of each file to InfluxDB after the file is here and checked. It has its own loop, so that the
/// database never holds up a board.
/// </summary>
public sealed class InfluxSender(string path, Fleet fleet, ILogger<InfluxSender> log) : BackgroundService
{
    /// <summary>InfluxDB asks for about 5,000 lines in a request.</summary>
    private const int MaxLines = 5000;

    private const int MaxTries = 10;

    private readonly HttpClient _http = AlertHttp.Create();
    /// <summary>Fewer, after a server or a proxy before it found a request too large.</summary>
    private int _linesInRequest = MaxLines;
    private volatile InfluxView _view = new(null, 0, null, []);

    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How long to wait if the database is busy and does not say for how long.</summary>
    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often the list of sent files is written while more files wait. With a year of files, a list after each one would be
    /// gigabytes. What a loss of power takes from it is sent again, and that changes nothing in the database.
    /// </summary>
    public TimeSpan SaveEvery { get; init; } = TimeSpan.FromSeconds(10);

    public InfluxView View => _view;

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        InfluxSettings? settings;
        try
        {
            settings = PrivateFile.Read<InfluxSettings>(path);
            if (settings is { IsUsable: false })
            {
                throw new JsonException();
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _view = new InfluxView(null, 0, "The settings for InfluxDB can't be read. Set it up again with --influx.", []);
            log.LogError("{Problem}", _view.Problem);
            return;
        }

        if (settings is null)
        {
            return;
        }

        _view = new InfluxView(new Uri(settings.Address).Authority, 0, null, []);
        string? lastProblem = null;
        using var timer = new PeriodicTimer(Every);
        do
        {
            string? problem;
            try
            {
                problem = await SendAllAsync(settings, stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                problem = e switch
                {
                    MonitorException => e.Message,
                    HttpRequestException or OperationCanceledException => $"InfluxDB can't be reached. {e.Message}",
                    _ => $"The sending to InfluxDB failed. {e.Message}",
                };
            }

            // Once, and not each minute of a night without the server.
            if (problem is not null && lastProblem is null)
            {
                log.LogWarning("{Problem}", problem);
            }

            lastProblem = problem;

            _view = _view with { Problem = problem };
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Returns what keeps a file back that is not the fault of the database, or null.</summary>
    private async Task<string?> SendAllAsync(InfluxSettings settings, CancellationToken ct)
    {
        var work = fleet.Stations.Select(s => (Station: s, Sent: ReadSent(s, settings).ToDictionary(f => f.Name), Files: new Queue<RecordingInfo>())).ToList();
        var unplaced = new List<string>();
        foreach (var (station, sent, files) in work)
        {
            foreach (var recording in station.Library.List().Where(f => IsDue(f, station, settings, sent) && f.SamplesFrom is null && f.Recording is not null)
                         .Select(f => f.Recording!).Distinct())
            {
                await station.Library.PlacePartsAsync(recording, ct);
            }

            foreach (var file in station.Library.List().Where(f => IsDue(f, station, settings, sent)).Reverse())
            {
                if (file.SamplesFrom is null)
                {
                    unplaced.Add($"{file.Name}: its time is not known.");
                }
                else
                {
                    files.Enqueue(file);
                }
            }
        }

        var unread = new List<string>();
        void Show() => _view = _view with
        {
            Waiting = work.Sum(w => w.Files.Count) + unread.Count,
            Refused = [.. work.SelectMany(w => w.Sent.Values).Where(f => f.Problem is not null).Select(f => $"{f.Name}: {f.Problem}"), .. unplaced],
        };

        Show();
        foreach (var (station, sent, files) in work)
        {
            var isSaved = true;
            var saved = Stopwatch.StartNew();
            void Save()
            {
                PrivateFile.Write(SentPath(station), new SentFiles(settings.Target, [.. sent.Values]));
                isSaved = true;
                saved.Restart();
            }

            try
            {
                while (files.TryPeek(out var file))
                {
                    try
                    {
                        sent[file.Name] = new SentFile(file.Name, file.Size, file.Crc32, await SendAsync(settings, station, file, ct));
                    }
                    catch (FileBusyException)
                    {
                        files.Dequeue();
                        unread.Add(file.Name);
                        continue;
                    }

                    files.Dequeue();
                    isSaved = false;
                    if (files.Count == 0 || saved.Elapsed >= SaveEvery)
                    {
                        Save();
                    }

                    _view = _view with { Problem = null };
                    Show();
                }
            }
            finally
            {
                // The database can go away, or the program can stop, before the next time.
                if (!isSaved)
                {
                    Save();
                }
            }
        }

        return unread.Count == 0 ? null : $"The monitor can't open {string.Join(", ", unread)} now. It tries again each minute.";
    }

    /// <summary>A recording goes there after its check, like to the web version. A file of another program has none.</summary>
    private static bool IsDue(RecordingInfo file, Station station, InfluxSettings settings, Dictionary<string, SentFile> sent) =>
        (file.Recording is null || file.Health is not null)
        && !(sent.TryGetValue(file.Name, out var known) && known.Is(file))
        && (settings.From is not { } from || ArrivedAt(file, station) >= from);

    /// <summary>A live recording arrives until its last sample, and not when it began.</summary>
    private static DateTimeOffset ArrivedAt(RecordingInfo file, Station station) =>
        file.IsLive ? File.GetLastWriteTimeUtc(station.Library.PathOf(file.Name)) : file.DownloadedAt;

    private static string SentPath(Station station) => Path.Combine(station.Folder, "influx-sent.json");

    private static IEnumerable<SentFile> ReadSent(Station station, InfluxSettings settings)
    {
        try
        {
            if (PrivateFile.Read<SentFiles>(SentPath(station)) is { Files: not null } sent && sent.Target == settings.Target)
            {
                // A file that somebody changed by hand can have an entry without a name. Only that recording is sent again.
                return sent.Files.Where(f => f is { Name: not null }).DistinctBy(f => f.Name);
            }
        }
        catch (JsonException)
        {
            // A second sending changes nothing in the database.
        }

        return [];
    }

    /// <summary>Returns why the database does not take some of the file. If the trouble is not in the file, it throws.</summary>
    private async Task<string?> SendAsync(InfluxSettings settings, Station station, RecordingInfo file, CancellationToken ct)
    {
        try
        {
            return await SendSamplesAsync(settings, station, file, ct);
        }
        catch (SampleTooLargeException e)
        {
            // The other samples have the same inputs, so they are about as large. Each of them would be a request of its own.
            // That says nothing about the next file, which can have fewer inputs.
            _linesInRequest = MaxLines;
            return $"The server finds a single sample too large. The rest of the file was not sent. {e.Message}";
        }
    }

    private async Task<string?> SendSamplesAsync(InfluxSettings settings, Station station, RecordingInfo file, CancellationToken ct)
    {
        string? problem = null;
        var tags = $"daqifi,board={Escape(station.Name)},id={station.Id.ToString(CultureInfo.InvariantCulture)} ";
        var fields = file.Sensors.Select(s => (s, Escape(s.Title()))).ToList();
        var lines = new StringBuilder();
        var count = 0;
        var samples = station.Library.ReadAsync(file, ct).GetAsyncEnumerator(ct);
        await using (samples)
        {
            while (true)
            {
                try
                {
                    if (!await samples.MoveNextAsync())
                    {
                        break;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && !IsBroken(e))
                {
                    throw new FileBusyException();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    problem ??= e is InvalidDataException ? e.Message : "It can't be read to its end.";
                    break;
                }

                if (Write(lines, tags, samples.Current, fields) && ++count >= _linesInRequest)
                {
                    problem = await PostAsync(settings, lines.ToString(), ct) ?? problem;
                    lines.Clear();
                    count = 0;
                }
            }
        }

        return count > 0 ? await PostAsync(settings, lines.ToString(), ct) ?? problem : problem;
    }

    private sealed class SampleTooLargeException(string reason) : Exception(reason);

    /// <summary>Whether the file itself is broken. Protobuf says so with a kind of IOException.</summary>
    private static bool IsBroken(Exception e) => e is Google.Protobuf.InvalidProtocolBufferException or EndOfStreamException;

    /// <summary>A sample without a value is no line.</summary>
    private static bool Write(StringBuilder lines, string tags, Sample sample, IReadOnlyList<(Sensor Sensor, string Field)> sensors)
    {
        var start = lines.Length;
        lines.Append(tags);
        var fields = lines.Length;
        foreach (var (input, volts) in sample.Volts.Where(v => double.IsFinite(v.Volts)))
        {
            lines.Append(CultureInfo.InvariantCulture, $"{(lines.Length > fields ? "," : "")}AI{input}={volts:R}");
            foreach (var (sensor, field) in sensors)
            {
                if (sensor.Input == input && sensor.ToValue(volts) is { } value)
                {
                    lines.Append(CultureInfo.InvariantCulture, $",{field}={value:R}");
                }
            }
        }

        for (var input = 0; sample.Digital is { } digital && input < Math.Min(sample.DigitalInputs, 32); input++)
        {
            lines.Append(CultureInfo.InvariantCulture, $"{(lines.Length > fields ? "," : "")}DIO{input}={((digital >> input & 1) == 1 ? "true" : "false")}");
        }

        if (lines.Length == fields)
        {
            lines.Length = start;
            return false;
        }

        lines.Append(CultureInfo.InvariantCulture, $" {(sample.At - DateTimeOffset.UnixEpoch).Ticks * 100}\n");
        return true;
    }

    private async Task<string?> PostAsync(InfluxSettings settings, string lines, CancellationToken ct)
    {
        var body = Compress(lines);
        for (var tries = 1; ; tries++)
        {
            using var request = settings.NewWrite(new ByteArrayContent(body) { Headers = { ContentEncoding = { "gzip" } } });
            using var answer = await _http.SendAsync(request, ct);
            if (answer.IsSuccessStatusCode)
            {
                return null;
            }

            var reason = await InfluxSetup.ReasonAsync(answer, ct);
            switch (answer.StatusCode)
            {
                // It took the lines that it could, so the next ones can be fine.
                case HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity:
                    return reason;

                // The limit can be that of a proxy, so nobody knows it before.
                case HttpStatusCode.RequestEntityTooLarge:
                    var middle = lines.IndexOf('\n', lines.Length / 2) + 1;
                    middle = middle == lines.Length || middle == 0 ? lines.LastIndexOf('\n', lines.Length / 2) + 1 : middle;
                    if (middle == 0)
                    {
                        throw new SampleTooLargeException(reason);
                    }

                    _linesInRequest = Math.Max(1, Math.Min(_linesInRequest, lines.AsSpan(0, middle).Count('\n')));
                    var before = await PostAsync(settings, lines[..middle], ct);
                    return await PostAsync(settings, lines[middle..], ct) ?? before;

                // InfluxDB Cloud takes only so much in five minutes. A file from its start again would never get through.
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable when tries < MaxTries:
                    var wait = answer.Headers.RetryAfter?.Delta ?? BusyWait;
                    await Task.Delay(wait < TimeSpan.FromMinutes(5) ? wait : TimeSpan.FromMinutes(5), ct);
                    break;

                default:
                    throw new MonitorException(reason);
            }
        }
    }

    private static byte[] Compress(string lines)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(lines));
        }

        return packed.ToArray();
    }

    private static string Escape(string tag)
    {
        var escaped = new StringBuilder();
        foreach (var c in tag.TrimEnd('\\'))
        {
            escaped.Append(c is ',' or '=' or ' ' ? "\\" : "").Append(char.IsControl(c) ? '_' : c);
        }

        return escaped.ToString();
    }

    /// <summary>Another program, for example a virus scanner or a backup, has the file open. That passes.</summary>
    private sealed class FileBusyException : Exception;
}
